using System.Buffers.Binary;
using Lumio.Core;

namespace Lumio.Tests;

/// <summary>Deterministic in-memory host + network + viewer for packet loss and reassembly tests.</summary>
sealed class FecSim : IReassemblySink
{
    public sealed class WireFrame
    {
        public byte[] Data = [];
        public bool Key;
        public byte[][] Slots = [];
        public byte[] Repeats = [];
        public VideoLayout Layout;
        public int Fec;
        public long SentTicks;
    }

    const int MaxDatagram = 1400;
    const int MaxShard = MaxDatagram - Datagram.Overhead - VideoHeader.Size;
    static readonly long KeepTicks = Clock.FromMs(250);
    static readonly long FrameTicks = Clock.FromMs(1000.0 / 60);

    readonly Rng _rng;
    readonly double _loss, _dup;
    readonly int _maxDelayMs, _frames, _keyEvery, _fec;
    readonly HashSet<int> _dropWhole, _forced = [];
    readonly WireFrame[] _wire;
    readonly PriorityQueue<Action, (long At, long Serial)> _q = new();
    readonly MediaKeys _keys;
    readonly DatagramSealer _sealer, _probeSealer;
    readonly DatagramOpener _opener;
    readonly VideoReassembler _reassembler;
    readonly long _t0 = Clock.Frequency; // virtual clocks never start at zero
    long _now, _serial, _tickDue = long.MaxValue;
    int _nextToEncode;

    public readonly List<int> Delivered = [];
    public readonly List<(long At, long LastGood)> KeyRequests = [];
    public readonly List<(long At, uint Frame, int Block, byte[] Shards)> Nacks = [];
    public int RefusedPackets, LostPackets, DuplicatePackets, ProbesSent;
    public long DeliveredBytes;
    readonly bool _verbose;

    public FecSim(int seed, double loss, int maxDelayMs = 0, double duplicate = 0, int frames = 120, int keyEvery = 20, int fec = 10, int[]? dropWhole = null, bool verbose = false)
    {
        _rng = new Rng((ulong)seed);
        _loss = loss; _maxDelayMs = maxDelayMs; _dup = duplicate; _frames = frames; _keyEvery = keyEvery; _fec = fec;
        _dropWhole = dropWhole?.ToHashSet() ?? [];
        _verbose = verbose;
        _wire = new WireFrame[frames];
        _keys = new MediaKeys(RandomNumberGeneratorBytes(16), RandomNumberGeneratorBytes(4), 0x1234);
        _sealer = new DatagramSealer(_keys, MediaType.Video, MediaDir.HostToViewer);
        _probeSealer = new DatagramSealer(_keys, MediaType.Probe, MediaDir.HostToViewer);
        _opener = new DatagramOpener(_keys, MediaDir.HostToViewer);
        _reassembler = new VideoReassembler(this);
        _reassembler.SetTiming(4, 60);
        _now = _t0;
    }

    static byte[] RandomNumberGeneratorBytes(int n)
    {
        var b = new byte[n];
        System.Security.Cryptography.RandomNumberGenerator.Fill(b);
        return b;
    }

    public void Run()
    {
        for (int i = 0; i < _frames; i++)
        {
            int index = i;
            At(_t0 + (long)(i * FrameTicks), () => Encode(index));
        }
        long lastFrameTime = _t0 + (long)((_frames - 1) * FrameTicks);
        // The host sends probes 15, 60 and 250 ms after its last frame (PROTOCOL.md: tell the viewer where the stream ends).
        foreach (int probeMs in new[] { 15, 60, 250 })
        {
            long when = lastFrameTime + Clock.FromMs(probeMs);
            At(when, () => SendProbe());
        }

        long limit = lastFrameTime + Clock.FromMs(2000);
        int guard = 0;
        while (true)
        {
            long nextQ = _q.TryPeek(out _, out var pr) ? pr.At : long.MaxValue;
            long next = Math.Min(nextQ, _tickDue);
            if (next == long.MaxValue) break;
            _now = next;
            if (_now > limit) break;
            if (++guard > 5_000_000) throw new Exception("simulation did not settle");
            if (_tickDue <= _now)
            {
                long d = _reassembler.Tick(_now);
                _tickDue = d == long.MaxValue ? long.MaxValue : Math.Max(d, _now + Clock.FromMs(1));
            }
            while (_q.TryPeek(out _, out var pr2) && pr2.At <= _now)
            {
                var action = _q.Dequeue();
                action();
            }
        }
        _sealer.Dispose();
        _probeSealer.Dispose();
        _opener.Dispose();
    }

