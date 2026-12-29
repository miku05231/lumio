using System.Runtime.InteropServices;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>Applies remote input to this computer. Safe to call from several threads.</summary>
public sealed unsafe class InputSink : IInputSink
{
    private readonly object _gate = new();
    private readonly HashSet<int> _keys = [];
    private readonly TouchInjector _touch = new();
    private readonly VirtualPads _pads = new();
    private DisplayInfo? _display;
    private (int X, int Y, int Width, int Height) _desktop;
    private int _buttons;
    private long _lastRefusal;
    private bool _disposed;

    public event Action<int, ushort, ushort>? Rumble;

    public InputSink() => _pads.Rumble += (pad, low, high) => Rumble?.Invoke(pad, low, high);

    /// <summary>True when virtual game controllers can be created here.</summary>
    public static bool GamepadSupported => VirtualPads.Supported;

    public void SetTarget(DisplayInfo display)
    {
        lock (_gate)
        {
            _display = display;
            _desktop = VirtualDesktop();
        }
    }

    // ---- pointer -----------------------------------------------------------------------------

    public void PointerAbsolute(double u, double v)
    {
        lock (_gate)
        {
            if (_disposed || !TryLocate(u, v, out var x, out var y)) return;
            var d = _desktop;
            Mouse(Normalise(x - d.X, d.Width), Normalise(y - d.Y, d.Height), 0, MouseMove | MouseAbsolute | MouseVirtualDesk);
        }
    }

    /// <summary>Windows turns this back into a pixel by multiplying with the size and dropping 16 bits, so round up.</summary>
    internal static int Normalise(int pixel, int size) => (int)(((long)pixel * 65536 + size - 1) / size);

    /// <summary>A point of the picture in physical pixels of the desktop.</summary>
    private bool TryLocate(double u, double v, out int x, out int y)
    {
        x = y = 0;
        if (_display == null || double.IsNaN(u) || double.IsNaN(v)) return false;
        var now = VirtualDesktop();
        if (now != _desktop)
        {
            // Displays were added, removed or moved: the target may stand somewhere else now.
            _desktop = now;
            _display = DisplayCatalog.Find(_display)?.Info ?? _display;
        }

        if (_desktop.Width <= 0 || _desktop.Height <= 0) return false;
        x = _display.Left + (int)Math.Min(Math.Clamp(u, 0, 1) * _display.Width, _display.Width - 1);
        y = _display.Top + (int)Math.Min(Math.Clamp(v, 0, 1) * _display.Height, _display.Height - 1);
        return true;
    }

