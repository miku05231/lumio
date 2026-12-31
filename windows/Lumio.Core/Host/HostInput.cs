using System.Buffers;

namespace Lumio.Core;

/// <summary>
/// Applies remote input on its own thread, so that neither the network thread nor the control connection ever
/// waits for Windows. Releases everything that is held when the viewer falls silent.
/// </summary>
sealed class HostInput : IDisposable
{
    static readonly long Silence = Clock.FromMs(1500);
    const int MaxQueue = 1024;
    const int MaxTextQueue = 64;

    readonly record struct Item(byte[]? Data, int Length, uint Seq, Action? Action);

    readonly Func<IInputSink> _factory;
    readonly Action<int, ushort, ushort> _rumble;
    readonly Action _acts;
    readonly bool[] _padAway = new bool[4];
    readonly ILog _log;
    readonly LogThrottle _faults;
    readonly InputReceiver _receiver;
    readonly PreciseWaiter _waiter = new();
    readonly Thread _thread;
    readonly Queue<Item> _queue = new();
    DisplayInfo _target;
    IInputSink? _sink;
    volatile bool _enabled;
    volatile bool _stop;
    bool _held;
    long _lastHeard = Clock.Now;

    /// <param name="acts">Somebody does something: the picture will change soon. Not called for a controller that only lies there.</param>
    public HostInput(Func<IInputSink> factory, DisplayInfo target, bool enabled, Action<int, ushort, ushort> rumble, Action acts, ILog log)
    {
        _factory = factory;
        _target = target;
        _enabled = enabled;
        _rumble = rumble;
        _acts = acts;
        _log = log;
        _faults = new LogThrottle(log, "input");
        _receiver = new InputReceiver(Apply);
        _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "Lumio input" };
        _thread.Start();
    }

    /// <summary>Follows the setting of the person at this computer; switching it off lets go of everything at once.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            Post(new Item(null, 0, 0, () => { if (!_enabled) Release(); }));
        }
    }

    public void SetTarget(DisplayInfo display) => Post(new Item(null, 0, 0, () =>
    {
        Release();
        _target = display;
        _sink?.SetTarget(display);
    }));

    public void Text(string text) => Post(new Item(null, 0, 0, () => { if (Sink() is { } s) s.Text(text); }), text: true);

    /// <summary>Any authenticated datagram shows that the viewer is still there.</summary>
    public void Alive() => Volatile.Write(ref _lastHeard, Clock.Now);

    /// <summary>A new controller numbers its events from ITS own start; forget the sequence state of the previous one.</summary>
    public void NewController() => Post(new Item(null, 0, 0, () =>
    {
        Release();
        _receiver.Reset();
    }));

    public void Datagram(ReadOnlySpan<byte> payload, uint seq)
    {
        if (!_enabled) return;
        var data = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(data);
        Post(new Item(data, payload.Length, seq, null));
    }

    void Post(Item item, bool text = false)
    {
        lock (_queue)
        {
            if (_stop)
            {
                // Closing may race with a datagram that has just been copied; the rented buffer must go back.
                if (item.Data != null) ArrayPool<byte>.Shared.Return(item.Data);
                return;
            }
            if (item.Data != null && _queue.Count >= MaxQueue)
            {
                ArrayPool<byte>.Shared.Return(item.Data);
                _faults.Warn("queue full, datagram dropped");
                return;
            }
            if (text && _queue.Count >= MaxTextQueue)
            {
                _faults.Warn("queue full, text dropped");
                return;
            }
            _queue.Enqueue(item);
        }
        _waiter.Set();
    }

    void Run()
    {
        long gap = long.MaxValue;
        try
        {
            while (!_stop)
            {
                Item item;
                bool any;
                lock (_queue) any = _queue.TryDequeue(out item);
                if (any)
                {
                    try
                    {
                        if (item.Action != null) item.Action();
                        else gap = _receiver.Process(item.Data.AsSpan(0, item.Length), item.Seq, Clock.Now);
                    }
                    catch (Exception e) { _faults.Warn("event failed", e); }
                    if (item.Data != null) ArrayPool<byte>.Shared.Return(item.Data);
                    continue;
                }
                long silent = _held ? Volatile.Read(ref _lastHeard) + Silence : long.MaxValue;
                if (_waiter.Wait(Math.Min(gap, silent)) || _stop) continue;
                long now = Clock.Now;
                try
                {
                    if (now >= gap) gap = _receiver.Tick(now);
                    if (_held && now >= Volatile.Read(ref _lastHeard) + Silence)
                    {
                        _log.Info("input", "viewer is silent, releasing everything");
                        Release();
                    }
                }
                catch (Exception e) { _faults.Warn("event failed", e); }
            }
        }
        catch (Exception e) { _log.Error("input", "thread stopped", e); }
        finally
        {
            if (_sink != null)
            {
                _log.Guard("input", "release", Release);
                _log.Guard("input", "dispose", _sink.Dispose);
            }
        }
    }

    void Release()
    {
        _held = false;
        _sink?.ReleaseAll();
    }

    IInputSink? Sink()
    {
        if (!_enabled || _stop) return null;
        if (_sink != null) return _sink;
        var sink = _factory();
        sink.SetTarget(_target);
        sink.Rumble += _rumble;
        return _sink = sink;
    }

    bool Acts(in InputEvent e)
    {
        if (e.Kind != InputKind.Gamepad || (uint)e.A >= 4) return true;
        bool before = _padAway[e.A];
        return (_padAway[e.A] = !e.Pad.AtRest) || before;
    }

    void Apply(InputEvent e)
    {
        if (e.Kind == InputKind.ReleaseAll) { Release(); return; }
        if (Sink() is not { } s) return;
        if (Acts(e)) _acts();
        switch (e.Kind)
        {
            case InputKind.PointerAbsolute: s.PointerAbsolute(e.A / 65535.0, e.B / 65535.0); break;
            case InputKind.PointerRelative: s.PointerRelative(e.A, e.B); break;
            case InputKind.Button:
                if (e.C != 65535 || e.D != 65535) s.PointerAbsolute(e.C / 65535.0, e.D / 65535.0);
                _held = true;
                s.Button(e.A, e.B != 0);
                break;
            case InputKind.Wheel: s.Wheel(e.A, e.B); break;
            case InputKind.Key: _held = true; s.Key((ushort)e.A, (ushort)e.B, e.C != 0); break;
            case InputKind.Touch: _held = true; s.Touch(e.A, (TouchPhase)e.B, e.C / 65535.0, e.D / 65535.0, e.E / 65535.0); break;
            case InputKind.Gamepad: _held = true; s.Gamepad(e.A, e.Pad); break;
            case InputKind.System: _faults.Warn("phone buttons do nothing on a computer"); break;
        }
    }

    public void Dispose()
    {
        lock (_queue)
        {
            if (_stop) return;
            _stop = true;
            while (_queue.TryDequeue(out var i)) if (i.Data != null) ArrayPool<byte>.Shared.Return(i.Data);
        }
        _waiter.Set();
        _thread.Join();
        if (_sink != null) _sink.Rumble -= _rumble;
        _waiter.Dispose();
    }
}
