using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace Lumio.App.Services;

/// <summary>Everything about a top-level window that XAML does not offer: minimum size, picture aspect,
/// full screen on a chosen monitor, stay on top, remembered place and raw mouse messages.</summary>
public sealed class WindowChrome : IDisposable
{
    private const uint WmGetMinMax = 0x24, WmSizing = 0x214, WmInput = 0xFF, WmDestroy = 0x02, WmActivate = 0x06, WmHotkey = 0x0312, WmSysCommand = 0x0112;
    private static readonly Dictionary<nint, WindowChrome> All = [];
    private static readonly Native.SubclassProc Proc = OnMessage;

    private readonly Window _window;
    private SizeInt32 _min;
    private RectInt32 _before;
    private bool _wasMaximized;

    public nint Hwnd { get; }
    public AppWindow App => _window.AppWindow;
    public double Scale => Native.GetDpiForWindow(Hwnd) / 96.0;
    /// <summary>Refresh rate of the monitor that shows most of this window; 0 when Windows does not say.</summary>
    public int Hz => Native.RefreshRate(Hwnd);
    public bool FullScreen { get; private set; }
    /// <summary>Client width / height kept while the user drags an edge; 0 for free sizing.</summary>
    public double Aspect { get; set; }
    /// <summary>Height above the picture (title strip) that does not take part in the aspect, in effective pixels.</summary>
    public double AspectTop { get; set; }

    public event Action<int, int>? RawMouse;
    internal void RaiseRawMouse(int dx, int dy) => RawMouse?.Invoke(dx, dy);
    public event Action<bool>? FullScreenChanged;
    public event Action<bool>? ActiveChanged;
    public event Action<int>? Hotkey;

