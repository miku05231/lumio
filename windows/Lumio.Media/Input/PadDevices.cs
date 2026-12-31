using System.Runtime.InteropServices;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>The controllers on this computer, in four places. Used by one thread only.</summary>
internal interface IPadDevices : IDisposable
{
    /// <summary>Reads all places. True when at least one controller is there.</summary>
    bool Read(Span<PadState> states, Span<bool> there);
    void Rumble(int pad, ushort low, ushort high);
    string? Name(int pad);
}

/// <summary>
/// Controllers through SDL 3 (sdl\SDL3.dll, zlib licence): Xbox, PlayStation 4 and 5, Switch and hundreds of others from its
/// list. They all get the layout of an Xbox controller by the place of the buttons, so the cross of a PS5 controller is A.
/// </summary>
internal sealed unsafe class SdlPadDevices : IPadDevices
{
    private const uint InitGamepad = 0x2000;
    private const uint RumbleMs = 3000;

    // Xbox buttons in the order of SDL_GamepadButton: south, east, west, north, back, guide, start, sticks, shoulders, up, down, left, right
    private static readonly ushort[] Buttons = [0x1000, 0x2000, 0x4000, 0x8000, 0x0020, 0x0400, 0x0010, 0x0040, 0x0080, 0x0100, 0x0200, 0x0001, 0x0002, 0x0004, 0x0008];

    private static class Sdl
    {
        public static delegate* unmanaged[Cdecl]<byte*, byte*, byte> SetHint;
        public static delegate* unmanaged[Cdecl]<uint, byte> InitSubSystem;
        public static delegate* unmanaged[Cdecl]<uint, void> QuitSubSystem;
        public static delegate* unmanaged[Cdecl]<byte, void> SetJoystickEventsEnabled, SetGamepadEventsEnabled;
        public static delegate* unmanaged[Cdecl]<void> UpdateGamepads;
        public static delegate* unmanaged[Cdecl]<uint, uint, void> FlushEvents;
        public static delegate* unmanaged[Cdecl]<int*, uint*> GetGamepads;
        public static delegate* unmanaged[Cdecl]<void*, void> Free;
        public static delegate* unmanaged[Cdecl]<uint, nint> OpenGamepad;
        public static delegate* unmanaged[Cdecl]<nint, void> CloseGamepad;
        public static delegate* unmanaged[Cdecl]<nint, byte> GamepadConnected;
        public static delegate* unmanaged[Cdecl]<nint, int, short> GetAxis;
        public static delegate* unmanaged[Cdecl]<nint, int, byte> GetButton;
        public static delegate* unmanaged[Cdecl]<nint, ushort, ushort, uint, byte> Rumble;
        public static delegate* unmanaged[Cdecl]<nint, byte*> GetName;
        public static delegate* unmanaged[Cdecl]<byte*> GetError;

        private static bool? _loaded;

