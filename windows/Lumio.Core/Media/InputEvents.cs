using System.Buffers.Binary;

namespace Lumio.Core;

enum InputKind : byte
{
    PointerAbsolute = 1, PointerRelative, Button, Wheel, Key, Touch, Gamepad, System, ReleaseAll,
}

/// <summary>One event of PROTOCOL.md 4.5. A, B, C... hold the fields in wire order.</summary>
struct InputEvent
{
    public InputKind Kind;
    public uint Id;
    public int A, B, C, D, E;
    public PadState Pad;

    public readonly bool Discrete => Kind is not (InputKind.PointerAbsolute or InputKind.PointerRelative or InputKind.Gamepad);

    /// <summary>Length after the kind byte, 0 for an unknown kind.</summary>
    static int Length(byte kind) => kind switch { 1 => 4, 2 => 4, 3 => 10, 4 => 8, 5 => 9, 6 => 12, 7 => 13, 8 => 5, 9 => 4, _ => 0 };

    /// <summary>Reads one event and moves on. False at the end, at an unknown kind and at a value out of range.</summary>
    public static bool TryRead(ref ReadOnlySpan<byte> p, out InputEvent e)
    {
        e = default;
        if (p.IsEmpty) return false;
        int length = Length(p[0]);
        if (length == 0 || p.Length < 1 + length) return false;
        e.Kind = (InputKind)p[0];
        var f = p.Slice(1, length);
        p = p[(1 + length)..];
        if (e.Discrete) { e.Id = BinaryPrimitives.ReadUInt32BigEndian(f); f = f[4..]; }
        switch (e.Kind)
        {
            case InputKind.PointerAbsolute: e.A = U16(f, 0); e.B = U16(f, 2); return true;
            case InputKind.PointerRelative: e.A = I16(f, 0); e.B = I16(f, 2); return true;
            case InputKind.Button: e.A = f[0]; e.B = f[1]; e.C = U16(f, 2); e.D = U16(f, 4); return e.A is >= 1 and <= 5 && e.B <= 1;
            case InputKind.Wheel: e.A = I16(f, 0); e.B = I16(f, 2); return true;
            case InputKind.Key: e.A = U16(f, 0); e.B = U16(f, 2); e.C = f[4]; return e.A <= 254 && e.C <= 1;
            case InputKind.Touch: e.A = f[0]; e.B = f[1]; e.C = U16(f, 2); e.D = U16(f, 4); e.E = U16(f, 6); return e.B <= 3;
            case InputKind.Gamepad:
                e.A = f[0];
                e.Pad = new PadState((ushort)U16(f, 1), f[3], f[4], (short)I16(f, 5), (short)I16(f, 7), (short)I16(f, 9), (short)I16(f, 11));
                return e.A < 4;
            case InputKind.System: e.A = f[0]; return e.A is >= 1 and <= 5;
            default: return true;
        }
    }

    static int U16(ReadOnlySpan<byte> p, int at) => BinaryPrimitives.ReadUInt16BigEndian(p[at..]);
    static int I16(ReadOnlySpan<byte> p, int at) => BinaryPrimitives.ReadInt16BigEndian(p[at..]);

    /// <summary>Writes the event and returns its length.</summary>
    public readonly int Write(Span<byte> p)
    {
        p[0] = (byte)Kind;
        var f = p[1..];
        if (Discrete) { BinaryPrimitives.WriteUInt32BigEndian(f, Id); f = f[4..]; }
        switch (Kind)
        {
            case InputKind.PointerAbsolute: case InputKind.PointerRelative: case InputKind.Wheel: P16(f, 0, A); P16(f, 2, B); break;
            case InputKind.Button: f[0] = (byte)A; f[1] = (byte)B; P16(f, 2, C); P16(f, 4, D); break;
            case InputKind.Key: P16(f, 0, A); P16(f, 2, B); f[4] = (byte)C; break;
            case InputKind.Touch: f[0] = (byte)A; f[1] = (byte)B; P16(f, 2, C); P16(f, 4, D); P16(f, 6, E); break;
            case InputKind.Gamepad:
                f[0] = (byte)A; P16(f, 1, Pad.Buttons); f[3] = Pad.Lt; f[4] = Pad.Rt;
                P16(f, 5, Pad.Lx); P16(f, 7, Pad.Ly); P16(f, 9, Pad.Rx); P16(f, 11, Pad.Ry); break;
            case InputKind.System: f[0] = (byte)A; break;
        }
        return 1 + Length((byte)Kind);
    }

