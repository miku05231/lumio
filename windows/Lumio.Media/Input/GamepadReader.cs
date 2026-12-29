using System.Runtime.InteropServices;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>Reads game controllers at 250 Hz while one is connected, and looks for new ones once a second otherwise.</summary>
public sealed class GamepadReader : IDisposable
{
    public delegate void StateHandler(int pad, in PadState state);

    private readonly StateHandler _onState;
    private readonly ManualResetEvent _stop = new(false);
    private readonly Thread _thread;
    private readonly bool[] _connected = new bool[4];
    private volatile bool _active = true;
    private int _disposed;

    /// <summary>A controller came or went. Raised on the polling thread.</summary>
    public event Action<int, bool>? ConnectionChanged;

    /// <param name="onState">Called on the polling thread for changes, and as a refresh while something is held.</param>
    public GamepadReader(StateHandler onState)
    {
        _onState = onState;
        _thread = new Thread(Run) { IsBackground = true, Name = "Lumio gamepads", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Set to false when the window loses the focus; everything held is let go once.</summary>
    public bool Active { get => _active; set => _active = value; }

    public bool IsConnected(int pad) => pad is >= 0 and < 4 && _connected[pad];

    public void Rumble(int pad, ushort low, ushort high)
    {
        if (!IsConnected(pad)) return;
        var v = new Vibration { Low = low, High = high };
        XInputSetState((uint)pad, ref v);
    }

    private void Run()
    {
        using var waiter = new PreciseWaiter();
        var stop = _stop.SafeWaitHandle.DangerousGetHandle();
        var last = new PadState[4];
        var repeats = new int[4];
        var sent = new long[4];
        long probe = 0;
        var probed = 0;
        try
        {
            while (true)
            {
                var now = Clock.Now;
                // Asking for an absent controller is slow in Windows, so only one empty slot is tried at a time.
                var look = now >= probe;
                var any = false;
                for (var i = 0; i < 4; i++)
                {
                    if (!_connected[i])
                    {
                        if (!look || i != probed) continue;
                    }

                    if (XInputGetState((uint)i, out var raw) != 0)
                    {
                        if (!_connected[i]) continue;
                        _connected[i] = false;
                        last[i] = default;
                        _onState(i, default);
                        ConnectionChanged?.Invoke(i, false);
                        continue;
                    }

                    if (!_connected[i])
                    {
                        _connected[i] = true;
                        ConnectionChanged?.Invoke(i, true);
                    }

                    any = true;
                    var state = _active ? new PadState(raw.Buttons, raw.Lt, raw.Rt, raw.Lx, raw.Ly, raw.Rx, raw.Ry) : default;
                    if (state != last[i]) repeats[i] = 3; // the states travel without acknowledgement
                    else if (repeats[i] > 0) repeats[i]--;
                    else if (state == default || now - sent[i] < Clock.FromMs(100)) continue;
                    last[i] = state;
                    sent[i] = now;
                    _onState(i, state);
                }

                if (look)
                {
                    probed = (probed + 1) % 4;
                    probe = now + Clock.FromMs(250);
                }

                if (waiter.Wait([stop], any ? now + Clock.FromMs(4) : probe) == 0) return;
            }
        }
        catch (DllNotFoundException ex) { MediaLog.Warn("No XInput", ex); }
        catch (Exception ex) { MediaLog.Error("Gamepad thread", ex); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        for (var i = 0; i < 4; i++) Rumble(i, 0, 0);
        _stop.Set();
        _thread.Join();
        _stop.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawState { public uint Packet; public ushort Buttons; public byte Lt, Rt; public short Lx, Ly, Rx, Ry; }
    [StructLayout(LayoutKind.Sequential)] private struct Vibration { public ushort Low, High; }
    [DllImport("xinput1_4.dll")] private static extern uint XInputGetState(uint pad, out RawState state);
    [DllImport("xinput1_4.dll")] private static extern uint XInputSetState(uint pad, ref Vibration vibration);
}
