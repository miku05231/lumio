using System.Runtime.InteropServices;
using Lumio.App.Services;
using Lumio.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics.Imaging;
using WinRT;

namespace Lumio.App.Session;

/// <summary>The live picture. Holds the swap chain and turns pointer and key events into session input.</summary>
public sealed partial class InputSurface : UserControl
{
    private readonly SwapChainPanel _panel = new();
    private readonly Dictionary<int, InputCursor> _shapes = [];
    private IVideoPresenter? _presenter;
    private readonly HashSet<int> _buttons = [];

    /// <summary>Receives input while not null.</summary>
    public IViewerSession? Target { get; set; }
    public bool Relative { get; set; }
    /// <summary>Every pointer position in effective pixels, also when nothing is streaming.</summary>
    public event Action<Windows.Foundation.Point>? PointerAt;

    public InputSurface()
    {
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        Content = _panel;
        AutomationProperties.SetName(this, "远程画面");
        _panel.SizeChanged += (_, _) => Fit();
        _panel.CompositionScaleChanged += (_, _) => Fit();
        PointerMoved += OnMoved;
        PointerPressed += OnPressed;
        PointerReleased += OnReleased;
        PointerCanceled += (_, _) => ReleaseButtons();
        PointerCaptureLost += (_, _) => ReleaseButtons();
        PointerWheelChanged += OnWheel;
        // Sends only when the keyboard hook is not running.
        KeyDown += (_, e) => { if (Forward(e, true)) e.Handled = true; };
        KeyUp += (_, e) => { if (Forward(e, false)) e.Handled = true; };
        RightTapped += (_, e) => e.Handled = true;
    }

    /// <summary>Only looking: nothing is sent. The host would ignore it, but the last events are repeated and would count later.</summary>
    public bool Muted
    {
        get => _muted;
        set { if (value == _muted) return; if (value) ReleaseButtons(); _muted = value; }
    }
    private bool _muted;

    /// <summary>The keyboard hook decides about every key.</summary>
    public bool KeysFromHook { get; set; }

    /// <summary>Asked before a press goes to the other side. True: the press only closed a menu and is used up.</summary>
    public Func<bool>? Pressing { get; set; }

    public void Show(IVideoPresenter? presenter)
    {
        _presenter = presenter;
        SwapChainNative.Set(_panel, presenter?.SwapChain ?? 0);
        Fit();
    }

    private void Fit()
    {
        if (_presenter == null || _panel.ActualWidth < 1 || _panel.ActualHeight < 1) return;
        float sx = _panel.CompositionScaleX, sy = _panel.CompositionScaleY;
        // The scale of a parent animation must not change the size of the buffers.
        float k = (float)(XamlRoot?.RasterizationScale ?? sx);
        if (Math.Abs(sx - k) > 0.01f) (sx, sy) = (k, k);
        _presenter.Resize((int)Math.Round(_panel.ActualWidth * sx), (int)Math.Round(_panel.ActualHeight * sy), sx, sy);
    }

    // ---------------------------------------------------------------- pointer

    private bool Map(PointerPoint p, bool clamp, out double u, out double v)
    {
        double k = XamlRoot?.RasterizationScale ?? 1;
        u = v = 0;
        if (_presenter == null) return false;
        bool inside = _presenter.TryMap(p.Position.X * k, p.Position.Y * k, out u, out v);
        if (inside || !clamp) return inside;
        (u, v) = (Math.Clamp(u, 0, 1), Math.Clamp(v, 0, 1));
        return true;
    }

    private void OnMoved(object s, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(this);
        PointerAt?.Invoke(p.Position);
        if (Target is not { } t) return;
        // A second button does not raise another pressed event, only a move with a changed state.
        if (p.Properties.PointerUpdateKind != PointerUpdateKind.Other) { Change(t, p); return; }
        if (!Relative && !Muted && Map(p, _buttons.Count > 0, out double u, out double v)) t.PointerAbsolute(u, v);
    }

    private void OnPressed(object s, PointerRoutedEventArgs e)
    {
        bool used = Pressing?.Invoke() == true;
        Focus(FocusState.Pointer);
        CapturePointer(e.Pointer);
        e.Handled = true;
        // The release finds no pressed button and stays here as well.
        if (used) return;
        if (Target is { } t) Change(t, e.GetCurrentPoint(this));
    }

