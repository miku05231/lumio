using System.Buffers;

namespace Lumio.Core;

/// <summary>One frame as finished datagrams. Lives until nobody can ask for a retransmission any more.</summary>
sealed class SentFrame
{
    public byte[] Buffer = [];
    public int SlotSize;                 // bytes of each datagram, all equal within a frame
    public VideoLayout Layout;
    public int FecPercent;
    public uint Index;
    public bool Key;
    public long CaptureTicks, QueuedTicks, SentTicks;
    public int Slots;
    /// <summary>Number of slots handed to the socket so far. Slots are sent in order.</summary>
    public int Sent;
    public byte[] Repeats = [];
    int _refs;

    public int FirstSlot(int block)
    {
        int slot = 0;
        for (int b = 0; b < block; b++) slot += Layout.DataShards(b) + Layout.ParityShards(b, FecPercent);
        return slot;
    }

    public Span<byte> Slot(int i) => Buffer.AsSpan(i * SlotSize, SlotSize);

    public void Prepare(ReadOnlySpan<byte> data, int maxShard, int fecPercent)
    {
        int shard = VideoLayout.ChooseShardSize(data.Length, maxShard);
        Layout = new VideoLayout(data.Length, shard);
        FecPercent = fecPercent;
        SlotSize = Datagram.Overhead + VideoHeader.Size + shard;
        Slots = FirstSlot(Layout.Blocks);
        Buffer = ArrayPool<byte>.Shared.Rent(Slots * SlotSize);
        if (Repeats.Length < Slots) Repeats = new byte[Math.Max(Slots, 256)];
        else Array.Clear(Repeats);
        Sent = 0;
        _refs = 1;

        int slot = 0, at = 0;
        for (int b = 0; b < Layout.Blocks; b++)
        {
            int k = Layout.DataShards(b);
            for (int s = 0; s < k; s++, slot++)
            {
                var target = Slot(slot).Slice(Datagram.Header + VideoHeader.Size, shard);
                int n = Math.Min(shard, data.Length - at);
                data.Slice(at, n).CopyTo(target);
                target[n..].Clear();
                at += n;
            }
            slot += Layout.ParityShards(b, fecPercent);
        }
    }

    public bool TryHold()
    {
        int r = Volatile.Read(ref _refs);
        while (r > 0)
        {
            int seen = Interlocked.CompareExchange(ref _refs, r + 1, r);
            if (seen == r) return true;
            r = seen;
        }
        return false;
    }

    /// <summary>True when this was the last user; the buffer has gone back to the pool.</summary>
    public bool Release()
    {
        if (Interlocked.Decrement(ref _refs) != 0) return false;
        ArrayPool<byte>.Shared.Return(Buffer);
        Buffer = [];
        return true;
    }
}

/// <summary>
/// Turns encoded frames into protected, evenly paced datagrams on its own thread, and answers requests for lost ones.
/// </summary>
sealed class VideoSender : IDisposable
{
    const int MaxQueue = 6;
    static readonly long KeepTicks = Clock.FromMs(250);
    static readonly long MaxQueueTicks = Clock.FromMs(150);

    readonly MediaSocket _socket;
    readonly DatagramSealer _sealer, _probeSealer;
    readonly ILog _log;
    readonly LogThrottle _faults;
    readonly int _maxShard;
    readonly PreciseWaiter _waiter = new();
    readonly Thread _thread;
    readonly object _gate = new();
    readonly Queue<SentFrame> _queue = new();
    readonly Queue<SentFrame> _kept = new();
    readonly Stack<SentFrame> _free = new();
    volatile bool _stop;
    int _disposed;
    bool _needKey = true;
    uint _nextIndex, _sentEnd;
    long _lastAsk;
    int _fecPercent = 10;
    long _frameTicks = Clock.Frequency / 60;
    long _bitrate = 10_000_000;

    /// <summary>The queue was emptied, or frames were dropped before the viewer was known: ask the encoder for a key frame.</summary>
    public event Action? KeyFrameNeeded;

    public long FramesSent, FramesDropped, DatagramsRepeated;
    long _lastKeyTicks;
    uint _lastKeyIndex;
    bool _keySent;
    long _skippedAtOverflow;

    public VideoSender(MediaSocket socket, MediaKeys keys, int maxDatagram, ILog log, ThreadPriority priority = ThreadPriority.Highest)
    {
        _socket = socket;
        _log = log;
        _faults = new LogThrottle(log, "video");
        _sealer = new DatagramSealer(keys, MediaType.Video, MediaDir.HostToViewer);
        _probeSealer = new DatagramSealer(keys, MediaType.Probe, MediaDir.HostToViewer);
        _maxShard = maxDatagram - Datagram.Overhead - VideoHeader.Size;
        _thread = new Thread(Run) { IsBackground = true, Priority = priority, Name = "Lumio video send" };
        _thread.Start();
    }

