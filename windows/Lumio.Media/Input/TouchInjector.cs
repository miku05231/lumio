using System.Runtime.InteropServices;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>Up to ten fingers through a synthetic touch device. Windows drops contacts that are not repeated, so a timer does that.</summary>
internal sealed unsafe class TouchInjector : IDisposable
{
    private const int Max = 10;
    private const uint InRange = 2, InContact = 4, Primary = 0x2000, Down = 0x10000, Update = 0x20000, Up = 0x40000, Canceled = 0x8000, New = 1, Confidence = 0x4000;

    private struct Contact { public bool Active; public int Remote, X, Y; public uint Pressure; public bool First; }

    private readonly object _gate = new();
    private readonly Contact[] _contacts = new Contact[Max];
    private readonly Timer _refresh;
    private nint _device;
    private bool _unavailable;
    private long _lastFrame;

    public TouchInjector() => _refresh = new Timer(_ => Refresh(), null, Timeout.Infinite, Timeout.Infinite);

    public void Apply(int remote, TouchPhase phase, int x, int y, double pressure)
    {
        lock (_gate)
        {
            var slot = Array.FindIndex(_contacts, c => c.Active && c.Remote == remote);
            if (phase == TouchPhase.Down)
            {
                if (slot >= 0) Frame(slot, Up | Canceled); // the release got lost
                else slot = Array.FindIndex(_contacts, c => !c.Active);
                if (slot < 0 || !Ready()) return;
                _contacts[slot] = new Contact { Active = true, Remote = remote, X = x, Y = y, Pressure = Scale(pressure), First = !Array.Exists(_contacts, c => c.Active) };
                Frame(slot, Down | InRange | InContact | New);
                _refresh.Change(30, 30);
                return;
            }

            if (slot < 0) return;
            ref var contact = ref _contacts[slot];
            (contact.X, contact.Y) = (x, y);
            if (phase == TouchPhase.Move)
            {
                contact.Pressure = Scale(pressure);
                Frame(slot, Update | InRange | InContact);
                return;
            }

            Frame(slot, phase == TouchPhase.Cancel ? Up | Canceled : Up);
            End(slot);
        }
    }

    public void CancelAll()
    {
        lock (_gate)
            for (var i = 0; i < Max; i++)
            {
                if (!_contacts[i].Active) continue;
                Frame(i, Up | Canceled);
                End(i);
            }
    }

    private void End(int slot)
    {
        _contacts[slot].Active = false;
        if (!Array.Exists(_contacts, c => c.Active)) _refresh.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private static uint Scale(double pressure) => (uint)Math.Clamp(pressure <= 0 ? 512 : pressure * 1024, 1, 1024);

    private void Refresh()
    {
        lock (_gate)
        {
            if (Clock.Now - _lastFrame < Clock.FromMs(25)) return;
            var any = Array.FindIndex(_contacts, c => c.Active);
            if (any >= 0) Frame(any, Update | InRange | InContact);
        }
    }

    /// <summary>One frame has to carry every finger that is down, not only the one that changed.</summary>
    private void Frame(int changed, uint flags)
    {
        if (_device == 0) return;
        using var dpi = new DpiScope();
        var infos = stackalloc TypeInfo[Max];
        var n = 0u;
        for (var i = 0; i < Max; i++)
        {
            ref var c = ref _contacts[i];
            if (!c.Active) continue;
            var t = new TypeInfo { Type = 2 };
            t.Touch.Pointer.Type = 2;
            t.Touch.Pointer.Id = (uint)i;
            t.Touch.Pointer.Flags = (i == changed ? flags : Update | InRange | InContact) | Confidence | (c.First ? Primary : 0);
            (t.Touch.Pointer.X, t.Touch.Pointer.Y) = (c.X, c.Y);
            t.Touch.Mask = 7; // contact area, orientation, pressure
            (t.Touch.Left, t.Touch.Top, t.Touch.Right, t.Touch.Bottom) = (c.X - 4, c.Y - 4, c.X + 4, c.Y + 4);
            t.Touch.Orientation = 90;
            t.Touch.Pressure = c.Pressure;
            infos[n++] = t;
        }

        _lastFrame = Clock.Now;
        if (n > 0 && !InjectSyntheticPointerInput(_device, infos, n))
            MediaLog.Debug($"Touch frame refused: error {Marshal.GetLastWin32Error()}");
    }

    private bool Ready()
    {
        if (_device != 0) return true;
        if (_unavailable) return false;
        _device = CreateSyntheticPointerDevice(2, Max, 1);
        if (_device != 0) return true;
        _unavailable = true;
        MediaLog.Warn($"Touch input is not available: error {Marshal.GetLastWin32Error()}");
        return false;
    }

    public void Dispose()
    {
        CancelAll();
        _refresh.Dispose();
        lock (_gate)
        {
            if (_device != 0) DestroySyntheticPointerDevice(_device);
            _device = 0;
            _unavailable = true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInfo
    {
        public uint Type, Id, Frame, Flags;
        public nint Source, Target;
        public int X, Y, HimetricX, HimetricY, RawX, RawY, RawHimetricX, RawHimetricY;
        public uint Time, History;
        public int InputData;
        public uint KeyStates;
        public ulong Performance;
        public int ButtonChange;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TouchInfo
    {
        public PointerInfo Pointer;
        public uint Flags, Mask;
        public int Left, Top, Right, Bottom, RawLeft, RawTop, RawRight, RawBottom;
        public uint Orientation, Pressure;
    }

    [StructLayout(LayoutKind.Sequential)] private struct TypeInfo { public uint Type; public TouchInfo Touch; }
    [DllImport("user32.dll", SetLastError = true)] private static extern nint CreateSyntheticPointerDevice(uint type, uint max, uint feedback);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool InjectSyntheticPointerInput(nint device, TypeInfo* info, uint count);
    [DllImport("user32.dll")] private static extern void DestroySyntheticPointerDevice(nint device);
}