    private static (int, int, int, int) VirtualDesktop()
    {
        using var dpi = new DpiScope();
        return (GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
    }

    public void PointerRelative(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        lock (_gate)
            if (!_disposed) Mouse(dx, dy, 0, MouseMove);
    }

    public void Button(int button, bool down)
    {
        if (button is < 1 or > 5) return;
        lock (_gate)
        {
            if (_disposed) return;
            SetButton(button, down);
        }
    }

    private void SetButton(int button, bool down)
    {
        var bit = 1 << button;
        if (!down && (_buttons & bit) == 0) return; // never release what was not pressed from here
        _buttons = down ? _buttons | bit : _buttons & ~bit;
        // The meaning of the button counts, so undo the swap a left-handed owner has set.
        if (button <= 2 && GetSystemMetrics(23) != 0) button = 3 - button;
        var (flag, data) = button switch
        {
            1 => (down ? 0x2u : 0x4u, 0), 2 => (down ? 0x8u : 0x10u, 0), 3 => (down ? 0x20u : 0x40u, 0), _ => (down ? 0x80u : 0x100u, button - 3)
        };
        Mouse(0, 0, data, flag);
    }

    public void Wheel(int vertical, int horizontal)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (vertical != 0) Mouse(0, 0, vertical, 0x800);
            if (horizontal != 0) Mouse(0, 0, horizontal, 0x1000);
        }
    }

    // ---- keys --------------------------------------------------------------------------------

    public void Key(ushort virtualKey, ushort scanCode, bool down)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var input = KeyMap.ToInput(virtualKey, scanCode);
            if (input == null) return;
            var id = input.Value.Id;
            if (down) _keys.Add(id);
            else if (!_keys.Remove(id)) return;
            Press(id, down);
        }
    }

    private void Press(int id, bool down)
    {
        var (vk, scan, flags) = KeyMap.FromId(id);
        var i = new Input { Type = 1 };
        i.Key = new KeyInput { VirtualKey = vk, ScanCode = scan, Flags = flags | (down ? 0u : KeyUp) };
        Send(&i, 1);
    }

    public void Text(string text)
    {
        lock (_gate)
        {
            if (_disposed) return;
            const int batch = 32;
            var inputs = stackalloc Input[batch * 2];
            var n = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue;
                ushort vk = c switch { '\n' or '\r' => 0x0D, '\t' => 0x09, '\b' => 0x08, _ => 0 };
                var key = vk != 0
                    ? new KeyInput { VirtualKey = vk, ScanCode = (ushort)MapVirtualKeyW(vk, 0) }
                    : new KeyInput { ScanCode = c, Flags = KeyUnicode };
                inputs[n++] = new Input { Type = 1, Key = key };
                key.Flags |= KeyUp;
                inputs[n++] = new Input { Type = 1, Key = key };
                if (n < batch * 2) continue;
                Send(inputs, n);
                n = 0;
            }

            if (n > 0) Send(inputs, n);
        }
    }

    // ---- touch and controllers ---------------------------------------------------------------

    public void Touch(int pointer, TouchPhase phase, double u, double v, double pressure)
    {
        lock (_gate)
        {
            if (_disposed || !TryLocate(u, v, out var x, out var y)) return;
            PointerOwner.Injected();
            _touch.Apply(pointer, phase, x, y, pressure);
        }
    }

    public void Gamepad(int pad, in PadState state)
    {
        if (!_disposed) _pads.Apply(pad, state);
    }

    public void ReleaseAll()
    {
        lock (_gate) Release();
    }

    private void Release()
    {
        foreach (var id in _keys) Press(id, false);
        _keys.Clear();
        for (var b = 1; b <= 5; b++) SetButton(b, false);
        _touch.CancelAll();
        _pads.Centre();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Release();
            _disposed = true;
        }

        _touch.Dispose();
        _pads.Dispose();
    }

    // ---- interop -----------------------------------------------------------------------------

    private const uint MouseMove = 1, MouseAbsolute = 0x8000, MouseVirtualDesk = 0x4000;
    internal const uint KeyExtended = 1, KeyUp = 2, KeyUnicode = 4, KeyScan = 8;

    private void Mouse(int x, int y, int data, uint flags)
    {
        if ((flags & MouseMove) != 0) PointerOwner.Injected();
        var i = new Input { Type = 0 };
        i.Mouse = new MouseInput { X = x, Y = y, Data = data, Flags = flags };
        Send(&i, 1);
    }

    private void Send(Input* inputs, int count)
    {
        if (SendInput((uint)count, inputs, sizeof(Input)) == count) return;
        // The secure desktop and windows of higher rights refuse input. Say so, but not for every event.
        var now = Clock.Now;
        if (now - _lastRefusal < Clock.Frequency * 5 && _lastRefusal != 0) return;
        _lastRefusal = now;
        MediaLog.Info($"Windows refused input: error {Marshal.GetLastWin32Error()}");
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public MouseInput Mouse;
        [FieldOffset(8)] public KeyInput Key;
    }

    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y, Data; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyInput { public ushort VirtualKey, ScanCode; public uint Flags, Time; public nint Extra; }
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input* inputs, int size);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] internal static extern uint MapVirtualKeyW(uint code, uint type);
}

/// <summary>Turns a virtual key and an optional scan code into what SendInput needs.</summary>
internal static class KeyMap
{
    /// <summary>Id packs virtual key (bits 0..7), scan code (8..15) and flags (16..23), so that a release repeats the press exactly.</summary>
    public static (int Id, bool Scan)? ToInput(ushort vk, ushort scan)
    {
        // Pause has a scan code sequence of its own that only the virtual key can express.
        if (vk == 0x13) return (0x13 | 0x45 << 8, false);
        // Num Lock shares its scan code with Pause; the virtual key says which one is meant.
        if (vk == 0x90) return (0x90 | 0x45 << 8 | (int)InputSink.KeyExtended << 16, false);
        var code = scan & 0xFF;
        var extended = (scan & 0x8000) != 0 || (scan & 0xFF00) == 0xE000;
        if (code == 0)
        {
            if (vk is 0 or > 0xFE) return null;
            var mapped = InputSink.MapVirtualKeyW(vk, 4 /* to scan code with prefix */);
            code = (int)(mapped & 0xFF);
            extended = (mapped & 0xFF00) == 0xE000 || IsExtended(vk);
            if (code == 0) return (vk | (int)(extended ? InputSink.KeyExtended : 0) << 16, false);
        }

        return (code << 8 | (int)(InputSink.KeyScan | (extended ? InputSink.KeyExtended : 0)) << 16, true);
    }

    public static (ushort VirtualKey, ushort Scan, uint Flags) FromId(int id) => ((ushort)(id & 0xFF), (ushort)(id >> 8 & 0xFF), (uint)(id >> 16));

    private static bool IsExtended(ushort vk) => vk is
        >= 0x21 and <= 0x28 or 0x2C or 0x2D or 0x2E or 0x5B or 0x5C or 0x5D or 0x6F or 0xA3 or 0xA5 or >= 0xA6 and <= 0xB7;
}
