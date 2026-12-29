using System.Buffers;

namespace Lumio.Core;

/// <summary>A complete frame on its way to the decoder. Return it with VideoReassembler.Recycle.</summary>
sealed class FrameAssembly
{
    public enum Phase { Unknown, Partial, Complete, Skipped }

    public struct Block
    {
        public int Data, Parity, Received, DataReceived, High, Rounds;
        public long NackAt;
        public bool Done;
        public ShardSet Have, Asked;
        public byte[]? ParityBytes;
    }

    public uint Index;
    public Phase State;
    public bool Key;
    public VideoLayout Layout;
    public ushort EncodeUs10;
    public byte[]? Buffer;
    public Block[] Blocks = new Block[4];
    public int BlocksDone, HighBlock, Rounds;
    public long NackAt, FirstTicks, LastTicks, CompleteTicks, Deadline, HardDeadline;

    public ReadOnlySpan<byte> Data => Buffer.AsSpan(0, Layout.FrameSize);

    public void FreeBuffers()
    {
        if (Buffer != null) ArrayPool<byte>.Shared.Return(Buffer);
        Buffer = null;
        for (int b = 0; b < Blocks.Length; b++)
            if (Blocks[b].ParityBytes is { } p) { ArrayPool<byte>.Shared.Return(p); Blocks[b].ParityBytes = null; }
    }
}

interface IReassemblySink
{
    /// <summary>Takes over a complete frame, in decoding order.</summary>
    void FrameReady(FrameAssembly frame);
    void SendNack(uint frameIndex, int block, ReadOnlySpan<byte> shards);
    /// <param name="lastGood">Newest frame given to the decoder, -1 when there was none.</param>
    void RequestKeyFrame(long lastGood);
}

/// <summary>
/// Rebuilds frames from shards (PROTOCOL.md 4.2, 4.3). Every frame that leaves has all its references:
/// after a frame is given up, nothing is delivered until a key frame is complete. All calls are serialised by a lock.
/// </summary>
sealed class VideoReassembler(IReassemblySink sink)
{
    const int Window = 64;
    static readonly long MinRetry = Clock.FromMs(4);

    readonly object _gate = new();
    readonly FrameAssembly?[] _ring = new FrameAssembly?[Window];
    readonly Stack<FrameAssembly> _free = new();
    readonly ReedSolomon _rs = new();
    readonly byte[] _ask = new byte[ReedSolomon.MaxShards];
    uint _next, _newest, _end;       // next to deliver; highest seen; frames below _end were all sent
    bool _any, _waitKey = true;
    int _completeKeys;
    long _lastRequest;
    uint _highSeq;
    long _lastDelivered = -1;
    bool _anySeq;
    long _rtt = Clock.FromMs(2), _frameTicks = Clock.Frequency / 60;

    // Totals since the start. Read through Snapshot.
    public struct Totals
    {
        public long FramesOk, FramesLost, ShardsTotal, ShardsLost, Recovered, Duplicates, Rejected;
        public long HostUs, AssemblyTicks;
    }
    Totals _totals;
    long _arrivedInTime;

    public Totals Snapshot()
    {
        lock (_gate)
        {
            var t = _totals;
            t.ShardsLost = Math.Max(0, t.ShardsTotal - _arrivedInTime);
            return t;
        }
    }

    public void SetTiming(double rttMs, int fps)
    {
        lock (_gate)
        {
            _rtt = Clock.FromMs(Math.Clamp(rttMs, 0.2, 500));
            _frameTicks = Clock.Frequency / Math.Clamp(fps, 1, 1000);
        }
    }

    ref FrameAssembly? At(uint index) => ref _ring[index % Window];