    void At(long time, Action action) => _q.Enqueue(action, (time, _serial++));

    void OnDeadline(long d)
    {
        if (d == long.MaxValue) return;
        long due = Math.Max(d, _now + Clock.FromMs(1));
        if (due < _tickDue) _tickDue = due;
    }

    void Encode(int index)
    {
        var rng = _rng;
        bool key = index % _keyEvery == 0 || _forced.Remove(index);
        int size = key ? 30000 + _rng.NextInt(25000) : 2500 + _rng.NextInt(7000);
        var data = new byte[size];
        _rng.NextBytes(data);
        var f = new WireFrame { Data = data, Key = key };
        _wire[index] = f;
        _nextToEncode = index + 1;
        if (_dropWhole.Contains(index)) return; // the host sends the frame but the network loses every datagram
        BuildSlots(f, index);
        f.SentTicks = _now;
        long gap = Clock.FromMs(0.4 * 1000.0 / 60 / Math.Max(1, f.Slots.Length));
        for (int j = 0; j < f.Slots.Length; j++) ScheduleOnNetwork(f.Slots[j], _now + j * gap);
    }

    void BuildSlots(WireFrame f, int index)
    {
        var data = f.Data;
        int shardSize = VideoLayout.ChooseShardSize(data.Length, MaxShard);
        var layout = new VideoLayout(data.Length, shardSize);
        f.Layout = layout;
        f.Fec = _fec;
        var slots = new List<byte[]>();
        for (int b = 0; b < layout.Blocks; b++)
        {
            int k = layout.DataShards(b), m = layout.ParityShards(b, _fec);
            int first = layout.FirstShard(b);
            var blockData = new byte[k * shardSize];
            for (int c = 0; c < k; c++)
            {
                int from = (first + c) * shardSize;
                int n = Math.Clamp(data.Length - from, 0, shardSize);
                if (n > 0) data.AsSpan(from, n).CopyTo(blockData.AsSpan(c * shardSize));
            }
            var parity = new byte[m * shardSize];
            for (int r = 0; r < m; r++)
                ReedSolomon.EncodeRow(blockData, shardSize, k, shardSize, r, parity.AsSpan(r * shardSize, shardSize));
            for (int s = 0; s < k + m; s++)
            {
                var d = new byte[Datagram.Overhead + VideoHeader.Size + shardSize];
                var header = new VideoHeader
                {
                    FrameIndex = (uint)index, FrameSize = (uint)data.Length, CaptureUs = (uint)Clock.ToUs(_now),
                    EncodeUs10 = 150, Key = f.Key, Block = (byte)b, BlockCount = (byte)layout.Blocks, Shard = (byte)s,
                    DataShards = (byte)k, ParityShards = (byte)m, ShardSize = (ushort)shardSize,
                };
                header.Write(d.AsSpan(Datagram.Header));
                var src = s < k ? blockData.AsSpan(s * shardSize, shardSize) : parity.AsSpan((s - k) * shardSize, shardSize);
                src.CopyTo(d.AsSpan(Datagram.Header + VideoHeader.Size));
                _sealer.Seal(d);
                slots.Add(d);
            }
        }
        f.Slots = [.. slots];
        f.Repeats = new byte[f.Slots.Length];
    }

    void ScheduleOnNetwork(byte[] datagram, long at)
    {
        if (_rng.NextDouble() < _loss) { LostPackets++; return; }
        int delayMs = _maxDelayMs > 0 ? _rng.NextInt(_maxDelayMs + 1) : 0;
        long arrival = at + Clock.FromMs(delayMs);
        At(arrival, () => Deliver(datagram));
        if (_dup > 0 && _rng.NextDouble() < _dup)
        {
            long late = arrival + Clock.FromMs(1 + _rng.NextInt(8));
            At(late, () => Deliver(datagram));
            DuplicatePackets++;
        }
    }