    /// <summary>
    /// Takes the overflow notice if it is new. A viewer that fell behind is told so by its own sender only;
    /// <paramref name="seen"/> remembers the last number of skipped frames that was reported.
    /// </summary>
    public bool FreshOverflow(ref long seen)
    {
        lock (_gate)
        {
            if (!Overflowed) return false;
            Overflowed = false;
            if (_skippedAtOverflow == seen) return false;
            seen = _skippedAtOverflow;
            return true;
        }
    }

    public int FecPercent { get => Volatile.Read(ref _fecPercent); set => Volatile.Write(ref _fecPercent, Math.Clamp(value, 5, 40)); }
    public void SetRate(int fps, int kbps)
    {
        Volatile.Write(ref _frameTicks, Clock.Frequency / Math.Clamp(fps, 1, 1000));
        Volatile.Write(ref _bitrate, Math.Max(kbps, 500) * 1000L);
    }

    /// <summary>Set when the queue had to be emptied; the reader clears it.</summary>
    public volatile bool Overflowed;

    /// <summary>Index that the next frame from the encoder will get.</summary>
    public uint NextIndex { get { lock (_gate) return _nextIndex; } }

    public int QueueLength { get { lock (_gate) return _queue.Count; } }

    /// <summary>Index and send time of the newest key frame, or false when none was sent yet.</summary>
    public bool TryGetLastKey(out uint index, out long ticks)
    {
        lock (_gate) { index = _lastKeyIndex; ticks = _lastKeyTicks; return _keySent; }
    }

    /// <summary>Called on the thread of the encoder; copies the data and returns at once.</summary>
    public void Enqueue(in EncodedVideo video)
    {
        if (_stop || video.Data.IsEmpty) return;
        long now = Clock.Now;
        bool ask = false;
        lock (_gate)
        {
            // The source may hand over one last frame while it is being disposed; never strand it in the queue.
            if (_stop) return;
            if (!_socket.HasPeer) { _needKey = true; return; }
            if (_queue.Count >= MaxQueue || _queue.TryPeek(out var oldest) && now - oldest.QueuedTicks > MaxQueueTicks)
            {
                // The network cannot keep up. Old pictures are worthless; start again with a key frame.
                FramesDropped += _queue.Count;
                _nextIndex = _queue.Peek().Index; // never sent, so the viewer must not see a gap
                Overflowed = true;
                while (_queue.TryDequeue(out var f)) Recycle(f);
                _needKey = ask = true;
            }
            if (video.Data.Length > VideoLayout.MaxFrame(_maxShard))
            {
                _faults.Warn($"frame of {video.Data.Length} bytes is too large, dropped");
                _needKey = ask = true;
            }
            else if (_needKey && !video.KeyFrame)
            {
                FramesDropped++;
                ask |= now - _lastAsk > Clock.FromMs(200);
            }
            else
            {
                _needKey = ask = false;
                var frame = _free.Count > 0 ? _free.Pop() : new SentFrame();
                frame.Prepare(video.Data, _maxShard, Volatile.Read(ref _fecPercent));
                frame.Index = _nextIndex++;
                frame.Key = video.KeyFrame;
                frame.CaptureTicks = video.CaptureTicks;
                frame.QueuedTicks = now;
                _queue.Enqueue(frame);
            }
            if (Overflowed) _skippedAtOverflow = FramesDropped;
        }
        if (ask) _lastAsk = now;
        if (ask) KeyFrameNeeded?.Invoke();
        else _waiter.Set();
    }

    void Recycle(SentFrame f)
    {
        if (f.Release() && _free.Count < 32) _free.Push(f);
    }

    void Run()
    {
        // After the last frame a few probes tell the viewer that nothing newer exists, so it can miss a lost tail.
        Span<int> probeMs = [15, 60, 250];
        int probes = probeMs.Length;
        long lastSent = 0;
        try
        {
            while (!_stop)
            {
                SentFrame? frame;
                lock (_gate) _queue.TryDequeue(out frame);
                if (frame != null)
                {
                    SendFrame(frame);
                    Keep(frame);
                    lastSent = Clock.Now;
                    probes = 0;
                    continue;
                }
                long until = probes < probeMs.Length ? lastSent + Clock.FromMs(probeMs[probes]) : long.MaxValue;
                if (_waiter.Wait(until) || _stop) continue;
                if (probes < probeMs.Length && Clock.Now >= until)
                {
                    probes++;
                    SendProbe();
                }
            }
        }
        catch (Exception e)
        {
            if (!_stop) { _log.Error("video", "send thread failed", e); Failed?.Invoke(e); }
        }
    }

    public event Action<Exception>? Failed;