    /// <summary>One authenticated, not yet seen video datagram. Returns the time of the next needed Tick.</summary>
    public long Add(ReadOnlySpan<byte> payload, uint seq, long now)
    {
        lock (_gate)
        {
            if (!VideoHeader.TryRead(payload, out var h, out var layout)) { _totals.Rejected++; return NextDeadline(); }
            bool newest = !_anySeq || seq > _highSeq;
            if (newest)
            {
                _totals.ShardsTotal += _anySeq ? seq - _highSeq : seq + 1;
                _highSeq = seq;
                _anySeq = true;
            }
            var a = Locate(h.FrameIndex, now);
            if (a == null || a.State is FrameAssembly.Phase.Complete or FrameAssembly.Phase.Skipped)
            {
                // No longer wanted, but it did cross the network. A late one is most likely a repeat.
                if (newest || a != null && !WasAsked(a, h.Block, h.Shard)) _arrivedInTime++;
                _totals.Duplicates++;
                return NextDeadline();
            }
            if (a.State == FrameAssembly.Phase.Unknown)
            {
                bool probed = a.Rounds > 0 && h.Block == 0 && h.Shard < 4;
                Begin(a, h, layout, now);
                if (probed) a.Blocks[0].Asked.Add(h.Shard);
            }
            else if (a.Layout.FrameSize != layout.FrameSize || a.Layout.ShardSize != layout.ShardSize || a.Key != h.Key
                || a.Blocks[h.Block].Parity >= 0 && a.Blocks[h.Block].Parity != h.ParityShards)
            {
                _totals.Rejected++;
                return NextDeadline();
            }

            if (a.Blocks[h.Block].Asked.Has(h.Shard)) _totals.Recovered++; else _arrivedInTime++;
            if (_waitKey && !a.Key) Skip(a);
            else
            {
                Store(a, h, payload[VideoHeader.Size..], now);
                if (a.State == FrameAssembly.Phase.Partial) CheckLoss(a, a.Index < _end, now);
            }
            Deliver(now);
            return NextDeadline();
        }
    }

    static bool WasAsked(FrameAssembly a, int block, int shard) =>
        a.State != FrameAssembly.Phase.Unknown && block < a.Layout.Blocks && a.Blocks[block].Asked.Has(shard);

    /// <summary>The host has sent every frame below this index; what is missing of them is lost, not late.</summary>
    public long Probe(uint endIndex, long now)
    {
        lock (_gate)
        {
            // Only a plausible step may move the window: at most one window ahead.
            if (endIndex != 0 && endIndex - _next <= Window) Locate(endIndex - 1, now);
            if (_any && endIndex == _newest + 1) AllSentBelow(endIndex, now);
            Deliver(now);
            return NextDeadline();
        }
    }

    public long Tick(long now)
    {
        lock (_gate)
        {
            if (_any)
            {
                for (uint i = _next; i != _newest + 1; i++)
                {
                    if (At(i) is not { } a || a.Index != i || a.State > FrameAssembly.Phase.Partial) continue;
                    if (now >= Math.Min(a.Deadline, a.HardDeadline)) GiveUp(a, now);
                    else CheckLoss(a, i < _end || now - a.LastTicks >= QuietTicks, now);
                }
                Deliver(now);
            }
            if (_waitKey && _any) Request(now);
            return NextDeadline();
        }
    }

    /// <summary>The decoder has lost its state: drop everything up to the next key frame.</summary>
    public long Restart(long now)
    {
        lock (_gate) { Lose(now); Deliver(now); return NextDeadline(); }
    }

    public void Recycle(FrameAssembly a)
    {
        a.FreeBuffers();
        lock (_gate) if (_free.Count < Window) _free.Push(a);
    }

    public void Clear()
    {
        lock (_gate)
            foreach (ref var slot in _ring.AsSpan()) { slot?.FreeBuffers(); slot = null; }
    }

    // ------------------------------------------------------------------------------------------------

    long QuietTicks => Math.Max(Clock.FromMs(8), _frameTicks / 2);

    FrameAssembly? Locate(uint index, long now)
    {
        if (!_any)
        {
            // Frame 0 is the first key frame. If it is lost as a whole it can still be asked for.
            _any = true;
            _next = index < 8 ? 0 : index;
            _newest = _next - 1;
        }
        if ((int)(index - _next) < 0) return null;
        if (index - _next >= Window)
        {
            // Too far behind, for example after the network was away for a moment.
            for (uint i = _next; i != _newest + 1; i++)
                if (At(i) is { } old && old.Index == i) Drop(old, old.State is FrameAssembly.Phase.Unknown or FrameAssembly.Phase.Partial);
            _next = index;
            _newest = index - 1;
            Lose(now);
        }
        while ((int)(index - _newest) > 0)
        {
            uint i = ++_newest;
            var a = _free.Count > 0 ? _free.Pop() : new FrameAssembly();
            a.Index = i;
            a.State = FrameAssembly.Phase.Unknown;
            a.Rounds = 0;
            a.NackAt = 0;
            a.FirstTicks = a.LastTicks = now;
            a.Deadline = long.MaxValue;
            a.HardDeadline = now + Math.Max(Math.Max(8 * _frameTicks, 6 * _rtt), Clock.FromMs(200));
            At(i) = a;
            if (i == index) AllSentBelow(i, now);
        }
        return At(index);
    }