    void Deliver(byte[] datagram)
    {
        var copy = (byte[])datagram.Clone();
        if (!_opener.TryOpen(copy, out var type, out uint seq, out var payload, out _)) { RefusedPackets++; return; }
        if (type == MediaType.Video)
        {
            OnDeadline(_reassembler.Add(payload, seq, _now));
        }
        else if (type == MediaType.Probe && payload.Length >= 4)
        {
            OnDeadline(_reassembler.Probe(BinaryPrimitives.ReadUInt32BigEndian(payload), _now));
        }
    }

    void SendProbe()
    {
        Span<byte> d = stackalloc byte[Datagram.Overhead + 4];
        BinaryPrimitives.WriteUInt32BigEndian(d[Datagram.Header..], (uint)_frames);
        _probeSealer.Seal(d);
        var bytes = d.ToArray();
        ProbesSent++;
        At(_now + Clock.FromMs(1), () => Deliver(bytes));
    }

    public void FrameReady(FrameAssembly frame)
    {
        int idx = (int)frame.Index;
        var data = frame.Data.ToArray();
        if (idx < 0 || idx >= _frames) throw new Exception($"delivered frame index {idx} out of range");
        var expected = _wire[idx];
        if (!data.AsSpan().SequenceEqual(expected.Data)) throw new Exception($"delivered frame {idx}: content differs from what the host encoded");
        if (frame.Key != expected.Key) throw new Exception($"delivered frame {idx}: key flag differs");
        if (Delivered.Count == 0)
        {
            if (!frame.Key) throw new Exception($"first delivered frame {idx} is not a key frame");
        }
        else
        {
            int prev = Delivered[^1];
            if (idx <= prev) throw new Exception($"frame {idx} delivered after frame {prev}: not in order");
            if (idx != prev + 1 && !frame.Key) throw new Exception($"frame {idx} delivered after frame {prev} without a key frame in between: its reference is missing");
        }
        Delivered.Add(idx);
        DeliveredBytes += data.Length;
        if (_verbose) Console.WriteLine($"      [{DateTime.Now:HH:mm:ss.fff}] deliver {idx} key={frame.Key} len={data.Length}");
        _reassembler.Recycle(frame);
    }

    public void SendNack(uint frameIndex, int block, ReadOnlySpan<byte> shards)
    {
        Nacks.Add((_now, frameIndex, block, shards.ToArray()));
        if (frameIndex >= _wire.Length) return;
        var f = _wire[frameIndex];
        if (f.Slots.Length == 0) return;
        if (_now - f.SentTicks > KeepTicks) return;
        var layout = f.Layout;
        if (block < 0 || block >= layout.Blocks) return;
        int first = 0;
        for (int b = 0; b < block; b++) first += layout.DataShards(b) + layout.ParityShards(b, f.Fec);
        int count = layout.DataShards(block) + layout.ParityShards(block, f.Fec);
        foreach (byte s in shards)
        {
            if (s >= count) continue;
            int slot = first + s;
            if (f.Repeats[slot] >= 3) continue;
            f.Repeats[slot]++;
            // The host repeats the very same sealed datagram; the network may lose or delay it again.
            ScheduleOnNetwork(f.Slots[slot], _now + Clock.FromMs(1 + _rng.NextInt(3)));
        }
    }

    public void RequestKeyFrame(long lastGood)
    {
        KeyRequests.Add((_now, lastGood));
        if (_nextToEncode < _frames) _forced.Add(_nextToEncode);
    }

    public void CheckRequestsMerged()
    {
        for (int i = 1; i < KeyRequests.Count; i++)
        {
            double gap = Clock.ToMs(KeyRequests[i].At - KeyRequests[i - 1].At);
            if (gap < 99.9) throw new Exception($"key frame requested again after only {gap:F1} ms (request {i}): requests are not merged");
        }
        foreach (var (at, lastGood) in KeyRequests)
        {
            Check.True(lastGood >= -1 && lastGood < _frames, "request lastGood is plausible");
        }
    }

    public VideoReassembler.Totals Stats() => _reassembler.Snapshot();
}

