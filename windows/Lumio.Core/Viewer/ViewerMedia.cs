using System.Buffers.Binary;
using System.Net;

namespace Lumio.Core;

/// <summary>Media side of one connection of a viewer: sockets, threads, reassembly, input. Dispose stops all threads.</summary>
sealed class ViewerMedia : IReassemblySink, IDisposable
{
    readonly ControlLink _link;
    readonly IVideoPresenter _presenter;
    readonly IAudioSink _audio;
    readonly ILog _log;
    readonly Action _onFirstPicture;
    readonly LogThrottle _faults;
    readonly MediaSocket _socket;
    readonly DatagramOpener _opener;
    readonly DatagramSealer _inputSealer, _nackSealer, _helloSealer;
    readonly VideoReassembler _frames;
    readonly PreciseWaiter _timer = new();
    readonly AutoResetEvent _delivery = new(false);
    readonly Queue<FrameAssembly> _ready = new();
    readonly Queue<(VideoFormat Format, uint? FirstFrame)> _formats = new();
    readonly Thread[] _threads;
    readonly uint _audioBase;
    const int MaxReadyFrames = 24;
    int _restartDecoder;
    volatile bool _stop;
    long _frameDeadline = long.MaxValue, _scheduled;
    VideoFormat _configured;
    int _fps;

    public InputSender Input { get; }
    public long ReceivedBytes;
    public long VideoDatagrams;
    /// <summary>Highest audio number given to the sink; the next connection continues after it.</summary>
    public uint LastAudio { get; private set; }
    public long LastSubmitTicks;
    bool _pictureSeen;
    volatile IMediaRecorder? _recorder;

    public ViewerMedia(ControlLink link, MediaKeys keys, int port, int maxDatagram, VideoFormat format, uint audioBase,
        IVideoPresenter presenter, IAudioSink audio, DatagramTap? tap, ILog log, Action onFirstPicture)
    {
        _link = link;
        _presenter = presenter;
        _audio = audio;
        _log = log;
        _onFirstPicture = onFirstPicture;
        _faults = new LogThrottle(log, "viewer");
        _audioBase = audioBase;
        LastAudio = audioBase;
        _configured = format;
        _fps = format.Fps;
        _frames = new VideoReassembler(this);
        _frames.SetTiming(link.RttMs > 0 ? link.RttMs : 5, format.Fps);
        _socket = MediaSocket.Bind(link.Local.Address, 0, log, tap);
        _socket.SetPeer(new IPEndPoint(link.Remote.Address, port).Serialize());
        _opener = new DatagramOpener(keys, MediaDir.HostToViewer);
        _inputSealer = new DatagramSealer(keys, MediaType.Input, MediaDir.ViewerToHost);
        _nackSealer = new DatagramSealer(keys, MediaType.Nack, MediaDir.ViewerToHost);
        _helloSealer = new DatagramSealer(keys, MediaType.Hello, MediaDir.ViewerToHost);
        Input = new InputSender(_inputSealer, (d, n) => _socket.Send(d.AsSpan(0, n)), _timer.Set);
        _threads =
        [
            new Thread(() => Guard("receive", ReceiveLoop)) { Priority = ThreadPriority.Highest },
            new Thread(() => Guard("deliver", DeliverLoop)) { Priority = ThreadPriority.Highest },
            new Thread(() => Guard("timer", TimerLoop)) { Priority = ThreadPriority.AboveNormal },
        ];
        foreach (var t in _threads) { t.IsBackground = true; t.Name = "Lumio viewer media"; t.Start(); }
        link.RttMeasured += OnRtt;
    }

    /// <summary>Gets a copy of everything from its next key frame on.</summary>
    public IMediaRecorder? Recorder
    {
        get => _recorder;
        set
        {
            _recorder = value;
            // Asked for without starting the reassembly again, so the picture on the screen does not stop.
            if (value != null) _link.Post(new IdrMsg { LastGood = uint.MaxValue });
        }
    }

    /// <summary>For the recorder: the last picture still stands on the other side.</summary>
    public void Alive(long ticks)
    {
        if (_recorder == null) return;
        Keep(r => r.Alive(ticks));
        // A computer sends key frames only when they are asked for. In a file there must be some, or nobody can jump to a place in it.
        if (Clock.ToMs(ticks - Volatile.Read(ref _lastKey)) < KeyEachMs) return;
        Volatile.Write(ref _lastKey, ticks);
        _link.Post(new IdrMsg { LastGood = uint.MaxValue });
    }

