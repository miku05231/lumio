using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Lumio.Core;

/// <summary>
/// One viewer's own transport inside a shared host stream: its socket, keys, datagram sealers, video sender and rate feedback.
/// What a viewer sends is checked here first; only the controlling viewer, and only while it may steer, reaches the shared state.
/// </summary>
sealed class HostViewer : IDisposable
{
    readonly HostStream _stream;
    readonly NodeContext _ctx;
    readonly ILog _log;
    readonly ControlLink _link;
    readonly int _maxDatagram;
    readonly uint _sessionId;
    readonly MediaSocket _socket;
    readonly MediaKeys _keys;
    readonly VideoSender _video;
    readonly DatagramSealer _audioSealer;
    readonly DatagramOpener _opener;
    readonly CancellationTokenSource _stop = new();
    readonly Thread _receiver;
    Task? _ticker;
    readonly HashSet<int> _cursorsSent = [];
    readonly object _cursorGate = new();
    readonly object _meter = new();
    int _disposed;
    long _opened;
    long _seenSkipped;
    double _fps, _mbps;
    volatile bool _viewerKnown;
    volatile bool _audioWanted;
    volatile bool _viewOnly;

    public HostConnection Connection { get; }
    public ControlLink Link => _link;
    public HostStream Stream => _stream;
    /// <summary>The one viewer that steers capture format, bitrate, display, privacy and the host's input.</summary>
    public bool Controller { get; }
    /// <summary>Set by this viewer: its input and clipboard traffic is dropped while true, and everything it held is released.</summary>
    public bool ViewOnly { get => _viewOnly; set => _viewOnly = value; }
    /// <summary>Set by this viewer: the host's speakers are silent while it is true. Undone when the viewer leaves.</summary>
    public bool MuteHost { get; set; }
    /// <summary>Set by this viewer: the host locks itself when this session ends, if power actions are allowed.</summary>
    public bool LockOnEnd { get; set; }
    public bool AudioWanted { get => _audioWanted; set => _audioWanted = value; }
    public bool IsAlive => Volatile.Read(ref _disposed) == 0;
    public double Fps { get { lock (_meter) return _fps; } }
    public double SentMbps { get { lock (_meter) return _mbps; } }