public static class FecTests
{
    public static readonly List<TestCase> Cases =
    [
        new("fec", "packetise/reassemble at 0% loss in order: every frame arrives", _ => ZeroLoss(), 15000),
        new("fec", "packetise/reassemble at 1% loss with reordering", _ => Loss(1, 3, 201), 20000),
        new("fec", "packetise/reassemble at 5% loss with reordering and duplicates", _ => Loss(5, 12, 501), 30000),
        new("fec", "packetise/reassemble at 15% loss with reordering and duplicates", _ => Loss(15, 25, 1501), 40000),
        new("fec", "reassembly: lost reference blocks later frames until a key frame", _ => MissingReference(), 20000),
        new("fec", "reassembly: key frame requests are merged while waiting", _ => MergedRequests(), 15000),
    ];

    static Task ZeroLoss()
    {
        var sim = new FecSim(1, 0, frames: 120);
        sim.Run();
        Check.Equal(120, sim.Delivered.Count, "every frame delivered at zero loss");
        for (int i = 0; i < 120; i++) if (sim.Delivered[i] != i) throw new Exception($"delivered order mismatch at position {i}: {sim.Delivered[i]}");
        Check.Equal(0, sim.KeyRequests.Count, "no key frame needed without loss");
        Check.Equal(0, sim.Nacks.Count, "no nack without loss");
        Check.Equal(0, sim.RefusedPackets, "no datagram refused");
        var t = sim.Stats();
        Check.Equal(120L, t.FramesOk, "frames ok");
        Check.Equal(0L, t.FramesLost, "frames lost");
        Check.Equal(0L, t.Recovered, "nothing reconstructed");
        Check.True(sim.LostPackets == 0, "zero datagrams dropped");
        Console.WriteLine($"      delivered {sim.Delivered.Count} frames, {sim.DeliveredBytes} bytes");
        return Task.CompletedTask;
    }

    static Task Loss(double percent, int maxDelayMs, int seed)
    {
        var sim = new FecSim(seed, percent / 100.0, maxDelayMs, duplicate: 0.04, frames: 150, keyEvery: 20);
        sim.Run();
        sim.CheckRequestsMerged();
        var t = sim.Stats();
        if (sim.Delivered.Count == 0) throw new Exception("no frame delivered at all");
        if (sim.Delivered.Count < (percent <= 5 ? 150 * 0.6 : 150 * 0.3))
            throw new Exception($"only {sim.Delivered.Count} of 150 frames delivered at {percent}% loss");
        if (sim.LostPackets == 0) throw new Exception("the simulated network dropped nothing");
        Console.WriteLine($"      loss {percent}%: delivered {sim.Delivered.Count}/150, framesLost {t.FramesLost}, recoveredShards {t.Recovered}, " +
                          $"datagrams dropped {sim.LostPackets}, duplicated {sim.DuplicatePackets}, nacks {sim.Nacks.Count}, keyRequests {sim.KeyRequests.Count}, bytes {sim.DeliveredBytes}");
        return Task.CompletedTask;
    }

    static Task MissingReference()
    {
        // Frame 3 is lost as a whole. Frames 4..7 arrive complete but non-key, so they must never be shown.
        var sim = new FecSim(77, 0, frames: 24, keyEvery: 8, dropWhole: [3]);
        sim.Run();
        // The host answers the key frame request at once: frame 7, the next one it has not encoded yet, becomes a key frame.
        int[] expected = [0, 1, 2, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23];
        Check.Equal(string.Join(",", expected), string.Join(",", sim.Delivered), "delivered frames after a missing reference");
        Check.True(sim.KeyRequests.Count >= 1, "a key frame was requested after the reference was lost");
        Check.True(sim.KeyRequests.All(r => r.LastGood == 2), $"lastGood reported as 2 (got {string.Join(",", sim.KeyRequests.Select(r => r.LastGood))})");
        sim.CheckRequestsMerged();
        var t = sim.Stats();
        Check.Equal(1L, t.FramesLost, "one frame counted as lost");
        Console.WriteLine($"      delivered [{string.Join(",", sim.Delivered)}], keyRequests {sim.KeyRequests.Count}, nacks {sim.Nacks.Count}");
        return Task.CompletedTask;
    }