    const double KeyEachMs = 4500;
    long _lastKey;

    // A recorder that fails must never cost the picture or the sound.
    void Keep(Action<IMediaRecorder> what)
    {
        if (_recorder is not { } r) return;
        try { what(r); }
        catch (Exception e) { _recorder = null; _faults.Warn("recorder failed", e); }
    }

    public VideoReassembler.Totals Totals => _frames.Snapshot();

    void Guard(string name, Action loop)
    {
        try { loop(); }
        catch (Exception e)
        {
            if (_stop) return; // sockets and keys go away under a stopping thread
            _log.Error("viewer", name + " thread failed", e);
            _link.Close("media failure");
        }
    }

    void OnRtt(double ms) => _frames.SetTiming(ms, Volatile.Read(ref _fps));

    void ReceiveLoop()
    {
        var buffer = GC.AllocateUninitializedArray<byte>(2048, true);
        var from = _socket.NewAddress();
        int n;
        while ((n = _socket.Receive(buffer, from)) >= 0 && !_stop)
        {
            if (!_opener.TryOpen(buffer.AsSpan(0, n), out var type, out uint seq, out var payload, out _)) continue;
            Interlocked.Add(ref ReceivedBytes, n);
            switch (type)
            {
                case MediaType.Video:
                    Interlocked.Increment(ref VideoDatagrams);
                    Schedule(_frames.Add(payload, seq, Clock.Now));
                    break;
                case MediaType.Audio when payload.Length is > 4 and <= 4 + 1275:
                    uint number = _audioBase + seq + 1;
                    if ((int)(number - LastAudio) > 0) LastAudio = number;
                    try { _audio.Submit(number, payload[4..]); }
                    catch (Exception e) { _faults.Warn("sound not accepted", e); }
                    if (_recorder is { } sound)
                        try { sound.Audio(number, payload[4..], Clock.Now); }
                        catch (Exception e) { _recorder = null; _faults.Warn("recorder failed", e); }
                    break;
                case MediaType.Probe when payload.Length >= 4:
                    Schedule(_frames.Probe(BinaryPrimitives.ReadUInt32BigEndian(payload), Clock.Now));
                    break;
            }
        }
    }

    void Schedule(long deadline)
    {
        Interlocked.Exchange(ref _frameDeadline, deadline); // full fence: the timer thread checks in the opposite order
        if (deadline < Volatile.Read(ref _scheduled)) _timer.Set();
    }

    void TimerLoop()
    {
        long nextHello = 0;
        long lastTick = 0, gap = Clock.FromMs(1);
        Span<byte> hello = stackalloc byte[Datagram.Overhead];
        while (!_stop)
        {
            long now = Clock.Now;
            // While something is held the host must not take our silence for a lost connection.
            long helloGap = Clock.FromMs(Volatile.Read(ref VideoDatagrams) == 0 ? 100 : Input.Holding ? 250 : 1000);
            if (now >= nextHello || nextHello - now > helloGap)
            {
                _helloSealer.Seal(hello);
                _socket.Send(hello);
                nextHello = now + helloGap;
            }
            long input = Input.Tick(now);
            long frames = Volatile.Read(ref _frameDeadline);
            if (now >= frames && now - lastTick >= gap)
            {
                lastTick = now;
                Volatile.Write(ref _frameDeadline, frames = _frames.Tick(now));
            }
            long until = Math.Min(nextHello, Math.Min(input, Math.Max(frames, lastTick + gap)));
            Interlocked.Exchange(ref _scheduled, until);
            // A datagram may have moved the deadline between the read and the write above.
            if (Volatile.Read(ref _frameDeadline) < until && until > lastTick + gap) continue;
            _timer.Wait(until);
        }
    }

    // ------------------------------------------------------------------------------------------- reassembly results

    void IReassemblySink.FrameReady(FrameAssembly frame)
    {
        List<FrameAssembly>? dropped = null;
        lock (_ready)
        {
            if (_ready.Count >= MaxReadyFrames)
            {
                // The presenter is still busy with an older picture. Keep only a bounded number of
                // pooled frames waiting; the deliver thread will start again from a key frame.
                dropped = new List<FrameAssembly>(_ready.Count + 1) { frame };
                while (_ready.TryDequeue(out var old)) dropped.Add(old);
            }
            else _ready.Enqueue(frame);
        }
        if (dropped != null)
        {
            foreach (var f in dropped) _frames.Recycle(f);
            Interlocked.Exchange(ref _restartDecoder, 1);
        }
        _delivery.Set();
    }