    void SendProbe()
    {
        Span<byte> d = stackalloc byte[Datagram.Overhead + 4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(d[Datagram.Header..], _sentEnd);
        _probeSealer.Seal(d);
        _socket.Send(d);
    }

    void SendFrame(SentFrame f)
    {
        long start = Clock.Now;
        var header = new VideoHeader
        {
            FrameIndex = f.Index,
            FrameSize = (uint)f.Layout.FrameSize,
            CaptureUs = (uint)Clock.ToUs(f.CaptureTicks),
            EncodeUs10 = (ushort)Math.Clamp(Clock.ToMs(start - f.CaptureTicks) * 100, 0, ushort.MaxValue),
            Key = f.Key,
            BlockCount = (byte)f.Layout.Blocks,
            ShardSize = (ushort)f.Layout.ShardSize,
        };
        lock (_gate)
        {
            // Visible to NACK handling from now on; Sent limits what may be repeated.
            f.SentTicks = start;
            _kept.Enqueue(f);
            _sentEnd = f.Index + 1;
            if (f.Key) { _keySent = true; _lastKeyIndex = f.Index; _lastKeyTicks = start; }
        }

        // At most 60 percent of the frame time, but not slower than four times the stream or 150 Mbps:
        // small frames gain nothing from being spread.
        long wire = (long)f.Slots * f.SlotSize;
        double rate = Math.Max(150e6, 4.0 * Volatile.Read(ref _bitrate));
        double ticksPerSlot = Math.Min(wire * 8 / rate * Clock.Frequency, 0.6 * Volatile.Read(ref _frameTicks)) / f.Slots;
        const int burst = 8;
        long slack = Clock.FromMs(0.3);

        int slot = 0;
        for (int b = 0; b < f.Layout.Blocks; b++)
        {
            int k = f.Layout.DataShards(b), m = f.Layout.ParityShards(b, f.FecPercent);
            const int shardAt = Datagram.Header + VideoHeader.Size;
            var data = f.Buffer.AsSpan(slot * f.SlotSize + shardAt);
            for (int r = 0; r < m; r++)
                ReedSolomon.EncodeRow(data, f.SlotSize, k, f.Layout.ShardSize, r, f.Slot(slot + k + r)[shardAt..]);
            header.Block = (byte)b;
            header.DataShards = (byte)k;
            header.ParityShards = (byte)m;
            for (int s = 0; s < k + m; s++)
            {
                var d = f.Slot(slot + s);
                header.Shard = (byte)s;
                header.Write(d[Datagram.Header..]);
                _sealer.Seal(d);
            }
            for (int s = 0; s < k + m; s++, slot++)
            {
                long due = start + (long)((slot - burst) * ticksPerSlot);
                while (due - Clock.Now > slack && !_stop) _waiter.Wait(due);
                if (_stop) return;
                _socket.Send(f.Slot(slot));
                Volatile.Write(ref f.Sent, slot + 1);
            }
        }
        Interlocked.Increment(ref FramesSent);
    }

    void Keep(SentFrame newest)
    {
        lock (_gate)
            while (_kept.TryPeek(out var f) && f != newest && newest.SentTicks - f.SentTicks > KeepTicks) Recycle(_kept.Dequeue());
        // A frame that arrived while this one was being paced has already used up the signal.
        _waiter.Set();
    }

    /// <summary>Repeats lost datagrams bit for bit. Unknown or expired ones are ignored. Runs on the receive thread.</summary>
    public void Repeat(uint frameIndex, int block, ReadOnlySpan<byte> shards)
    {
        SentFrame? frame = null;
        lock (_gate)
            foreach (var f in _kept)
                if (f.Index == frameIndex) { if (f.TryHold()) frame = f; break; }
        if (frame == null) return;
        try
        {
            if (Clock.Now - frame.SentTicks > KeepTicks || block >= frame.Layout.Blocks) return;
            int first = frame.FirstSlot(block);
            int count = frame.Layout.DataShards(block) + frame.Layout.ParityShards(block, frame.FecPercent);
            foreach (byte s in shards)
            {
                if (s >= count) continue;
                int slot = first + s;
                // Not sent yet: it is still coming. More than three repeats would only feed a congested network.
                if (slot >= Volatile.Read(ref frame.Sent) || frame.Repeats[slot] >= 3) continue;
                frame.Repeats[slot]++;
                _socket.Send(frame.Slot(slot));
                Interlocked.Increment(ref DatagramsRepeated);
            }
        }
        finally { lock (_gate) Recycle(frame); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop = true;
        _waiter.Set();
        if (Thread.CurrentThread != _thread) _thread.Join();
        lock (_gate)
        {
            while (_queue.TryDequeue(out var f)) f.Release();
            while (_kept.TryDequeue(out var f)) f.Release();
        }
        _sealer.Dispose();
        _probeSealer.Dispose();
        _waiter.Dispose();
    }
}