    static Task MergedRequests()
    {
        // A viewer that never sees a key frame keeps asking, but never more than once per 100 ms.
        var sink = new MiniSink();
        var frames = new VideoReassembler(sink);
        sink.Frames = frames;
        frames.SetTiming(4, 60);
        long now = Clock.Frequency; // not zero, like every real timestamp
        sink.Now = now;
        int next = 0;
        long tick = long.MaxValue;
        void Apply(long d, long at)
        {
            tick = d == long.MaxValue ? long.MaxValue : Math.Max(d, at + Clock.FromMs(1));
        }
        long Add(bool key)
        {
            var payload = MiniFrame.Build(next, key, 0x5566 + next);
            next++;
            return frames.Add(payload, (uint)(next - 1), now);
        }
        void Tick(long t)
        {
            sink.Now = t;
            Apply(frames.Tick(t), t);
        }
        // Frames 0..39 arrive as fast as they are made, none is a key frame: about 234 ms of waiting.
        for (int i = 0; i < 40; i++)
        {
            sink.Now = now;
            Apply(Add(false), now);
            long until = now + Clock.FromMs(6);
            while (tick <= until) Tick(tick);
            now = until;
        }
        int beforeKey = sink.Requests.Count;
        if (beforeKey < 2) throw new Exception($"expected repeated requests while waiting, got {beforeKey}");
        if (beforeKey > 4) throw new Exception($"too many requests ({beforeKey}) in 234 ms: not merged");
        sink.CheckSpacing(100);
        Console.WriteLine($"      keyRequests {beforeKey} in 234 ms while waiting: at {string.Join(", ", sink.Requests.Select(r => Clock.ToMs(r.At - Clock.Frequency).ToString("F0")))} ms");

        // A key frame arrives and is delivered at once; the frames after it flow normally.
        sink.Now = now;
        Apply(Add(true), now);
        Check.Equal(1, sink.Delivered.Count, "key frame delivered");
        Check.Equal(40u, sink.Delivered[0].Index, "delivered the key frame index");
        for (int i = 0; i < 3; i++)
        {
            now += Clock.FromMs(16);
            sink.Now = now;
            Apply(Add(false), now);
        }
        Check.Equal(4, sink.Delivered.Count, "frames after the key frame delivered");
        for (int i = 1; i < 4; i++) Check.Equal((uint)(40 + i), sink.Delivered[i].Index, "delivered frames after the key frame in order");
        Check.True(sink.Requests.Count == beforeKey, "no further request once the key frame arrived");
        frames.Clear();
        return Task.CompletedTask;
    }
}

/// <summary>Tiny single-shard frames for focused reassembler tests.</summary>
static class MiniFrame
{
    public static byte[] Build(int index, bool key, int seed)
    {
        const int size = 100;
        var payload = new byte[VideoHeader.Size + size];
        var header = new VideoHeader
        {
            FrameIndex = (uint)index, FrameSize = size, CaptureUs = (uint)(Clock.ToUs(Clock.Now) & 0x7fffffff), EncodeUs10 = 80,
            Key = key, Block = 0, BlockCount = 1, Shard = 0, DataShards = 1, ParityShards = 0, ShardSize = size,
        };
        header.Write(payload);
        new Rng((ulong)seed).NextBytes(payload.AsSpan(VideoHeader.Size));
        return payload;
    }
}

sealed class MiniSink : IReassemblySink
{
    public VideoReassembler Frames = null!;
    public long Now;
    public readonly List<(long At, long LastGood)> Requests = [];
    public readonly List<(uint Index, bool Key, byte[] Data)> Delivered = [];
    public int Nacks;

    public void FrameReady(FrameAssembly frame)
    {
        var data = frame.Data.ToArray();
        Delivered.Add((frame.Index, frame.Key, data));
        Frames.Recycle(frame);
    }

    public void SendNack(uint frameIndex, int block, ReadOnlySpan<byte> shards) => Nacks++;

    public void RequestKeyFrame(long lastGood) => Requests.Add((Now, lastGood));

    public void CheckSpacing(double minMs)
    {
        for (int i = 1; i < Requests.Count; i++)
        {
            double gap = Clock.ToMs(Requests[i].At - Requests[i - 1].At);
            if (gap < minMs - 0.05) throw new Exception($"key frame requests only {gap:F1} ms apart: not merged");
        }
    }
}