        public static bool Load()
        {
            if (_loaded is { } known) return known;
            _loaded = false;
            var path = new[] { Environment.GetEnvironmentVariable("LUMIO_SDL"), Path.Combine(AppContext.BaseDirectory, "sdl", "SDL3.dll"), Path.Combine(AppContext.BaseDirectory, "SDL3.dll") }
                .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
            if (path == null || !NativeLibrary.TryLoad(path, out var library)) return false;
            nint At(string name) => NativeLibrary.GetExport(library, "SDL_" + name);
            try
            {
                SetHint = (delegate* unmanaged[Cdecl]<byte*, byte*, byte>)At("SetHint");
                InitSubSystem = (delegate* unmanaged[Cdecl]<uint, byte>)At("InitSubSystem");
                QuitSubSystem = (delegate* unmanaged[Cdecl]<uint, void>)At("QuitSubSystem");
                SetJoystickEventsEnabled = (delegate* unmanaged[Cdecl]<byte, void>)At("SetJoystickEventsEnabled");
                SetGamepadEventsEnabled = (delegate* unmanaged[Cdecl]<byte, void>)At("SetGamepadEventsEnabled");
                UpdateGamepads = (delegate* unmanaged[Cdecl]<void>)At("UpdateGamepads");
                FlushEvents = (delegate* unmanaged[Cdecl]<uint, uint, void>)At("FlushEvents");
                GetGamepads = (delegate* unmanaged[Cdecl]<int*, uint*>)At("GetGamepads");
                Free = (delegate* unmanaged[Cdecl]<void*, void>)At("free");
                OpenGamepad = (delegate* unmanaged[Cdecl]<uint, nint>)At("OpenGamepad");
                CloseGamepad = (delegate* unmanaged[Cdecl]<nint, void>)At("CloseGamepad");
                GamepadConnected = (delegate* unmanaged[Cdecl]<nint, byte>)At("GamepadConnected");
                GetAxis = (delegate* unmanaged[Cdecl]<nint, int, short>)At("GetGamepadAxis");
                GetButton = (delegate* unmanaged[Cdecl]<nint, int, byte>)At("GetGamepadButton");
                Rumble = (delegate* unmanaged[Cdecl]<nint, ushort, ushort, uint, byte>)At("RumbleGamepad");
                GetName = (delegate* unmanaged[Cdecl]<nint, byte*>)At("GetGamepadName");
                GetError = (delegate* unmanaged[Cdecl]<byte*>)At("GetError");
                _loaded = true;
            }
            catch (EntryPointNotFoundException ex) { MediaLog.Warn("SDL", ex); }

            return _loaded.Value;
        }

        public static void Hint(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
        {
            fixed (byte* n = name, v = value) SetHint(n, v);
        }
    }

    private struct Place
    {
        public nint Pad;
        public uint Id;
        public string? Name;
        public ushort Low, High;
        public long RumbleUntil;
    }

    private readonly Place[] _places = new Place[4];
    private long _look;

    private SdlPadDevices() { }

    /// <summary>Null when SDL is missing or does not start.</summary>
    public static SdlPadDevices? Open()
    {
        if (!Sdl.Load()) return null;
        // There is no SDL window whose focus could count; the session itself knows when the controller belongs to it.
        Sdl.Hint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS"u8, "1"u8);
        // Our thread has no message loop, so SDL notices new controllers on a thread of its own.
        Sdl.Hint("SDL_JOYSTICK_THREAD"u8, "1"u8);
        Sdl.Hint("SDL_APP_NAME"u8, "Lumio"u8);
        if (Sdl.InitSubSystem(InitGamepad) == 0)
        {
            MediaLog.Warn("SDL does not start: " + Marshal.PtrToStringUTF8((nint)Sdl.GetError()));
            return null;
        }

        Sdl.SetJoystickEventsEnabled(0);
        Sdl.SetGamepadEventsEnabled(0);
        return new SdlPadDevices();
    }

    public string? Name(int pad) => _places[pad].Name;

    public bool Read(Span<PadState> states, Span<bool> there)
    {
        Sdl.UpdateGamepads();
        var now = Clock.Now;
        if (now >= _look)
        {
            _look = now + Clock.FromMs(500);
            Look();
            Sdl.FlushEvents(0, 0xFFFF); // nobody reads them
        }

        var any = false;
        for (var i = 0; i < _places.Length; i++)
        {
            ref var p = ref _places[i];
            if (p.Pad != 0 && Sdl.GamepadConnected(p.Pad) == 0)
            {
                MediaLog.Info($"Controller {i + 1} is gone: {p.Name}");
                Sdl.CloseGamepad(p.Pad);
                p = default;
            }

            there[i] = p.Pad != 0;
            states[i] = there[i] ? State(p.Pad) : default;
            any |= there[i];
            // A rumble lasts until the game changes it, but SDL wants to know for how long.
            if (there[i] && (p.Low | p.High) != 0 && now >= p.RumbleUntil) Send(ref p, now);
        }

        return any;
    }

