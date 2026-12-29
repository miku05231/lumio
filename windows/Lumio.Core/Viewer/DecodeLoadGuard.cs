namespace Lumio.Core;

/// <summary>
/// Follows the decode load reports of a presenter. While the decoder cannot keep up, the host is asked once
/// for the rate the decoder can sustain, never above the user's choice. After a quiet period the user's
/// choice is tried again; when that fails the next quiet period is twice as long, up to the limit.
/// The guard shares the session's wish lock: the user's choice and these decisions change together.
/// </summary>
sealed class DecodeLoadGuard : IDisposable
{
    readonly object _gate;
    readonly IDecodeLoad _load;
    readonly Func<int> _chosen;
    readonly Action<int> _ask;
    readonly long _baseTicks, _maxTicks;
    readonly PreciseWaiter _wake = new();
    readonly Thread _thread;
    bool _stop, _active, _trial;
    int _asked;                          // the rate asked for because of an overload; 0 = the user's rate is in effect
    long _retryAt, _waitTicks;           // next decision in Stopwatch ticks (0 = none); current quiet period

    public DecodeLoadGuard(object gate, IDecodeLoad load, Func<int> chosen, Action<int> ask, TimeSpan quiet, TimeSpan quietMax)
    {
        _gate = gate;
        _load = load;
        _chosen = chosen;
        _ask = ask;
        _baseTicks = Math.Max(1, (long)(quiet.Ticks * (double)Clock.Frequency / TimeSpan.TicksPerSecond));
        _maxTicks = Math.Max(_baseTicks, (long)(quietMax.Ticks * (double)Clock.Frequency / TimeSpan.TicksPerSecond));
        _waitTicks = _baseTicks;
        _load.Overloaded += OnOverloaded;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Lumio decode load" };
        _thread.Start();
    }

    /// <summary>The user's choice; 0 means the default rate of the protocol.</summary>
    int Chosen()
    {
        int fps = _chosen();
        return fps > 0 ? fps : 60;
    }

    /// <summary>The presenter says it cannot keep up with the rate it is fed; <paramref name="rate"/> is what it can sustain.</summary>
    void OnOverloaded(double rate)
    {
        if (!(rate >= 1) || double.IsInfinity(rate)) return;
        int sustained = (int)Math.Round(rate, MidpointRounding.AwayFromZero);
        lock (_gate)
        {
            if (_stop || !_active) return;
            if (_trial)
            {
                // The user's rate did not hold: wait twice as long before trying it again.
                _trial = false;
                _waitTicks = Math.Min(_waitTicks * 2, _maxTicks);
            }
            // Every report starts a new quiet period.
            _retryAt = Clock.Now + _waitTicks;
            if (sustained < Chosen() && sustained != _asked)
            {
                _asked = sustained;
                _ask(sustained);
            }
        }
        _wake.Set();
    }

    void Loop()
    {
        while (true)
        {
            long due;
            lock (_gate)
            {
                if (_stop) return;
                due = _retryAt;
            }
            if (due == 0) { _wake.Wait(long.MaxValue); continue; }
            if (Clock.Now < due) { _wake.Wait(due); continue; }
            lock (_gate)
            {
                if (_stop) return;
                if (!_active) { _retryAt = 0; continue; }
                if (_retryAt == 0 || Clock.Now < _retryAt) continue;
                if (_trial)
                {
                    // The user's rate held for a whole quiet period: the next failure starts from the base wait.
                    _trial = false;
                    _retryAt = 0;
                    _waitTicks = _baseTicks;
                    continue;
                }
                if (_asked == 0) { _retryAt = 0; continue; }
                // The quiet period passed: try the user's choice again and watch whether it holds.
                _trial = true;
                _asked = 0;
                _retryAt = Clock.Now + _waitTicks;
                _ask(Chosen());
            }
        }
    }

    /// <summary>A new stream began with the user's rate in effect.</summary>
    public void StreamStarted()
    {
        lock (_gate)
        {
            if (_stop) return;
            _active = true;
            _asked = 0;
            _trial = false;
            _retryAt = 0;
            _waitTicks = _baseTicks;
        }
        _wake.Set();
    }

    /// <summary>The stream ended; no further wish is sent until another stream starts.</summary>
    public void StreamEnded()
    {
        lock (_gate)
        {
            _active = false;
            _asked = 0;
            _trial = false;
            _retryAt = 0;
            _waitTicks = _baseTicks;
        }
        _wake.Set();
    }

    /// <summary>The user chose a rate; it replaces every rate this guard asked for, and the backoff starts over.</summary>
    public void ChoiceChanged()
    {
        lock (_gate)
        {
            _asked = 0;
            _trial = false;
            _retryAt = 0;
            _waitTicks = _baseTicks;
        }
        _wake.Set();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stop) return;
            _stop = true;
        }
        _load.Overloaded -= OnOverloaded;
        _wake.Set();
        if (Thread.CurrentThread != _thread) _thread.Join();
        _wake.Dispose();
    }
}