    public HostViewer(HostStream stream, HostConnection connection, StartMsg request, bool controller)
    {
        _stream = stream;
        _ctx = stream.Ctx;
        _log = _ctx.Log;
        Connection = connection;
        _link = connection.Link;
        Controller = controller;
        _maxDatagram = Math.Clamp(request.MaxDatagram, Datagram.MinSize, Datagram.MaxSize);
        _audioWanted = request.Audio;
        _viewerKnown = false;

        _keys = new MediaKeys(RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(4), 0);
        _sessionId = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        _keys = new MediaKeys(_keys.Key, _keys.Salt, (ushort)_sessionId);

        _socket = MediaSocket.Bind(_link.Local.Address, _ctx.Options.MediaPort, _log, _ctx.Options.MediaTap);
        try
        {
            // A watcher that cannot keep up loses pictures by itself: its sender gets a lower priority than the shared encoder path.
            _video = new VideoSender(_socket, _keys, _maxDatagram, _log, controller ? ThreadPriority.Highest : ThreadPriority.AboveNormal);
            _video.KeyFrameNeeded += OnSenderNeedsKey;
            _video.Failed += OnSenderFailed;
            _audioSealer = new DatagramSealer(_keys, MediaType.Audio, MediaDir.HostToViewer);
            _opener = new DatagramOpener(_keys, MediaDir.ViewerToHost);
            _receiver = new Thread(ReceiveLoop)
            {
                IsBackground = true, Priority = ThreadPriority.Highest, Name = controller ? "Lumio host receive" : "Lumio host receive (watcher)",
            };
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    /// <summary>Announces the viewer to itself, starts its receive thread and meter. The started message is the first one it gets.</summary>
    public void Start()
    {
        _opened = Clock.Now;
        // A viewer that joins a running stream starts with the rate and protection the shared stream has now.
        var now = _stream.FormatNow;
        _video.SetRate(now.Fps, now.BitrateKbps);
        _video.FecPercent = _stream.FecPercent;
        _ticker = Task.Run(TickAsync);
        _receiver.Start();
        _link.Post(Fill(new StartedMsg
        {
            SessionId = _sessionId, UdpPort = _socket.Port,
            Key = Convert.ToBase64String(_keys.Key), Salt = Convert.ToBase64String(_keys.Salt),
        }));
        var f = _stream.FormatNow;
        _log.Info("host", $"stream ready: {Wire.Name(f.Codec)} {f.Width}x{f.Height}@{f.Fps} {_stream.EncoderName}");
    }

    internal T Fill<T>(T m) where T : MediaMsg
    {
        var f = _stream.FormatNow;
        m.Codec = Wire.Name(f.Codec);
        m.Width = f.Width;
        m.Height = f.Height;
        m.Fps = f.Fps;
        m.BitrateKbps = f.BitrateKbps;
        m.DisplayId = _stream.DisplayId;
        m.FecPercent = _stream.FecPercent;
        m.Audio = _stream.AudioActive ? new AudioInfo() : null;
        m.Caps = _stream.CapsForViewer(Controller);
        return m;
    }

    internal uint NextIndex => _video.NextIndex;
    internal bool TryGetLastKey(out uint index, out long sent) => _video.TryGetLastKey(out index, out sent);
    internal void SetVideoRate(int fps, int kbps) => _video.SetRate(fps, kbps);
    internal void SetFec(int percent) => _video.FecPercent = percent;

    /// <summary>Called on the encoder's thread for every member; copies the picture into this viewer's own queue.</summary>
    internal void EnqueueVideo(in EncodedVideo v)
    {
        try
        {
            if (IsAlive) _video.Enqueue(v);
        }
        catch (Exception e) { _log.Error("host", "frame not sent", e); }
    }

    internal void SendCursor(CursorShape c)
    {
        bool first = c.Png != null;
        lock (_cursorGate)
        {
            if (first && !_cursorsSent.Add(c.Id)) first = false;
            if (_cursorsSent.Count > 4096) _cursorsSent.Clear();
        }
        _link.Post(new CursorMsg
        {
            Visible = c.Visible, Id = c.Id, HotX = c.HotX, HotY = c.HotY, Width = c.Width, Height = c.Height,
            Png = first ? Convert.ToBase64String(c.Png!) : null,
        });
    }

    /// <summary>One audio packet for this viewer only; its own key and sequence numbers.</summary>
    internal void SendAudio(ReadOnlySpan<byte> opus, long captureTicks)
    {
        if (!IsAlive || opus.Length is 0 or > 1275 || Datagram.Overhead + 4 + opus.Length > _maxDatagram) return;
        Span<byte> d = stackalloc byte[Datagram.Overhead + 4 + opus.Length];
        d.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(d[Datagram.Header..], (uint)Clock.ToUs(captureTicks));
        opus.CopyTo(d[(Datagram.Header + 4)..]);
        try
        {
            if (!_socket.HasPeer) return;
            _audioSealer.Seal(d);
            _socket.Send(d);
        }
        catch (ObjectDisposedException) { /* the viewer is leaving */ }
        catch (Exception e) { _log.Warn("host", "audio datagram", e); }
    }

    void OnSenderNeedsKey()
    {
        // From this viewer's sender thread. Any viewer's sender (a joining watcher's included) may need a key frame;
        // the request is merged and reaches the shared encoder from the stream queue.
        _stream.AskForKeyFromSender();
    }

    void OnSenderFailed(Exception e) => Fail(new StreamException("network", "视频发送失败", e));

    /// <summary>A failure of this viewer's transport; delivered on the stream queue so it is ordered with every other change.</summary>
    internal void Fail(StreamException e)
    {
        _stream.Post(() => { if (IsAlive) throw e; return Task.CompletedTask; });
    }

    void ReceiveLoop()
    {
        var buffer = GC.AllocateUninitializedArray<byte>(2048, pinned: true);
        var from = _socket.NewAddress();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                int n = _socket.Receive(buffer, from);
                if (n < 0) break;
                if (!_opener.TryOpen(buffer.AsSpan(0, n), out MediaType type, out uint seq, out var payload, out bool newest)) continue;
                if (newest && _socket.SetPeer(from) && !_viewerKnown)
                {
                    _viewerKnown = true;
                    _stream.OnViewerReachable(this);
                }
                switch (type)
                {
                    case MediaType.Input:
                        // A watcher's input is not an error: it simply has no effect. A view-only controller's is dropped too.
                        if (Controller && !ViewOnly) _stream.InputDatagram(payload, seq);
                        break;
                    case MediaType.Nack:
                        // Retransmission is transport, not control: every viewer's own sender keeps what it sent.
                        if (payload.Length >= 6 && payload.Length == 6 + payload[5])
                            _video.Repeat(BinaryPrimitives.ReadUInt32BigEndian(payload), payload[4], payload[6..]);
                        break;
                }
            }
        }
        catch (Exception e)
        {
            if (IsAlive) Fail(new StreamException("network", "媒体通道出错", e));
        }
    }

    async Task TickAsync()
    {
        try
        {
            long lastFrames = 0, lastBytes = 0, lastTick = Clock.Now;
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(1000, _stop.Token).ConfigureAwait(false);
                long now = Clock.Now;
                long frames = Interlocked.Read(ref _video.FramesSent);
                long bytes = Interlocked.Read(ref _socket.SentBytes);
                double seconds = Math.Max(Clock.ToMs(now - lastTick) / 1000.0, 0.001);
                lock (_meter) { _fps = (frames - lastFrames) / seconds; _mbps = (bytes - lastBytes) * 8 / 1e6 / seconds; }
                lastFrames = frames; lastBytes = bytes; lastTick = now;
                // Only the controlling viewer's own queue may slow the shared bitrate down; a watcher losing pictures never does.
                if (_video.FreshOverflow(ref _seenSkipped) && Controller) _stream.ControllerCongested();
                if (!_viewerKnown && Clock.MsSince(_opened) > _ctx.Timings.FirstPicture.TotalMilliseconds)
                {
                    Fail(new StreamException("udp", "视频通道没有连通，请检查防火墙是否允许 Lumio 使用 UDP"));
                    return;
                }
                _stream.NotifyStatusChanged();
            }
        }
        catch (OperationCanceledException) { /* this viewer left */ }
        catch (ObjectDisposedException) { /* this viewer left */ }
        catch (Exception e) { _log.Error("host", "viewer meter failed", e); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _socket.Dispose();
        try { _video.Dispose(); } catch (Exception e) { _log.Warn("host", "video sender dispose", e); }
        if (Thread.CurrentThread != _receiver) _receiver.Join(2000);
        _audioSealer.Dispose();
        _opener.Dispose();
        _stop.Dispose();
    }
}