    private void Look()
    {
        int count;
        var ids = Sdl.GetGamepads(&count);
        if (ids == null) return;
        for (var k = 0; k < count; k++)
        {
            var id = ids[k];
            if (Array.Exists(_places, p => p.Pad != 0 && p.Id == id)) continue;
            var free = Array.FindIndex(_places, p => p.Pad == 0);
            if (free < 0) break;
            var pad = Sdl.OpenGamepad(id);
            if (pad == 0) continue;
            var name = Marshal.PtrToStringUTF8((nint)Sdl.GetName(pad));
            _places[free] = new Place { Pad = pad, Id = id, Name = name };
            MediaLog.Info($"Controller {free + 1}: {name}");
        }

        Sdl.Free(ids);
    }

    private static PadState State(nint pad)
    {
        ushort buttons = 0;
        for (var i = 0; i < Buttons.Length; i++) if (Sdl.GetButton(pad, i) != 0) buttons |= Buttons[i];
        // SDL counts downwards, XInput upwards: ~ is what SDL itself does with an Xbox controller. The triggers go from 0 to 32767.
        static short Up(short v) => (short)~v;
        static byte Trigger(short v) => (byte)(Math.Clamp((int)v, 0, 32767) >> 7);
        return new PadState(buttons, Trigger(Sdl.GetAxis(pad, 4)), Trigger(Sdl.GetAxis(pad, 5)),
            Sdl.GetAxis(pad, 0), Up(Sdl.GetAxis(pad, 1)), Sdl.GetAxis(pad, 2), Up(Sdl.GetAxis(pad, 3)));
    }

    public void Rumble(int pad, ushort low, ushort high)
    {
        ref var p = ref _places[pad];
        if (p.Pad == 0) return;
        (p.Low, p.High) = (low, high);
        Send(ref p, Clock.Now);
    }

    private static void Send(ref Place p, long now)
    {
        Sdl.Rumble(p.Pad, p.Low, p.High, RumbleMs);
        p.RumbleUntil = now + Clock.FromMs(RumbleMs * 2 / 3.0);
    }

    public void Dispose()
    {
        for (var i = 0; i < _places.Length; i++)
        {
            if (_places[i].Pad == 0) continue;
            Sdl.Rumble(_places[i].Pad, 0, 0, 0);
            Sdl.CloseGamepad(_places[i].Pad);
            _places[i] = default;
        }

        Sdl.QuitSubSystem(InitGamepad);
    }
}

/// <summary>Xbox controllers through Windows itself, for the case that SDL is missing.</summary>
internal sealed class XInputPadDevices : IPadDevices
{
    private readonly bool[] _there = new bool[4];
    private long _probe;
    private int _probed;

    public string? Name(int pad) => _there[pad] ? "Xbox" : null;

    public bool Read(Span<PadState> states, Span<bool> there)
    {
        // Asking for an absent controller is slow in Windows, so only one empty place is tried at a time.
        var now = Clock.Now;
        var look = now >= _probe;
        var any = false;
        for (var i = 0; i < 4; i++)
        {
            RawState raw = default;
            _there[i] = (_there[i] || look && i == _probed) && XInputGetState((uint)i, out raw) == 0;
            there[i] = _there[i];
            states[i] = there[i] ? new PadState(raw.Buttons, raw.Lt, raw.Rt, raw.Lx, raw.Ly, raw.Rx, raw.Ry) : default;
            any |= there[i];
        }

        if (look)
        {
            _probed = (_probed + 1) % 4;
            _probe = now + Clock.FromMs(250);
        }

        return any;
    }

    public void Rumble(int pad, ushort low, ushort high)
    {
        if (!_there[pad]) return;
        var v = new Vibration { Low = low, High = high };
        XInputSetState((uint)pad, ref v);
    }

    public void Dispose()
    {
        for (var i = 0; i < 4; i++) Rumble(i, 0, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawState { public uint Packet; public ushort Buttons; public byte Lt, Rt; public short Lx, Ly, Rx, Ry; }
    [StructLayout(LayoutKind.Sequential)] private struct Vibration { public ushort Low, High; }
    [DllImport("xinput1_4.dll")] private static extern uint XInputGetState(uint pad, out RawState state);
    [DllImport("xinput1_4.dll")] private static extern uint XInputSetState(uint pad, ref Vibration vibration);
}