    public WindowChrome(Window window, int minWidth, int minHeight)
    {
        _window = window;
        _min = new(minWidth, minHeight);
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        All[Hwnd] = this;
        if (!Native.SetWindowSubclass(Hwnd, Proc, 1, 0)) Log.Warn("window subclass failed");
        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "lumio.ico");
        if (File.Exists(icon)) App.SetIcon(icon);
    }

    public bool IsForeground => Native.GetForegroundWindow() == Hwnd;
    public OverlappedPresenter? Overlapped => App.Presenter as OverlappedPresenter;
    public bool Maximized => Overlapped?.State == OverlappedPresenterState.Maximized;
    public bool Minimized => Native.IsIconic(Hwnd);

    public void SetMinimum(int width, int height) => _min = new(width, height);

    public void Round(bool on) { int v = on ? 2 : 1; _ = Native.DwmSetWindowAttribute(Hwnd, 33, v, 4); }

    /// <summary>Centres a window of this effective size on the current monitor, never larger than its work area.</summary>
    public void SizeTo(double width, double height)
    {
        var area = DisplayArea.GetFromWindowId(App.Id, DisplayAreaFallback.Nearest).WorkArea;
        double s = Scale;
        int w = Math.Min((int)(width * s), area.Width), h = Math.Min((int)(height * s), area.Height);
        App.MoveAndResize(new(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
    }

    /// <summary>For the picture rig: the asked effective size exactly, even when it is a little larger than
    /// the monitor's work area. People never get a window bigger than their screen.</summary>
    public void SizeToExact(double width, double height)
    {
        var area = DisplayArea.GetFromWindowId(App.Id, DisplayAreaFallback.Nearest).WorkArea;
        double s = Scale;
        // MoveAndResize takes the outer window rectangle; the page lives in the client area inside it.
        Native.GetWindowRect(Hwnd, out Native.RECT outer);
        Native.GetClientRect(Hwnd, out Native.RECT inner);
        int frameW = (outer.Right - outer.Left) - (inner.Right - inner.Left);
        int frameH = (outer.Bottom - outer.Top) - (inner.Bottom - inner.Top);
        int w = (int)Math.Round(width * s) + frameW, h = (int)Math.Round(height * s) + frameH;
        int x = Math.Max(area.X, area.X + (area.Width - w) / 2), y = Math.Max(area.Y, area.Y + (area.Height - h) / 2);
        App.MoveAndResize(new(x, y, w, h));
    }

    public Placement Remember()
    {
        var r = FullScreen ? _before : new RectInt32(App.Position.X, App.Position.Y, App.Size.Width, App.Size.Height);
        return new(r.X, r.Y, r.Width, r.Height, FullScreen ? _wasMaximized : Maximized);
    }

    /// <summary>Resizes the client area to the asked effective size, keeping the top-left corner where it is.</summary>
    public void SizeFromTopLeft(double width, double height)
    {
        Native.GetWindowRect(Hwnd, out Native.RECT outer);
        Native.GetClientRect(Hwnd, out Native.RECT inner);
        int frameW = (outer.Right - outer.Left) - (inner.Right - inner.Left);
        int frameH = (outer.Bottom - outer.Top) - (inner.Bottom - inner.Top);
        var pos = App.Position;
        App.MoveAndResize(new(pos.X, pos.Y, (int)Math.Round(width * Scale) + frameW, (int)Math.Round(height * Scale) + frameH));
    }

    /// <summary>Restores a remembered place if enough of it is still on a monitor.</summary>
    public bool Restore(Placement? p)
    {
        if (p == null || p.Width < 200 || p.Height < 150) return false;
        var area = DisplayArea.GetFromRect(new(p.X, p.Y, p.Width, p.Height), DisplayAreaFallback.None);
        if (area == null) return false;
        var w = area.WorkArea;
        int width = Math.Min(p.Width, w.Width), height = Math.Min(p.Height, w.Height);
        int x = Math.Clamp(p.X, w.X, w.X + w.Width - width), y = Math.Clamp(p.Y, w.Y, w.Y + w.Height - height);
        // Moving first lets the DPI of the target monitor apply before the size is set.
        App.Move(new(x, y));
        App.MoveAndResize(new(x, y, width, height));
        if (p.Maximized) Overlapped?.Maximize();
        return true;
    }

    public void SetFullScreen(bool on, string? monitor = null)
    {
        if (on)
        {
            if (!FullScreen)
            {
                _wasMaximized = Maximized;
                if (_wasMaximized) Overlapped!.Restore();
                _before = new(App.Position.X, App.Position.Y, App.Size.Width, App.Size.Height);
            }
            var target = monitor == null ? null : Monitors.All().FirstOrDefault(m => m.Device == monitor);
            if (target != null)
            {
                if (FullScreen) App.SetPresenter(AppWindowPresenterKind.Overlapped);
                App.Move(new(target.X + target.Width / 8, target.Y + target.Height / 8));
            }
            App.SetPresenter(AppWindowPresenterKind.FullScreen);
            FullScreen = true;
        }
        else if (FullScreen)
        {
            App.SetPresenter(AppWindowPresenterKind.Overlapped);
            App.MoveAndResize(_before);
            if (_wasMaximized) Overlapped?.Maximize();
            FullScreen = false;
        }
        FullScreenChanged?.Invoke(FullScreen);
    }

    public bool OnTop
    {
        get => Overlapped?.IsAlwaysOnTop == true;
        set { if (Overlapped is { } p) p.IsAlwaysOnTop = value; }
    }

    /// <summary>Gives the window the shape of the picture, keeping its width and centre where possible.</summary>
    public bool FitPicture(int videoWidth, int videoHeight)
    {
        if (FullScreen || Maximized || videoWidth <= 0 || videoHeight <= 0) return false;
        double s = Scale, top = AspectTop * s;
        var area = DisplayArea.GetFromWindowId(App.Id, DisplayAreaFallback.Nearest).WorkArea;
        int frameW = App.Size.Width - App.ClientSize.Width, frameH = App.Size.Height - App.ClientSize.Height;
        double w = App.ClientSize.Width, aspect = videoWidth / (double)videoHeight;
        if (aspect < 1) w = Math.Min(w, Math.Max(App.ClientSize.Height, area.Height * 0.8) * aspect);
        w = Math.Max(w, _min.Width * s);
        double h = w / aspect + top;
        double maxH = area.Height - frameH;
        if (h > maxH) { h = maxH; w = Math.Max((h - top) * aspect, _min.Width * s); }
        int nw = (int)Math.Round(w) + frameW, nh = (int)Math.Round(h) + frameH;
        int cx = App.Position.X + App.Size.Width / 2, cy = App.Position.Y + App.Size.Height / 2;
        App.MoveAndResize(new(Math.Clamp(cx - nw / 2, area.X, Math.Max(area.X, area.X + area.Width - nw)),
            Math.Clamp(cy - nh / 2, area.Y, Math.Max(area.Y, area.Y + area.Height - nh)), nw, nh));
        return true;
    }

    public void BringForward()
    {
        if (Minimized) Native.ShowWindow(Hwnd, 9);
        App.Show();
        _window.Activate();
        Native.SetForegroundWindow(Hwnd);
    }

    private static nint OnMessage(nint hwnd, uint msg, nint w, nint l, nuint id, nuint data)
    {
        if (All.TryGetValue(hwnd, out var me))
        {
            switch (msg)
            {
                // Letting go of Alt alone would open an invisible menu that takes the next click. Alt+Space comes with a character.
                case WmSysCommand when (w & 0xFFF0) == 0xF100 && l == 0: return 0;
                case WmGetMinMax: { nint r = Native.DefSubclassProc(hwnd, msg, w, l); me.LimitSize(l); return r; }
                case WmSizing when me.Aspect > 0: me.KeepAspect((int)w, l); return 1;
                case WmInput: me.ReadRaw(l); break;
                case WmActivate: me.ActiveChanged?.Invoke((w & 0xFFFF) != 0); break;
                case WmHotkey: me.Hotkey?.Invoke((int)w); break;
                case WmDestroy: me.Dispose(); break;
            }
        }
        return Native.DefSubclassProc(hwnd, msg, w, l);
    }

    private unsafe void LimitSize(nint l)
    {
        var info = (Native.MINMAXINFO*)l;
        double s = Scale;
        // On a small or strongly scaled monitor the work area wins over the wanted minimum.
        var area = DisplayArea.GetFromWindowId(App.Id, DisplayAreaFallback.Nearest).WorkArea;
        info->MinTrack.X = Math.Min((int)(_min.Width * s), area.Width);
        info->MinTrack.Y = Math.Min((int)(_min.Height * s), area.Height);
    }

    private unsafe void KeepAspect(int edge, nint l)
    {
        var r = (Native.RECT*)l;
        double s = Scale, top = AspectTop * s;
        int frameW = App.Size.Width - App.ClientSize.Width, frameH = App.Size.Height - App.ClientSize.Height;
        if (edge is 3 or 6) // top or bottom edge leads
        {
            int w = (int)Math.Round((r->Height - frameH - top) * Aspect) + frameW;
            r->Right = r->Left + Math.Max(w, (int)(_min.Width * s));
            return;
        }
        int h = (int)Math.Round((r->Width - frameW) / Aspect + top) + frameH;
        h = Math.Max(h, (int)(_min.Height * s));
        if (edge is 4 or 5) r->Top = r->Bottom - h; else r->Bottom = r->Top + h;
    }

    public bool ListenRawMouse(bool on)
    {
        var d = new Native.RAWINPUTDEVICE { UsagePage = 1, Usage = 2, Flags = on ? 0u : 1u, Target = on ? Hwnd : 0 };
        return Native.RegisterRawInputDevices(d, 1, (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.RAWINPUTDEVICE>());
    }

    private void ReadRaw(nint l)
    {
        if (RawMouse == null) return;
        uint size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.RAWINPUTMOUSE>();
        uint got = Native.GetRawInputData(l, 0x10000003, out var d, ref size, (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.RAWINPUTHEADER>());
        if (got == uint.MaxValue || d.Header.Type != 0 || (d.Mouse.Flags & 1) != 0) return;
        if (d.Mouse.LastX != 0 || d.Mouse.LastY != 0) RawMouse(d.Mouse.LastX, d.Mouse.LastY);
    }

    public void Dispose()
    {
        if (All.Remove(Hwnd)) Native.RemoveWindowSubclass(Hwnd, Proc, 1);
    }
}

public sealed record Monitor(string Device, string Name, int X, int Y, int Width, int Height, bool Primary);

public static class Monitors
{
    public static IReadOnlyList<Monitor> All()
    {
        var list = new List<Monitor>();
        // Index access instead of foreach: enumerating the projected vector throws in WinAppSDK 1.6.
        var areas = DisplayArea.FindAll();
        for (int i = 0; i < areas.Count; i++)
        {
            var b = areas[i].OuterBounds;
            list.Add(new($"{b.X},{b.Y}", $"显示器 {i + 1}", b.X, b.Y, b.Width, b.Height, areas[i].IsPrimary));
        }
        return list;
    }
}