    static void P16(Span<byte> p, int at, int value) => BinaryPrimitives.WriteUInt16BigEndian(p[at..], unchecked((ushort)value));
}

/// <summary>
/// Viewer side: merges continuous motion to at most one datagram per millisecond, sends discrete events at once,
/// repeats them in the next datagrams, and adds a few repeats of its own when nothing else would carry them.
/// </summary>
sealed class InputSender(DatagramSealer sealer, Action<byte[], int> send, Action wake)
{
    static readonly long Gap = Clock.FromMs(1);
    static readonly long[] Repeats = [Clock.FromMs(5), Clock.FromMs(15), Clock.FromMs(40)];
    static readonly long[] Settles = [Clock.FromMs(8), Clock.FromMs(40)];
    // The protocol asks for the last two; four cost a few bytes and survive bursts of loss. Ids make extra repeats harmless.
    const int History = 4;

    readonly object _gate = new();
    readonly byte[] _datagram = new byte[Datagram.DefaultSize];
    readonly InputEvent[] _history = new InputEvent[History];
    uint _nextId;
    bool _absolute;
    int _x, _y;
    long _dx, _dy;
    readonly PadState[] _pads = new PadState[4];
    int _padsChanged, _padsActive;
    long _lastSent, _repeatFrom;
    int _repeat = Repeats.Length;
    // The last position or stick state is sent again shortly after motion ended, in case its datagram got lost.
    long _settleFrom;
    int _settle = Settles.Length, _settlePads;
    bool _settlePointer;
    readonly HashSet<int> _held = [];

    /// <summary>True while a key, button, touch or stick is held: the host must hear from us often.</summary>
    public bool Holding { get { lock (_gate) return _held.Count > 0 || _padsActive != 0; } }

    public void PointerAbsolute(ushort x, ushort y) { lock (_gate) { _x = x; _y = y; _absolute = _settlePointer = true; Settle(); Continuous(); } }

    public void PointerRelative(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        lock (_gate) { _dx += dx; _dy += dy; Continuous(); }
    }

    public void Gamepad(int pad, in PadState state)
    {
        if ((uint)pad >= 4) return;
        lock (_gate)
        {
            if (_pads[pad] == state && (_padsActive >> pad & 1) == 0 && state == default) return;
            _pads[pad] = state;
            _padsChanged |= 1 << pad;
            _settlePads |= 1 << pad;
            Settle();
            if (state == default) _padsActive &= ~(1 << pad); else _padsActive |= 1 << pad;
            Continuous();
        }
    }

    public void Discrete(InputEvent e)
    {
        lock (_gate)
        {
            switch (e.Kind)
            {
                case InputKind.Button: Hold(1000 + e.A, e.B != 0); break;
                case InputKind.Key: Hold(e.A, e.C != 0); break;
                case InputKind.Touch: Hold(2000 + e.A, e.B < 2); break;
                case InputKind.ReleaseAll: _held.Clear(); _padsActive = 0; Array.Clear(_pads); break;
            }
            e.Id = _nextId;
            long now = Clock.Now;
            _repeat = 0;
            _repeatFrom = now;
            Flush(now, e);
        }
        wake();
    }

    void Hold(int what, bool down) { if (down) _held.Add(what); else _held.Remove(what); }

    void Settle() { _settle = 0; _settleFrom = Clock.Now; }

    void Continuous()
    {
        long now = Clock.Now;
        if (now - _lastSent >= Gap) Flush(now);
        else wake();
    }

    /// <summary>Sends what waits. Returns the time at which it must be called again.</summary>
    public long Tick(long now)
    {
        lock (_gate)
        {
            bool waiting = _absolute || _dx != 0 || _dy != 0 || _padsChanged != 0;
            if (waiting && now - _lastSent >= Gap) { Flush(now); waiting = _dx != 0 || _dy != 0; }
            if (_repeat < Repeats.Length && now >= _repeatFrom + Repeats[_repeat])
            {
                _repeat++;
                Flush(now);
            }
            if (_settle < Settles.Length && now >= _settleFrom + Settles[_settle])
            {
                _absolute |= _settlePointer;
                _padsChanged |= _settlePads;
                if (++_settle == Settles.Length) { _settlePointer = false; _settlePads = 0; }
                Flush(now);
            }
            long next = waiting ? _lastSent + Gap : long.MaxValue;
            if (_settle < Settles.Length) next = Math.Min(next, _settleFrom + Settles[_settle]);
            return _repeat < Repeats.Length ? Math.Min(next, _repeatFrom + Repeats[_repeat]) : next;
        }
    }