    void AllSentBelow(uint end, long now)
    {
        if ((int)(end - _end) <= 0 && _end != 0) return;
        _end = end;
        for (uint i = _next; i != end; i++)
            if (At(i) is { State: FrameAssembly.Phase.Unknown or FrameAssembly.Phase.Partial } a) CheckLoss(a, true, now);
    }

    static void Begin(FrameAssembly a, in VideoHeader h, in VideoLayout layout, long now)
    {
        a.State = FrameAssembly.Phase.Partial;
        a.Key = h.Key;
        a.Layout = layout;
        a.EncodeUs10 = h.EncodeUs10;
        a.BlocksDone = 0;
        a.HighBlock = 0;
        a.FirstTicks = now;
        if (a.Blocks.Length < layout.Blocks) a.Blocks = new FrameAssembly.Block[layout.Blocks];
        for (int b = 0; b < layout.Blocks; b++) a.Blocks[b] = new FrameAssembly.Block { Data = layout.DataShards(b), Parity = -1 };
        a.Buffer = ArrayPool<byte>.Shared.Rent(layout.Total * layout.ShardSize);
    }

    void Store(FrameAssembly a, in VideoHeader h, ReadOnlySpan<byte> shard, long now)
    {
        a.LastTicks = now;
        ref var b = ref a.Blocks[h.Block];
        b.Parity = h.ParityShards;
        b.High = Math.Max(b.High, h.Shard + 1);
        a.HighBlock = Math.Max(a.HighBlock, h.Block);
        if (b.Done || b.Have.Has(h.Shard)) return;
        int size = a.Layout.ShardSize;
        if (h.Shard < b.Data)
        {
            shard.CopyTo(a.Buffer.AsSpan((a.Layout.FirstShard(h.Block) + h.Shard) * size, size));
            b.DataReceived++;
        }
        else
        {
            b.ParityBytes ??= ArrayPool<byte>.Shared.Rent(b.Parity * size);
            shard.CopyTo(b.ParityBytes.AsSpan((h.Shard - b.Data) * size, size));
        }
        b.Have.Add(h.Shard);
        b.Received++;
        if (b.Received < b.Data) return;
        if (b.DataReceived < b.Data)
        {
            int restored = _rs.Reconstruct(a.Buffer.AsSpan(a.Layout.FirstShard(h.Block) * size, b.Data * size),
                b.ParityBytes, size, b.Data, b.Parity, b.Have);
            if (restored < 0) return;
            _totals.Recovered += restored;
        }
        b.Done = true;
        if (++a.BlocksDone < a.Layout.Blocks) return;

        a.State = FrameAssembly.Phase.Complete;
        a.CompleteTicks = now;
        if (a.Key) _completeKeys++;
        long deadline = now + Math.Max(2 * _frameTicks, 3 * _rtt);
        for (uint i = _next; i != a.Index; i++)
            if (At(i) is { State: FrameAssembly.Phase.Unknown or FrameAssembly.Phase.Partial } older)
                older.Deadline = Math.Min(older.Deadline, deadline);
    }

    /// <summary>Asks for shards when what is still on the way cannot complete a block.</summary>
    void CheckLoss(FrameAssembly a, bool allSent, long now)
    {
        if (_waitKey && a is { State: FrameAssembly.Phase.Partial, Key: false }) return;
        long retry = now + Math.Max(MinRetry, _rtt * 3 / 2);
        if (a.State == FrameAssembly.Phase.Unknown)
        {
            // Nothing of it arrived, so its layout is unknown. The first shards tell it, and are all of a small frame.
            if (!allSent || a.Rounds >= 2 || a.Rounds == 1 && now < a.NackAt) return;
            a.Rounds++;
            a.NackAt = retry;
            sink.SendNack(a.Index, 0, [0, 1, 2, 3]);
            return;
        }
        for (int i = 0; i < a.Layout.Blocks; i++)
        {
            ref var b = ref a.Blocks[i];
            if (b.Done || b.Rounds >= 2 || b.Rounds == 1 && now < b.NackAt) continue;
            bool passed = allSent || i < a.HighBlock;
            if (!passed && b.Parity < 0) continue;
            int total = b.Data + Math.Max(b.Parity, 0);
            int high = passed ? total : b.High;
            int need = b.Data - b.Received - (total - high);
            if (need <= 0) continue;
            // One spare in the first round, two in the second: a repeat can get lost as well.
            int want = need + 1 + b.Rounds, count = 0;
            for (int s = 0; s < high && count < want; s++)
                if (!b.Have.Has(s)) { _ask[count++] = (byte)s; b.Asked.Add(s); }
            b.Rounds++;
            b.NackAt = retry;
            sink.SendNack(a.Index, i, _ask.AsSpan(0, count));
        }
    }