    private void OnReleased(object s, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        if (Target is { } t) Change(t, e.GetCurrentPoint(this));
        if (_buttons.Count == 0) ReleasePointerCapture(e.Pointer);
    }

    private void Change(IViewerSession t, PointerPoint p)
    {
        (int button, bool down) = p.Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => (1, true), PointerUpdateKind.LeftButtonReleased => (1, false),
            PointerUpdateKind.RightButtonPressed => (2, true), PointerUpdateKind.RightButtonReleased => (2, false),
            PointerUpdateKind.MiddleButtonPressed => (3, true), PointerUpdateKind.MiddleButtonReleased => (3, false),
            PointerUpdateKind.XButton1Pressed => (4, true), PointerUpdateKind.XButton1Released => (4, false),
            PointerUpdateKind.XButton2Pressed => (5, true), PointerUpdateKind.XButton2Released => (5, false),
            _ => (0, false),
        };
        if (button == 0 || Muted) return;
        double u = -1, v = -1;
        if (!Relative)
        {
            bool inside = Map(p, _buttons.Count > 0, out u, out v);
            if (!inside && down) return;
            if (!inside) (u, v) = (-1, -1);
        }
        if (down) _buttons.Add(button);
        else if (!_buttons.Remove(button)) return;
        t.Button(button, down, u, v);
    }

    public void ReleaseButtons()
    {
        foreach (int b in _buttons) Target?.Button(b, false);
        _buttons.Clear();
    }

    private void OnWheel(object s, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(this).Properties;
        e.Handled = true;
        if (Muted) return;
        if (p.IsHorizontalMouseWheel) Target?.Wheel(0, p.MouseWheelDelta); else Target?.Wheel(p.MouseWheelDelta, 0);
    }

    private bool Forward(KeyRoutedEventArgs e, bool down)
    {
        if (Target is not { } t || (int)e.Key is 0 or > 254) return false;
        // Combinations with Alt stay with Windows, all others must not move the focus away from the picture.
        if (Muted || KeysFromHook) return e.Key != Windows.System.VirtualKey.Menu && !e.KeyStatus.IsMenuKeyDown;
        t.Key((ushort)e.Key, (ushort)(e.KeyStatus.ScanCode | (e.KeyStatus.IsExtendedKey ? 0x8000u : 0)), down);
        return true;
    }

    // ---------------------------------------------------------------- pointer shape

    public void HideCursor() => ProtectedCursor = Blank.Value;
    public void DefaultCursor() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);

    /// <summary>Shows the pointer of the remote computer as the local one, so it moves without any delay.</summary>
    public async Task ShowCursorAsync(CursorShape c)
    {
        if (!c.Visible) { HideCursor(); return; }
        if (_shapes.TryGetValue(c.Id, out var known)) { ProtectedCursor = known; return; }
        if (c.Png is not { Length: > 0 } png) { DefaultCursor(); return; }
        using var stream = new MemoryStream(png).AsRandomAccessStream();
        var dec = await BitmapDecoder.CreateAsync(stream);
        var data = await dec.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var cursor = Cursors.Create(data.DetachPixelData(), (int)dec.PixelWidth, (int)dec.PixelHeight, c.HotX, c.HotY);
        if (cursor == null) { DefaultCursor(); return; }
        if (_shapes.Count > 64) _shapes.Clear();
        _shapes[c.Id] = cursor;
        ProtectedCursor = cursor;
    }

    private static readonly Lazy<InputCursor?> Blank = new(() => Cursors.Create(new byte[32 * 32 * 4], 32, 32, 0, 0));
}

internal static class Cursors
{
    private static readonly Guid Interop = new("ac6f5065-90c4-46ce-beb7-05e138e54117");

