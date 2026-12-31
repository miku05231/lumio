using Lumio.Core;

namespace Lumio.Media;

/// <summary>
/// Hands the states of the controllers to a session. All sessions share one thread that reads at 250 Hz while a controller is
/// connected and looks for new ones otherwise; without a session no controller is held open.
/// </summary>
public sealed class GamepadReader : IDisposable
{
    public delegate void StateHandler(int pad, in PadState state);

    private readonly StateHandler _onState;
    private readonly Func<bool>? _wanted;
    private readonly bool[] _connected = new bool[4];
    private readonly PadState[] _last = new PadState[4];
    private readonly int[] _repeats = new int[4];
    private readonly long[] _sent = new long[4];
    private int _disposed;

    /// <summary>A controller came or went. Raised on the reading thread.</summary>
    public event Action<int, bool>? ConnectionChanged;

    /// <param name="onState">Called on the reading thread for changes, and as a refresh while something is held.</param>
    /// <param name="wanted">False while the picture has not got the focus: everything held is then let go once.</param>
    public GamepadReader(StateHandler onState, Func<bool>? wanted = null)
    {
        (_onState, _wanted) = (onState, wanted);
        Hub.Add(this);
    }

    public bool IsConnected(int pad) => pad is >= 0 and < 4 && Volatile.Read(ref _connected[pad]);

    /// <summary>Until the next call. From any thread.</summary>
    public void Rumble(int pad, ushort low, ushort high)
    {
        if (IsConnected(pad)) Hub.Rumble(pad, low, high);
    }

    private void Deliver(ReadOnlySpan<PadState> states, ReadOnlySpan<bool> there)
    {
        var now = Clock.Now;
        var active = _wanted?.Invoke() ?? true;
        for (var i = 0; i < 4; i++)
        {
            if (there[i] != _connected[i])
            {
                Volatile.Write(ref _connected[i], there[i]);
                if (!there[i] && _last[i] != default) _onState(i, default);
                if (!there[i]) _last[i] = default;
                ConnectionChanged?.Invoke(i, there[i]);
            }

            if (!there[i]) continue;
            var state = active ? states[i] : default;
            // A stick at rest trembles by a few steps. Passed on, that would keep the other computer busy for a controller that only lies there.
            if (state != default && state.AtRest && _last[i].AtRest && state.Way(_last[i]) < 512) state = _last[i];
            if (state != _last[i]) _repeats[i] = 3; // the states travel without acknowledgement
            else if (_repeats[i] > 0) _repeats[i]--;
            else if (state.AtRest || now - _sent[i] < Clock.FromMs(100)) continue;
            _last[i] = state;
            _sent[i] = now;
            _onState(i, state);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) Hub.Remove(this);
    }

    private static class Hub
    {
        private static readonly object Gate = new();
        private static readonly List<GamepadReader> Readers = [];
        private static readonly AutoResetEvent Wake = new(false);
        private static readonly (ushort Low, ushort High)?[] Wishes = new (ushort, ushort)?[4];
        private static Thread? _thread;

        public static void Add(GamepadReader reader)
        {
            lock (Gate)
            {
                Readers.Add(reader);
                if (_thread == null)
                {
                    _thread = new Thread(Run) { IsBackground = true, Name = "Lumio gamepads", Priority = ThreadPriority.AboveNormal };
                    _thread.Start();
                }
            }

            Wake.Set();
        }

        /// <summary>After this the reader is not called any more, except when it leaves from its own call.</summary>
        public static void Remove(GamepadReader reader)
        {
            lock (Gate)
            {
                Readers.Remove(reader);
                // What the game of this session had set must not go on.
                for (var i = 0; i < 4; i++) if (reader._connected[i]) Wishes[i] = (0, 0);
            }

            Wake.Set();
        }

        public static void Rumble(int pad, ushort low, ushort high)
        {
            lock (Gate) Wishes[pad] = (low, high);
            Wake.Set();
        }

        private static void Run()
        {
            using var waiter = new PreciseWaiter();
            var wake = Wake.SafeWaitHandle.DangerousGetHandle();
            IPadDevices? devices = null;
            var states = new PadState[4];
            var there = new bool[4];
            while (true)
            {
                try
                {
                    bool needed;
                    lock (Gate) needed = Readers.Count > 0;
                    if (!needed)
                    {
                        devices?.Dispose();
                        devices = null;
                        lock (Gate) Array.Clear(Wishes);
                        Wake.WaitOne();
                        continue;
                    }

                    if (devices == null)
                    {
                        devices = SdlPadDevices.Open();
                        if (devices == null)
                        {
                            MediaLog.Info("SDL is missing, only Xbox controllers work");
                            devices = new XInputPadDevices();
                        }
                    }

                    var any = devices.Read(states, there);
                    // Under the lock, so that a session that has just been closed hears nothing any more. The handlers only queue.
                    lock (Gate)
                    {
                        foreach (var reader in Readers.ToArray()) reader.Deliver(states, there);
                        for (var i = 0; i < 4; i++)
                        {
                            if (Wishes[i] is not { } w) continue;
                            Wishes[i] = null;
                            devices.Rumble(i, w.Low, w.High);
                        }
                    }

                    waiter.Wait([wake], Clock.Now + Clock.FromMs(any ? 4 : 250));
                }
                catch (Exception ex)
                {
                    // A driver of a controller can do anything. The others and the next try must still work.
                    MediaLog.Error("Gamepad thread", ex);
                    try { devices?.Dispose(); } catch (Exception) { /* already broken */ }
                    devices = null;
                    Thread.Sleep(2000);
                }
            }
        }
    }
}