    void GiveUp(FrameAssembly a, long now)
    {
        _totals.FramesLost++;
        Skip(a);
        Lose(now);
    }

    /// <summary>A reference is gone. Finished and unfinished frames that depend on it are useless.</summary>
    void Lose(long now)
    {
        _waitKey = true;
        if (_any)
            for (uint i = _next; i != _newest + 1; i++)
                if (At(i) is { Key: false, State: FrameAssembly.Phase.Partial or FrameAssembly.Phase.Complete } a) Skip(a);
        Request(now);
    }

    void Skip(FrameAssembly a)
    {
        a.State = FrameAssembly.Phase.Skipped;
        a.FreeBuffers();
    }

    void Drop(FrameAssembly a, bool lost)
    {
        if (lost) _totals.FramesLost++;
        if (a is { Key: true, State: FrameAssembly.Phase.Complete }) _completeKeys--;
        a.FreeBuffers();
        At(a.Index) = null;
        if (_free.Count < Window) _free.Push(a);
    }

    void Request(long now)
    {
        // A key frame that is still arriving is the fastest way out; asking again would only add another one.
        for (uint i = _next; i != _newest + 1; i++)
            if (At(i) is { Key: true, State: FrameAssembly.Phase.Partial or FrameAssembly.Phase.Complete }) return;
        if (_lastRequest != 0 && now - _lastRequest < RequestTicks) return;
        _lastRequest = now;
        sink.RequestKeyFrame(_lastDelivered);
    }

    long RequestTicks => Math.Max(Clock.FromMs(100), 2 * _rtt);

    void Deliver(long now)
    {
        while (_any && _next != _newest + 1)
        {
            var head = At(_next)!;
            if (_completeKeys > 0 && (_waitKey || head.State != FrameAssembly.Phase.Complete))
            {
                // Jump to the newest finished key frame: it needs nothing that came before it.
                uint k = _newest;
                while (At(k) is not { Key: true, State: FrameAssembly.Phase.Complete }) k--;
                while (_next != k)
                {
                    var old = At(_next++)!;
                    Drop(old, !_waitKey && old.State is FrameAssembly.Phase.Unknown or FrameAssembly.Phase.Partial);
                }
                _waitKey = false;
                head = At(k)!;
            }
            if (head.State == FrameAssembly.Phase.Skipped)
            {
                // A frame that was skipped (or skipped because it arrived before a key frame) leaves a hole in
                // the chain: everything after it depends on a reference that was never shown.
                _next++;
                Drop(head, false);
                _waitKey = true;
                continue;
            }
            if (_waitKey || head.State != FrameAssembly.Phase.Complete) break;

            _next++;
            At(head.Index) = null;
            if (head.Key) _completeKeys--;
            _totals.FramesOk++;
            _lastDelivered = head.Index;
            _totals.HostUs += head.EncodeUs10 * 10L;
            _totals.AssemblyTicks += head.CompleteTicks - head.FirstTicks;
            sink.FrameReady(head);
        }
        if (_waitKey && _any) Request(now);
    }

    /// <summary>May lie in the past while something is pending; the caller waits at least a millisecond between ticks.</summary>
    long NextDeadline()
    {
        if (!_any) return long.MaxValue;
        long next = _waitKey ? Math.Max(_lastRequest + RequestTicks, 0) : long.MaxValue;
        for (uint i = _next; i != _newest + 1; i++)
        {
            if (At(i) is not { State: FrameAssembly.Phase.Unknown or FrameAssembly.Phase.Partial } a) continue;
            next = Math.Min(next, Math.Min(a.Deadline, a.HardDeadline));
            if (a.State == FrameAssembly.Phase.Unknown) { if (a.Rounds == 1) next = Math.Min(next, a.NackAt); continue; }
            for (int b = 0; b < a.Layout.Blocks; b++)
            {
                if (a.Blocks[b].Done) continue;
                if (a.Blocks[b].Rounds == 1) next = Math.Min(next, a.Blocks[b].NackAt);
                else if (a.Blocks[b].Rounds == 0 && i >= _end) next = Math.Min(next, a.LastTicks + QuietTicks);
            }
        }
        return next;
    }
}