    public static unsafe InputCursor? Create(byte[] bgra, int w, int h, int hotX, int hotY)
    {
        nint color, mask, icon;
        fixed (byte* p = bgra) color = Native.CreateBitmap(w, h, 1, 32, (nint)p);
        // The AND mask only counts where a pixel has no alpha at all.
        var and = new byte[(w + 15) / 16 * 2 * h];
        Array.Fill(and, (byte)0xFF);
        fixed (byte* p = and) mask = Native.CreateBitmap(w, h, 1, 1, (nint)p);
        icon = Native.CreateIconIndirect(new Native.ICONINFO { Icon = false, HotX = hotX, HotY = hotY, Mask = mask, Color = color });
        Native.DeleteObject(color);
        Native.DeleteObject(mask);
        if (icon == 0) { Log.Warn("cursor could not be created"); return null; }
        using var factory = ActivationFactory.Get("Microsoft.UI.Input.InputCursor");
        int hr = Marshal.QueryInterface(factory.ThisPtr, in Interop, out nint statics);
        if (hr < 0) { Log.Warn($"cursor interop missing, {hr:X}"); return null; }
        try
        {
            nint result;
            // IInspectable has six methods, CreateFromHCursor is the first one after them.
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(void***)statics)[6])(statics, icon, &result);
            if (hr < 0 || result == 0) { Log.Warn($"cursor failed, {hr:X}"); return null; }
            try { return InputCursor.FromAbi(result); }
            finally { Marshal.Release(result); }
        }
        finally { Marshal.Release(statics); }
    }
}

internal static unsafe class SwapChainNative
{
    private static readonly Guid Iid = new("63aad0b8-7c24-40ff-85a8-640d944cc325");

    public static void Set(SwapChainPanel panel, nint chain)
    {
        nint native;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(((IWinRTObject)panel).NativeObject.ThisPtr, in Iid, out native));
        try { Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)native)[3])(native, chain)); }
        finally { Marshal.Release(native); }
    }
}

/// <summary>Sends local game controllers to the host. Polls at 250 Hz only while it is running.</summary>
internal sealed class GamepadPump : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct XState { public uint Packet; public ushort Buttons; public byte Lt, Rt; public short Lx, Ly, Rx, Ry; }
    [StructLayout(LayoutKind.Sequential)] private struct XRumble { public ushort Low, High; }
    [DllImport("xinput1_4.dll")] private static extern uint XInputGetState(uint pad, out XState state);
    [DllImport("xinput1_4.dll")] private static extern uint XInputSetState(uint pad, in XRumble rumble);

    private readonly IViewerSession _session;
    private readonly Func<bool> _wanted;
    private readonly ManualResetEventSlim _stop = new();
    private readonly Thread _thread;

    public GamepadPump(IViewerSession session, Func<bool> wanted)
    {
        (_session, _wanted) = (session, wanted);
        session.Rumble += OnRumble;
        _thread = new Thread(Run) { IsBackground = true, Name = "Lumio gamepad" };
        _thread.Start();
    }

    private static void OnRumble(int pad, ushort low, ushort high) { if (pad is >= 0 and < 4) XInputSetState((uint)pad, new XRumble { Low = low, High = high }); }

    private void Run()
    {
        var last = new uint[4];
        var there = new bool[4];
        long look = 0;
        while (true)
        {
            bool any = false;
            if (_wanted())
            {
                // Asking for a missing pad is slow, so empty places are only checked every two seconds.
                bool search = Environment.TickCount64 >= look;
                if (search) look = Environment.TickCount64 + 2000;
                for (uint i = 0; i < 4; i++)
                {
                    if (!there[i] && !search) continue;
                    there[i] = XInputGetState(i, out var s) == 0;
                    if (!there[i]) continue;
                    any = true;
                    if (s.Packet == last[i]) continue;
                    last[i] = s.Packet;
                    _session.Gamepad((int)i, new PadState(s.Buttons, s.Lt, s.Rt, s.Lx, s.Ly, s.Rx, s.Ry));
                }
            }
            else
            {
                // Let go of everything when the picture loses the focus.
                for (int i = 0; i < 4; i++) if (last[i] != 0) { last[i] = 0; _session.Gamepad(i, default); }
            }
            if (_stop.Wait(any ? 4 : 500)) return;
        }
    }

    public void Dispose()
    {
        _session.Rumble -= OnRumble;
        _stop.Set();
        _thread.Join(1000);
        for (uint i = 0; i < 4; i++) XInputSetState(i, default);
    }
}
