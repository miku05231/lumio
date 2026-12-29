using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Lumio.Media;

/// <summary>
/// Unaccelerated mouse movement for games. While enabled and while the viewer window has the focus, the pointer is held in the
/// middle of the window and the callbacks get the raw events. The window hides the pointer itself.
/// </summary>
public sealed unsafe class RelativeMouse : IDisposable
{
    private readonly nint _window;
    private readonly Action<int, int> _moved;
    private readonly Action<int, bool>? _button;
    private readonly Action<int, int>? _wheel;
    private readonly WindowThread _thread;
    private readonly Timer _watch;
    private readonly byte[] _buffer = new byte[256];
    private bool _enabled, _confined;
    private int _dx, _dy, _held;
    private (int X, int Y)? _lastAbsolute;

    /// <param name="moved">dx, dy in mouse counts. Bursts of a fast mouse are summed up into one call.</param>
    /// <param name="button">1 left, 2 right, 3 middle, 4 back, 5 forward.</param>
    /// <param name="wheel">Vertical and horizontal, 120 is one notch.</param>
    public RelativeMouse(nint window, Action<int, int> moved, Action<int, bool>? button = null, Action<int, int>? wheel = null)
    {
        (_window, _moved, _button, _wheel) = (window, moved, button, wheel);
        _thread = new WindowThread("Lumio raw mouse", OnMessage, messageOnly: true, ThreadPriority.Highest);
        _watch = new Timer(_ => Watch(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public bool Enabled
    {
        get => _enabled;
        set => _thread.Invoke(() =>
        {
            if (_enabled == value) return;
            // 0x100: also while another window has the focus, because the receiver is our hidden window. 1: stop.
            var d = new Device { Page = 1, Usage = 2, Flags = value ? 0x100u : 1u, Target = value ? _thread.Window : 0 };
            if (!RegisterRawInputDevices(&d, 1, (uint)sizeof(Device))) throw new Win32Exception();
            _enabled = value;
            if (value)
            {
                Confine();
                _watch.Change(200, 200);
            }
            else
            {
                _watch.Change(Timeout.Infinite, Timeout.Infinite);
                Release();
            }
        });
    }

    private void Watch()
    {
        try
        {
            _thread.Invoke(() =>
            {
                if (_enabled) Confine();
            });
        }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Follows the window when it moves, and lets the pointer go as soon as something else has the focus.</summary>
    private void Confine()
    {
        if (GetForegroundWindow() != _window || !GetWindowRect(_window, out var r))
        {
            Release();
            return;
        }

        int x = (r.Left + r.Right) / 2, y = (r.Top + r.Bottom) / 2;
        var box = new Area { Left = x - 1, Top = y - 1, Right = x + 1, Bottom = y + 1 };
        _confined = ClipCursor(&box);
    }

    private void Release()
    {
        if (_confined) ClipCursor(null);
        _confined = false;
        _lastAbsolute = null;
        for (var b = 1; b <= 5; b++)
            if ((_held & 1 << b) != 0) _button?.Invoke(b, false);
        _held = 0;
    }

    private nint? OnMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        if (message != 0xFF) return null;
        Read(lParam);
        // Mice with 1000 reports a second and more fill the queue: sum up what is there, then send once.
        while (PeekMessageW(out var next, window, 0xFF, 0xFF, 1)) Read(next.LParam);
        Flush();
        return 0;
    }

    private void Flush()
    {
        var (dx, dy) = (_dx, _dy);
        (_dx, _dy) = (0, 0);
        if (dx != 0 || dy != 0) _moved(dx, dy);
    }

    private void Read(nint handle)
    {
        if (!_confined || GetForegroundWindow() != _window) return;
        var size = (uint)_buffer.Length;
        fixed (byte* p = _buffer)
        {
            const int header = 24;
            if (GetRawInputData(handle, 0x10000003, p, &size, header) is uint.MaxValue or 0 || *(uint*)p != 0) return;
            var m = (Mouse*)(p + header);
            if ((m->Flags & 1) != 0)
            {
                // Remote desktops and tablets report positions; only the difference is of use.
                var wide = (m->Flags & 2) != 0;
                int w = GetSystemMetrics(wide ? 78 : 0), h = GetSystemMetrics(wide ? 79 : 1);
                var now = ((int)((long)m->X * w / 65536), (int)((long)m->Y * h / 65536));
                if (_lastAbsolute is { } last)
                {
                    _dx += now.Item1 - last.X;
                    _dy += now.Item2 - last.Y;
                }

                _lastAbsolute = now;
            }
            else
            {
                _dx += m->X;
                _dy += m->Y;
            }

            int buttons = m->Buttons;
            if (buttons == 0) return;
            Flush(); // a click belongs to the place where the movement has ended
            for (var b = 0; b < 5; b++)
            {
                if ((buttons & 1 << (2 * b)) != 0) Press(b + 1, true);
                if ((buttons & 2 << (2 * b)) != 0) Press(b + 1, false);
            }

            if ((buttons & 0x400) != 0) _wheel?.Invoke(m->Data, 0);
            if ((buttons & 0x800) != 0) _wheel?.Invoke(0, m->Data);
        }
    }

    private void Press(int button, bool down)
    {
        if (!down && (_held & 1 << button) == 0) return;
        _held = down ? _held | 1 << button : _held & ~(1 << button);
        _button?.Invoke(button, down);
    }

    public void Dispose()
    {
        try { Enabled = false; }
        catch (ObjectDisposedException) { return; }

        _watch.Dispose();
        _thread.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct Device { public ushort Page, Usage; public uint Flags; public nint Target; }
    [StructLayout(LayoutKind.Sequential)] private struct Area { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Mouse
    {
        [FieldOffset(0)] public ushort Flags;
        [FieldOffset(4)] public ushort Buttons;
        [FieldOffset(6)] public short Data;
        [FieldOffset(12)] public int X;
        [FieldOffset(16)] public int Y;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Msg { public nint Window; public uint Message; public nuint WParam; public nint LParam; public uint Time; public int X, Y; public uint Private; }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(Device* devices, uint count, uint size);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(nint handle, uint command, void* data, uint* size, uint header);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Msg msg, nint window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool ClipCursor(Area* area);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Area area);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