    void IReassemblySink.SendNack(uint frameIndex, int block, ReadOnlySpan<byte> shards)
    {
        Span<byte> d = stackalloc byte[Datagram.Overhead + 6 + shards.Length];
        var p = d[Datagram.Header..];
        BinaryPrimitives.WriteUInt32BigEndian(p, frameIndex);
        p[4] = (byte)block;
        p[5] = (byte)shards.Length;
        shards.CopyTo(p[6..]);
        _nackSealer.Seal(d);
        _socket.Send(d);
    }

    void IReassemblySink.RequestKeyFrame(long lastGood) => _link.Post(new IdrMsg { LastGood = lastGood });

    /// <summary>The decoder needs a fresh start.</summary>
    public void RequestKeyFrame() => Schedule(_frames.Restart(Clock.Now));

    /// <summary>New values from the host. They take effect with the first frame that has them.</summary>
    public void Reconfigure(VideoFormat format, uint? firstFrame)
    {
        Volatile.Write(ref _fps, format.Fps);
        _frames.SetTiming(_link.RttMs > 0 ? _link.RttMs : 5, format.Fps);
        lock (_formats) _formats.Enqueue((format, firstFrame));
    }

    void DeliverLoop()
    {
        while (!_stop)
        {
            if (Interlocked.Exchange(ref _restartDecoder, 0) != 0)
            {
                // Pictures were dropped while the presenter was blocked: never hand the decoder a gap.
                _frames.Restart(Clock.Now);
                List<FrameAssembly> stale = [];
                lock (_ready) while (_ready.TryDequeue(out var old)) stale.Add(old);
                // Recycle takes the reassembler lock: never call it while holding _ready.
                foreach (var old in stale) _frames.Recycle(old);
                _faults.Warn("decoder is too slow, starting again");
                continue;
            }
            FrameAssembly? frame = null;
            int waiting;
            lock (_ready)
            {
                waiting = _ready.Count;
                if (waiting > 0) frame = _ready.Dequeue();
            }
            if (frame == null) { _delivery.WaitOne(); continue; }
            if (waiting > 16)
            {
                // The decoder is stuck; going through old pictures would only add delay.
                _faults.Warn("decoder is too slow, starting again");
                List<FrameAssembly> stale = [frame];
                lock (_ready) while (_ready.TryDequeue(out var old)) stale.Add(old);
                foreach (var old in stale) _frames.Recycle(old);
                RequestKeyFrame();
                continue;
            }
            ApplyFormat(frame);
            if (frame.Key) Volatile.Write(ref _lastKey, frame.CompleteTicks);
            Keep(r => r.Video(frame.Data, frame.Key, frame.CompleteTicks, _configured));
            bool shown = false;
            try
            {
                _presenter.Submit(frame.Data, frame.Key, frame.CompleteTicks);
                LastSubmitTicks = Clock.Now;
                shown = true;
            }
            catch (Exception e)
            {
                _faults.Warn("decoder refused a frame", e);
                RequestKeyFrame();
            }
            _frames.Recycle(frame);
            if (shown && !_pictureSeen)
            {
                _pictureSeen = true;
                _onFirstPicture();
            }
        }
    }

    void ApplyFormat(FrameAssembly frame)
    {
        VideoFormat? next = null;
        lock (_formats)
            while (_formats.TryPeek(out var f) && (f.FirstFrame is { } first ? (int)(frame.Index - first) >= 0 : frame.Key))
            {
                next = f.Format;
                _formats.Dequeue();
            }
        if (next == null) return;
        bool same = next.Codec == _configured.Codec && next.Width == _configured.Width && next.Height == _configured.Height;
        bool late = next.Codec != _configured.Codec && !frame.Key;
        _configured = next;
        if (same) return;
        _presenter.Configure(next);
        if (late) RequestKeyFrame(); // the key frame of the new codec went to the old decoder
    }

    public void Dispose()
    {
        if (_stop) return;
        _link.RttMeasured -= OnRtt;
        _stop = true;
        _socket.Dispose();
        _timer.Set();
        _delivery.Set();
        foreach (var t in _threads) if (t != Thread.CurrentThread) t.Join();
        lock (_ready) while (_ready.TryDequeue(out var f)) f.FreeBuffers();
        _frames.Clear();
        _opener.Dispose();
        _inputSealer.Dispose();
        _nackSealer.Dispose();
        _helloSealer.Dispose();
        _timer.Dispose();
        _delivery.Dispose();
    }
}