    void Flush(long now) => Flush(now, default);

    void Flush(long now, in InputEvent fresh)
    {
        int at = Datagram.Header;
        var d = _datagram.AsSpan();
        // Oldest first, so that the host sees the ids in order.
        for (uint n = Math.Min(_nextId, History); n > 0; n--) at += _history[(_nextId - n) % History].Write(d[at..]);
        if (_absolute)
        {
            at += new InputEvent { Kind = InputKind.PointerAbsolute, A = _x, B = _y }.Write(d[at..]);
            _absolute = false;
        }
        if (_dx != 0 || _dy != 0)
        {
            int dx = (int)Math.Clamp(_dx, short.MinValue, short.MaxValue), dy = (int)Math.Clamp(_dy, short.MinValue, short.MaxValue);
            at += new InputEvent { Kind = InputKind.PointerRelative, A = dx, B = dy }.Write(d[at..]);
            _dx -= dx; _dy -= dy;
        }
        for (int p = 0; _padsChanged != 0 && p < 4; p++)
            if ((_padsChanged >> p & 1) != 0) at += new InputEvent { Kind = InputKind.Gamepad, A = p, Pad = _pads[p] }.Write(d[at..]);
        _padsChanged = 0;
        // After the motion that came before it.
        if (fresh.Kind != 0)
        {
            at += fresh.Write(d[at..]);
            _history[_nextId++ % History] = fresh;
        }
        at += Datagram.Tag;
        // Closing the media disposes the sealer on another thread; a late input call is simply too late.
        try { sealer.Seal(d[..at]); } catch (ObjectDisposedException) { return; }
        send(_datagram, at);
        _lastSent = now;
    }
}

/// <summary>Host side: applies every discrete event once and in order, and the newest of the continuous ones.</summary>
sealed class InputReceiver(Action<InputEvent> apply)
{
    static readonly long MaxGap = Clock.FromMs(20);
    readonly SortedDictionary<uint, InputEvent> _early = new();
    bool _started;
    uint _next, _pointerSeq;
    readonly uint[] _padSeq = new uint[4];
    bool _pointerSeen;
    int _padSeen;
    long _gapSince;

    /// <summary>A new controlling viewer starts its own numbering of discrete events and of the continuous streams.</summary>
    public void Reset()
    {
        _early.Clear();
        _started = false;
        _next = 0;
        _pointerSeq = 0;
        _padSeq[0] = _padSeq[1] = _padSeq[2] = _padSeq[3] = 0;
        _pointerSeen = false;
        _padSeen = 0;
        _gapSince = 0;
    }

    /// <summary>Returns the time at which Tick is needed, long.MaxValue when nothing waits.</summary>
    public long Process(ReadOnlySpan<byte> payload, uint seq, long now)
    {
        while (InputEvent.TryRead(ref payload, out var e))
        {
            if (!e.Discrete)
            {
                if (e.Kind == InputKind.PointerAbsolute)
                {
                    if (_pointerSeen && seq < _pointerSeq) continue;
                    _pointerSeen = true;
                    _pointerSeq = seq;
                }
                else if (e.Kind == InputKind.Gamepad)
                {
                    if ((_padSeen >> e.A & 1) != 0 && seq < _padSeq[e.A]) continue;
                    _padSeen |= 1 << e.A;
                    _padSeq[e.A] = seq;
                }
                apply(e);
                continue;
            }
            if (!_started) { _started = true; _next = e.Id; }
            int ahead = (int)(e.Id - _next);
            if (ahead < 0) continue;
            if (ahead > 0)
            {
                if (_early.Count == 0) _gapSince = now;
                if (_early.Count < 1024) _early[e.Id] = e;
                continue;
            }
            _next++;
            apply(e);
            Drain(now);
        }
        return Tick(now);
    }

    public long Tick(long now)
    {
        while (_early.Count > 0 && now - _gapSince >= MaxGap)
        {
            foreach (var id in _early.Keys) { _next = id; break; }
            Drain(now);
        }
        return _early.Count > 0 ? _gapSince + MaxGap : long.MaxValue;
    }

    void Drain(long now)
    {
        bool moved = false;
        while (_early.Remove(_next, out var e)) { _next++; moved = true; apply(e); }
        if (moved) _gapSince = now;
    }
}
