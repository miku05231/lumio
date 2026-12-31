using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Lumio.Core;

/// <summary>The stream cannot start or go on. Message is shown to the person at the viewer.</summary>
sealed class StreamException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}

/// <summary>
/// The capture, encoder, audio, input and privacy screen shared by every viewer of one host session.
/// Each viewer has its own socket, keys and sender in HostViewer; the shared side lives while at least one is a member.
/// Control operations run one at a time on the stream's own queue; encoder callbacks only touch thread-safe senders.
/// </summary>
sealed class HostStream : IDisposable
{
    readonly HostServer _server;
    readonly NodeContext _ctx;
    readonly StartMsg _request;
    readonly StreamMode _mode;
    readonly List<VideoCodec> _codecs;
    readonly CancellationTokenSource _stop = new();
    readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    Task _worker = Task.CompletedTask;
    int _disposed;

    readonly object _gate = new();
    readonly object _rateGate = new();
    readonly List<HostViewer> _members = [];
    HostViewer? _controller;
    HostViewer? _inputController;
    bool _closed;

    IDisplayLease? _lease;
    DisplayInfo _display = null!;
    IVideoSource? _source;
    IAudioSource? _audio;
    IPrivacyScreen? _privacy;
    HostInput? _input;
    RateController _rate = null!;
    int _appliedEncoder;
    bool _cursorInPicture, _mediaRunning;
    int _fps, _restarts;
    Action<VideoFormat>? _formatHandler;
    Action<Exception>? _faultHandler;
    long _lastRestart, _keyAsked;
    VideoFormat _format = null!;

    public event Action? StatusChanged;

    public HostStream(HostServer server, NodeContext ctx, StartMsg request)
    {
        _server = server;
        _ctx = ctx;
        _request = request;
        _mode = request.Mode == "extend" ? StreamMode.Extend : StreamMode.Mirror;
        _fps = Math.Clamp(request.Fps <= 0 ? 60 : request.Fps, 10, 360);
        var offered = (request.Codecs ?? []).Take(8).Select(Wire.Codec).OfType<VideoCodec>().Distinct().ToList();
        if (offered.Count == 0) offered.Add(VideoCodec.H264);
        _codecs = offered.Where(ctx.Options.Media.EncoderCodecs.Contains).ToList();
    }

    internal NodeContext Ctx => _ctx;
    internal bool IsAlive => Volatile.Read(ref _disposed) == 0;
    internal bool Post(Func<Task> work) => _work.Writer.TryWrite(work);

    public VideoFormat? FormatOrNull { get { lock (_rateGate) return _format; } }
    internal VideoFormat FormatNow { get { lock (_rateGate) return _format; } }
    internal int FecPercent { get { lock (_rateGate) return _rate.FecPercent; } }
    internal int BitrateKbps { get { lock (_rateGate) return _rate.BitrateKbps; } }
    internal string DisplayId => _display.Id;
    internal bool AudioActive => _audio != null;
    internal WireCaps Caps => CapsFor(_ctx);
    public string? EncoderName { get; private set; }
    public double LossPercent { get { lock (_rateGate) return _rate.LossPercent; } }

    public HostViewer? Controller { get { lock (_gate) return _controller; } }
    public bool Closed { get { lock (_gate) return _closed; } }
    public int Count { get { lock (_gate) return _members.Count; } }
    public int WatcherCount
    {
        get { lock (_gate) { int n = 0; foreach (var m in _members) if (!m.Controller) n++; return n; } }
    }
    public HostViewer[] Members() { lock (_gate) return [.. _members]; }
    public string? ControllerName { get { lock (_gate) return _controller?.Connection.PeerName; } }
    public string? FirstMemberName { get { lock (_gate) return _members.Count > 0 ? _members[0].Connection.PeerName : null; } }

    bool Contains(HostViewer v) { lock (_gate) return _members.Contains(v); }

    public static WireCaps CapsFor(NodeContext ctx)
    {
        var s = ctx.Settings;
        return new WireCaps(
            Input: s.AllowControl, Touch: s.AllowControl, Pad: s.AllowControl && (ctx.Options.GamepadAvailable?.Invoke() ?? true),
            Clipboard: s.AllowClipboard && ctx.Clipboard.Available, Files: s.AllowFiles,
            Privacy: s.AllowControl && ctx.Options.Privacy != null,
            Extend: ctx.Options.Displays.VirtualDisplay == VirtualDisplayState.Ready, Power: s.AllowPower, Audio: s.ShareAudio,
            Watch: true, ViewOnly: true, MuteHost: ctx.Options.SpeakerMute != null, LockOnEnd: s.AllowPower);
    }

    /// <summary>A watcher is told that somebody else controls the host: its stream capabilities carry no input.</summary>
    internal WireCaps CapsForViewer(bool controller)
        => controller ? CapsFor(_ctx) : CapsFor(_ctx) with { Input = false };

    /// <summary>What the host tells about the running session; Active even while no viewer is attached yet or the last is leaving.</summary>
    public HostStatus Status()
    {
        HostViewer? lead;
        HostViewer[] ms;
        lock (_gate)
        {
            ms = [.. _members];
            lead = _controller ?? (ms.Length > 0 ? ms[0] : null);
        }
        if (lead == null) return new HostStatus(HostPhase.Active, null, null, null, 0, 0, 0, 0, null);
        double fps = 0, mbps = 0;
        foreach (var m in ms) { if (m.Fps > fps) fps = m.Fps; mbps += m.SentMbps; }
        VideoFormat? f;
        double loss;
        lock (_rateGate) { f = _format; loss = _rate?.LossPercent ?? 0; }
        return new HostStatus(HostPhase.Active, lead.Connection.PeerName, f, EncoderName, fps, mbps, loss, lead.Link.RttMs, null, ms.Length);
    }

    void RaiseStatusChanged() => _ctx.Log.Guard("host", "status event", () => StatusChanged?.Invoke());
    internal void NotifyStatusChanged() => RaiseStatusChanged();

    /// <summary>From a viewer's sender thread: the shared encoder is only asked from the stream queue.</summary>
    internal void AskForKeyFromSender() => Post(() => { AskForKey(); return Task.CompletedTask; });

    // ------------------------------------------------------------------------------------------- opening

    /// <summary>Creates the display, capture and encoder once for all viewers. Capture begins when the first viewer's datagram arrives.</summary>
    public async Task OpenSharedAsync(CancellationToken ct = default)
    {
        if (_codecs.Count == 0) throw new StreamException("codec", "两台设备没有共同支持的视频编码");
        // A connection that goes away while the display or the encoder is still being prepared must not leave a capture behind.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        _display = await ChooseDisplayAsync(_request.DisplayId, linked.Token).ConfigureAwait(false);
        linked.Token.ThrowIfCancellationRequested();
        _source = CreateSource(_display);
        ApplyFormat(_source.Format, true);
        _input = new HostInput(_ctx.Options.InputSink, _display, _ctx.Settings.AllowControl,
            (pad, low, high) => { foreach (var v in Members()) v.Link.Post(new RumbleMsg { Pad = pad, Low = low, High = high }); }, () => _source?.Stir(), _ctx.Log);
        _ctx.Options.Displays.Changed += OnDisplaysChangedEvent;
        _worker = Task.Run(WorkLoop);
    }

    public HostViewer CreateViewer(HostConnection connection, StartMsg request, bool controller) =>
        new(this, connection, request, controller);

    public bool TryAdd(HostViewer viewer, bool asController)
    {
        lock (_gate)
        {
            if (_closed) return false;
            if (asController)
            {
                // The controller may have left while watchers stayed on: the next controlling viewer takes over the running stream.
                if (_controller != null) return false;
                _controller = viewer;
            }
            else if (_members.Count == 0) return false;
            _members.Add(viewer);
            // Ordered with the membership change: a viewer learns the new count from now on, never a stale one later.
            foreach (var m in _members) m.Link.Post(new ViewersMsg { Count = _members.Count, Controlling = m.Controller });
            return true;
        }
    }

    async Task<DisplayInfo> ChooseDisplayAsync(string? id, CancellationToken ct)
    {
        var displays = _ctx.Options.Displays;
        if (_mode == StreamMode.Extend)
        {
            if (displays.VirtualDisplay != VirtualDisplayState.Ready)
                throw new StreamException("driver", "对方电脑没有安装虚拟显示器，暂时不能作为扩展屏使用");
            int w = Even(Math.Clamp(_request.Width <= 0 ? 1920 : _request.Width, 640, 7680));
            int h = Even(Math.Clamp(_request.Height <= 0 ? 1080 : _request.Height, 480, 7680));
            try { _lease = await displays.CreateVirtualAsync(w, h, _fps, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { throw new StreamException("display", "无法创建扩展屏", e); }
            if (IsAlive) return _lease.Display;
            _lease.Dispose(); // disposed while the driver was still working
            throw new OperationCanceledException();
        }
        var all = displays.GetDisplays();
        return all.FirstOrDefault(d => d.Id == id) ?? all.FirstOrDefault(d => d.Primary) ?? all.FirstOrDefault()
            ?? throw new StreamException("display", "对方没有可以显示的屏幕");
    }

    static int Even(int v) => v & ~1;

    /// <summary>The picture keeps the shape of the display, fits the wish of the viewer and is never enlarged.</summary>
    internal static (int Width, int Height) FitSize(int displayWidth, int displayHeight, int wishWidth, int wishHeight)
    {
        double scale = 1;
        if (wishWidth > 0 && wishHeight > 0)
        {
            // A portrait phone asking a landscape computer means its size, not its orientation.
            if (wishWidth < wishHeight != displayWidth < displayHeight) (wishWidth, wishHeight) = (wishHeight, wishWidth);
            scale = Math.Min(1, Math.Min((double)wishWidth / displayWidth, (double)wishHeight / displayHeight));
        }
        return (Math.Max(Even((int)Math.Round(displayWidth * scale)), 160), Math.Max(Even((int)Math.Round(displayHeight * scale)), 90));
    }

    IVideoSource CreateSource(DisplayInfo display)
    {
        var (w, h) = _mode == StreamMode.Extend
            ? (Even(display.Width), Even(display.Height))
            : FitSize(display.Width, display.Height, Math.Clamp(_request.Width, 0, 16384), Math.Clamp(_request.Height, 0, 16384));
        Exception? last = null;
        foreach (var codec in _codecs)
        {
            var wanted = new VideoFormat(codec, w, h, _fps, StartBitrate(codec, w, h));
            IVideoSource? s = null;
            try
            {
                s = _ctx.Options.Media.CreateVideoSource(display, wanted);
                var source = s;
                Action<VideoFormat> onFormat = f => OnFormatChanged(source, f);
                Action<Exception> onFault = e => OnFaulted(source, e);
                s.Encoded += OnEncoded;
                s.FormatChanged += onFormat;
                s.CursorChanged += OnCursor;
                s.Faulted += onFault;
                _formatHandler = onFormat;
                _faultHandler = onFault;
                s.SetCursorInPicture(CursorInPicture);
                EncoderName = s.EncoderName;
                return s;
            }
            catch (Exception e)
            {
                _ctx.Log.Warn("host", $"{codec} on {display.Name} not possible", e);
                if (s != null)
                {
                    DetachSource(s);
                    _ctx.Log.Guard("host", "video source dispose", s.Dispose);
                }
                last = e;
            }
        }
        throw new StreamException("capture", "无法采集对方的屏幕", last);
    }

    void DetachSource(IVideoSource source)
    {
        source.Encoded -= OnEncoded;
        source.CursorChanged -= OnCursor;
        if (_formatHandler != null) source.FormatChanged -= _formatHandler;
        if (_faultHandler != null) source.Faulted -= _faultHandler;
        _formatHandler = null;
        _faultHandler = null;
    }

    int StartBitrate(VideoCodec codec, int w, int h)
    {
        if (_rate != null) lock (_rateGate)
        {
            int encoder = _rate.EncoderKbps(AudioActive);
            _appliedEncoder = encoder;
            return encoder;
        }
        int budget = _request.BitrateKbps > 0
            ? Math.Clamp(_request.BitrateKbps, RateController.MinManualKbps, RateController.MaxManualKbps)
            : RateController.AutomaticMaximum(codec, w, h, _fps);
        bool audio = AudioActive || (_request.Audio && _ctx.Settings.ShareAudio);
        return RateController.EncoderFor(budget, RateController.InitialFecPercent, audio);
    }

    /// <summary>Whoever cannot steer has no pointer of its own, so it is painted into the picture.</summary>
    bool CursorInPicture => _cursorInPicture || !_ctx.Settings.AllowControl;

    void ApplyFormat(VideoFormat f, bool first)
    {
        bool resized = first || _format is null || f.Codec != _format.Codec || f.Width != _format.Width || f.Height != _format.Height || f.Fps != _format.Fps;
        int fps, kbps;
        lock (_rateGate)
        {
            int automatic = RateController.AutomaticMaximum(f.Codec, f.Width, f.Height, f.Fps);
            if (first) _rate = new RateController(_request.BitrateKbps > 0 ? _request.BitrateKbps : automatic, _request.BitrateKbps <= 0);
            else if (resized && _rate.Automatic) _rate.SetMaximum(automatic, true);
            _format = f with { BitrateKbps = _rate.BitrateKbps };
            fps = _format.Fps;
            kbps = _format.BitrateKbps;
        }
        foreach (var m in Members()) m.SetVideoRate(fps, kbps);
    }

    void SendConfig(HostViewer viewer, uint? firstFrame = null)
    {
        viewer.Link.Post(viewer.Fill(new ConfigMsg { FirstFrame = firstFrame }));
        RaiseStatusChanged();
    }

    void BroadcastConfig(Dictionary<HostViewer, uint>? firsts = null)
    {
        foreach (var m in Members())
        {
            uint? first = firsts != null && firsts.TryGetValue(m, out var n) ? n : null;
            m.Link.Post(m.Fill(new ConfigMsg { FirstFrame = first }));
        }
        RaiseStatusChanged();
    }

    // ------------------------------------------------------------------------------------------- media

    void OnEncoded(in EncodedVideo v)
    {
        // Called on the encoder's thread; nothing may escape into it.
        try
        {
            if (!IsAlive) return;
            var ms = Members();
            foreach (var m in ms) m.EnqueueVideo(v);
        }
        catch (Exception e) { _ctx.Log.Error("host", "frame not sent", e); }
    }

    void OnFormatChanged(IVideoSource source, VideoFormat f)
    {
        if (!IsAlive) return;
        try
        {
            var ms = Members();
            var firsts = new Dictionary<HostViewer, uint>();
            foreach (var m in ms) firsts[m] = m.NextIndex;
            ApplyFormat(f, false);
            BroadcastConfig(firsts);
        }
        catch (Exception e) { _ctx.Log.Error("host", "format change", e); }
    }

    void OnCursor(CursorShape c)
    {
        if (!IsAlive || CursorInPicture) return;
        foreach (var m in Members()) m.SendCursor(c);
    }

    void OnFaulted(IVideoSource source, Exception error)
    {
        _ctx.Log.Error("host", "video source failed", error);
        // Never dispose a source on its own thread.
        Post(() =>
        {
            if (!IsAlive || source != _source) return Task.CompletedTask;
            if (Clock.MsSince(_lastRestart) > 30_000) _restarts = 0;
            _lastRestart = Clock.Now;
            if (++_restarts > 3) throw new StreamException("capture", "对方的屏幕采集反复中断", error);
            ReplaceSource(_display);
            return Task.CompletedTask;
        });
    }

    void ReplaceSource(DisplayInfo display)
    {
        var old = _source;
        _source = null;
        // The old one first: some systems allow only one capture of a screen and few encoders.
        if (old != null)
        {
            DetachSource(old);
            DisposeStep("video source", old.Dispose);
        }
        var ms = Members();
        var firsts = new Dictionary<HostViewer, uint>();
        foreach (var m in ms) firsts[m] = m.NextIndex;
        _source = CreateSource(display);
        _display = display;
        ApplyFormat(_source.Format, false);
        _input!.SetTarget(display);
        BroadcastConfig(firsts);
        if (_mediaRunning) StartSource();
    }

    void StartSource()
    {
        try { _source!.Start(); }
        catch (Exception e) { throw new StreamException("capture", "无法采集对方的屏幕", e); }
    }

    void CreateAudio()
    {
        try
        {
            _audio = _ctx.Options.Media.CreateAudioSource();
            _audio.Encoded += OnAudio;
        }
        catch (Exception e)
        {
            // Sound is not worth losing the picture for.
            _ctx.Log.Warn("host", "sound is not available", e);
            _audio = null;
        }
    }

    void StartAudio()
    {
        try { _audio?.Start(); }
        catch (Exception e)
        {
            _ctx.Log.Warn("host", "sound could not start", e);
            StopAudio();
            BroadcastConfig();
        }
    }

    void StopAudio()
    {
        if (_audio is not { } a) return;
        _audio = null;
        a.Encoded -= OnAudio;
        DisposeStep("audio source", a.Dispose);
    }

    void OnAudio(ReadOnlySpan<byte> opus, long captureTicks)
    {
        if (!IsAlive || opus.Length is 0 or > 1275) return;
        foreach (var v in Members()) if (v.AudioWanted) v.SendAudio(opus, captureTicks);
    }

    /// <summary>Called on a viewer's socket thread when the first authentic datagram of that viewer arrives.</summary>
    internal void OnViewerReachable(HostViewer v)
    {
        Post(() =>
        {
            if (!IsAlive || _mediaRunning || !v.IsAlive || !Contains(v)) return Task.CompletedTask;
            _mediaRunning = true;
            StartSource();
            StartAudio();
            RaiseStatusChanged();
            return Task.CompletedTask;
        });
    }

    internal void InputDatagram(ReadOnlySpan<byte> payload, uint seq)
    {
        _input?.Alive();
        _input?.Datagram(payload, seq);
    }

    // ------------------------------------------------------------------------------------------- frames and rate

    void OnSenderNeedsKey()
    {
        // From the encoder's thread. A direct call back into it could deadlock.
        ThreadPool.UnsafeQueueUserWorkItem(static s => s.AskForKey(), this, false);
    }

    void AskForKey()
    {
        if (!IsAlive) return;
        Volatile.Write(ref _keyAsked, Clock.Now);
        try { _source?.RequestKeyFrame(); }
        catch (ObjectDisposedException) { /* replaced or stopped in this moment; the next source starts with a key frame */ }
        catch (Exception e) { _ctx.Log.Warn("host", "key frame request failed", e); }
    }

    internal void OnIdr(HostViewer from, long lastGood)
    {
        // The viewers repeat the wish until the picture arrives; one key frame answers all of them.
        if (Clock.MsSince(Volatile.Read(ref _keyAsked)) < 80) return;
        if (from.TryGetLastKey(out uint index, out long sent) && index > lastGood && Clock.MsSince(sent) < 60 + from.Link.RttMs) return;
        AskForKey();
    }

    /// <summary>Called from a viewer's receive thread. Only the controlling viewer's feedback drives the shared bitrate.</summary>
    internal void ControllerStats(StatsMsg s)
    {
        bool changed;
        int encoder;
        lock (_rateGate)
        {
            changed = _rate.Report(Limit(s.FramesOk), Limit(s.FramesLost), Limit(s.ShardsLost), Limit(s.ShardsTotal),
                double.IsFinite(s.QueueMs) ? s.QueueMs : 0, double.IsFinite(s.RttMs) ? s.RttMs : 0,
                Math.Clamp(_request.MaxDatagram, Datagram.MinSize, Datagram.MaxSize));
            // Audio joining or leaving moves the share the encoder may use even when the wire budget does not.
            encoder = _rate.EncoderKbps(_audio != null);
        }
        if (changed || encoder != _appliedEncoder) ApplyRate();

        static long Limit(long v) => Math.Clamp(v, 0, 10_000_000);
    }

    internal void ControllerCongested()
    {
        bool lower;
        lock (_rateGate) lower = _rate.Congested();
        if (lower) ApplyRate();
    }

    void ApplyRate()
    {
        int kbps, fec, fps, encoder;
        lock (_rateGate)
        {
            kbps = _rate.BitrateKbps;
            fec = _rate.FecPercent;
            encoder = _rate.EncoderKbps(_audio != null);
            _appliedEncoder = encoder;
            _format = _format with { BitrateKbps = kbps };
            fps = _format.Fps;
        }
        foreach (var m in Members())
        {
            if (m.Controller) m.SetFec(fec);
            m.SetVideoRate(fps, kbps);
        }
        if (!IsAlive) return;
        try { _source?.SetBitrate(encoder); }
        catch (ObjectDisposedException) { /* replaced in this moment; the next source gets the rate at creation */ }
        catch (Exception e) { _ctx.Log.Warn("host", "bitrate not accepted", e); }
    }

    // ------------------------------------------------------------------------------------------- settings of one viewer

    /// <summary>Runs on the stream queue. The controlling viewer steers the shared state; a watcher may only toggle its own sound.</summary>
    internal void ApplySet(HostViewer v, SetMsg m)
    {
        if (!IsAlive) return;
        if (!v.Controller)
        {
            if (m.Audio is { } wa && wa != v.AudioWanted)
            {
                v.AudioWanted = wa;
                UpdateAudio();
                SendConfig(v);
            }
            return;
        }
        bool config = false;
        if (m.BitrateKbps is not null || m.AutoBitrate is not null)
        {
            int wanted = Math.Max(m.BitrateKbps ?? 0, 0);
            bool automatic = m.AutoBitrate ?? wanted == 0;
            lock (_rateGate)
                _rate.SetMaximum(wanted > 0 ? wanted : automatic
                    ? RateController.AutomaticMaximum(_format.Codec, _format.Width, _format.Height, _format.Fps) : _rate.BitrateKbps, automatic);
            ApplyRate();
            config = true;
        }
        if (m.CursorInPicture is { } inPicture)
        {
            _cursorInPicture = inPicture;
            _source?.SetCursorInPicture(CursorInPicture);
        }
        if (m.ViewOnly is { } viewOnly)
        {
            v.ViewOnly = viewOnly;
            UpdateInputEnabled();
        }
        if (m.MuteHost is { } muteHost)
        {
            v.MuteHost = muteHost;
            ApplyMute();
        }
        if (m.LockOnEnd is { } lockOnEnd) v.LockOnEnd = lockOnEnd;
        if (m.Audio is { } audio && audio != v.AudioWanted)
        {
            v.AudioWanted = audio;
            UpdateAudio();
            config = true;
        }
        if (m.Fps is { } fps and > 0 && Math.Clamp(fps, 10, 360) is var f && f != _fps)
        {
            _fps = f;
            // A real encoder picks the new frame rate up on its own thread and may not refresh its Format at all.
            // The status and every viewer have to follow the wish at once, not the encoder's old report.
            lock (_rateGate)
            {
                _format = _format with { Fps = f };
                if (_rate.Automatic)
                    _rate.SetMaximum(RateController.AutomaticMaximum(_format.Codec, _format.Width, _format.Height, f), true);
            }
            _source?.SetFps(f);
            ApplyRate();
            config = true;
        }
        if (m.DisplayId is { Length: > 0 } id && id != _display.Id && _mode == StreamMode.Mirror
            && _ctx.Options.Displays.GetDisplays().FirstOrDefault(d => d.Id == id) is { } next)
        {
            var before = _display;
            try { ReplaceSource(next); }
            catch (StreamException e)
            {
                _ctx.Log.Warn("host", "changing the display failed, going back", e);
                ReplaceSource(before);
            }
            config = false;
        }
        if (config)
        {
            if (m.Audio is not null || m.BitrateKbps is not null || m.AutoBitrate is not null || m.Fps is not null) BroadcastConfig();
            else SendConfig(v);
        }
    }

    bool UpdateAudio()
    {
        bool wanted = false;
        foreach (var m in Members()) if (m.AudioWanted) { wanted = true; break; }
        bool on = wanted && _ctx.Settings.ShareAudio;
        if (on == (_audio != null)) return false;
        if (!on) StopAudio();
        else
        {
            CreateAudio();
            if (_mediaRunning) StartAudio();
        }
        return true;
    }

    internal bool RefreshAudio() => UpdateAudio();

    internal void RefreshInputEnabled() => UpdateInputEnabled();

    /// <summary>True while at least one viewer asked the host to be silent; the sound stream itself stays untouched.</summary>
    internal void ApplyMute()
    {
        var mute = _ctx.Options.SpeakerMute;
        if (mute == null) return;
        bool desired;
        lock (_gate) { desired = false; foreach (var m in _members) if (m.MuteHost) { desired = true; break; } }
        try { if (mute.On != desired) mute.On = desired; }
        catch (Exception e) { _ctx.Log.Warn("host", "speaker mute", e); }
    }

    void UpdateInputEnabled()
    {
        if (_input == null) return;
        var controller = Controller;
        bool handover = !ReferenceEquals(_inputController, controller);
        _inputController = controller;
        _input.Enabled = _ctx.Settings.AllowControl && controller is { ViewOnly: false };
        // Every viewer counts its input events from its own start: a new controller's first events must not look older than the last one's.
        if (handover && controller != null) _input.NewController();
    }

    /// <summary>The person at this computer changed a permission; it holds from this moment.</summary>
    public void SettingsChanged() => Post(() =>
    {
        UpdateInputEnabled();
        UpdateAudio();
        _source?.SetCursorInPicture(CursorInPicture);
        if (!_ctx.Settings.AllowControl) SetPrivacyNow(false);
        BroadcastConfig();
        return Task.CompletedTask;
    });

    /// <summary>Called when a viewer changes view-only. Another viewer's view-only never touches the input of the controller.</summary>
    internal void ViewOnlyChanged(HostViewer v) => UpdateInputEnabled();

    void OnDisplaysChangedEvent() => Post(() => { DisplaysChangedNow(); return Task.CompletedTask; });

    void DisplaysChangedNow()
    {
        var all = _ctx.Options.Displays.GetDisplays();
        foreach (var m in Members()) m.Link.Post(new DisplaysMsg { Displays = [.. all] });
        var now = all.FirstOrDefault(d => d.Id == _display.Id);
        if (now != null)
        {
            // The source reports a new size by itself; input needs the new place on the desktop.
            if (now.Left == _display.Left && now.Top == _display.Top && now.Width == _display.Width && now.Height == _display.Height) return;
            _display = now;
            _input!.SetTarget(now);
        }
        else if (_mode == StreamMode.Mirror && all.Count > 0) ReplaceSource(all.FirstOrDefault(d => d.Primary) ?? all[0]);
    }

    internal void InputText(string? text)
    {
        if (_ctx.Settings.AllowControl && text is { Length: > 0 and <= 10_000 }) _input!.Text(text);
    }

    internal void SetPrivacyNow(bool on)
    {
        if (on && (!_ctx.Settings.AllowControl || _ctx.Options.Privacy == null)) return;
        if (_privacy == null && !on) return;
        try
        {
            _privacy ??= _ctx.Options.Privacy!();
            _privacy.On = on;
        }
        catch (Exception e) { _ctx.Log.Warn("host", "privacy screen", e); }
    }

    // ------------------------------------------------------------------------------------------- members

    /// <summary>
    /// A viewer left or its connection ended. The change runs on the stream's own queue, so it never races with a
    /// setting or a display change that is being applied; the others keep running, the last one ends the stream.
    /// </summary>
    public void Leave(HostViewer v)
    {
        if (!Post(() => { LeaveNow(v); return Task.CompletedTask; })) LeaveNow(v);
    }

    void LeaveNow(HostViewer v)
    {
        HostViewer[] remaining;
        bool last, wasController;
        lock (_gate)
        {
            if (!_members.Remove(v)) return;
            wasController = ReferenceEquals(_controller, v);
            if (wasController) _controller = null;
            last = _members.Count == 0;
            if (last) _closed = true;
            remaining = [.. _members];
            foreach (var m in remaining) m.Link.Post(new ViewersMsg { Count = remaining.Length, Controlling = m.Controller });
        }
        // Its own transport first: no callback of it may arrive after this.
        v.Dispose();
        // Lock on end: every way this viewer's session can end comes through here.
        if (v.LockOnEnd && _ctx.Settings.AllowPower)
        {
            _ctx.Log.Info("host", "session ended, locking the computer");
            _ = Task.Run(() => _ctx.Log.Guard("host", "power action", _ctx.Power.Lock));
        }
        // A mute that no remaining viewer asked for is undone at once; the last viewer leaving always restores the sound.
        ApplyMute();
        if (wasController) UpdateInputEnabled();
        bool audio = UpdateAudio();
        if (audio) foreach (var m in remaining) m.Link.Post(m.Fill(new ConfigMsg()));
        RaiseStatusChanged();
        if (last)
        {
            _ctx.Log.Info("host", "stream ended");
            Dispose();
            _server.OnStreamDisposed(this);
        }
    }

    async Task WorkLoop()
    {
        try
        {
            await foreach (var work in _work.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (_stop.IsCancellationRequested) continue;
                try { await work().ConfigureAwait(false); }
                catch (StreamException e) { _server.FailStream(this, e); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                catch (Exception e)
                {
                    _ctx.Log.Error("host", "stream operation failed", e);
                    _server.FailStream(this, new StreamException("internal", "对方电脑上出现错误，连接已结束", e));
                }
            }
        }
        catch (OperationCanceledException) { /* disposed */ }
        catch (ObjectDisposedException) { /* disposed */ }
    }

    // ------------------------------------------------------------------------------------------- end

    internal void DisposeStep(string name, Action dispose)
    {
        // A driver that hangs must not keep the virtual display or the privacy screen alive.
        var t = Task.Run(() => _ctx.Log.Guard("host", name + " dispose", dispose));
        if (!t.Wait(5000)) _ctx.Log.Error("host", name + " does not stop, going on without it");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _work.Writer.TryComplete();
        _ctx.Options.Displays.Changed -= OnDisplaysChangedEvent;
        HostViewer[] left;
        lock (_gate) { left = [.. _members]; _members.Clear(); _controller = null; }
        foreach (var v in left) { try { v.Dispose(); } catch (Exception e) { _ctx.Log.Warn("host", "viewer dispose", e); } }
        // What disturbs the person at this computer goes first.
        var mute = _ctx.Options.SpeakerMute;
        if (mute is { On: true })
        {
            try { mute.On = false; } catch (Exception e) { _ctx.Log.Warn("host", "speaker mute", e); }
        }
        var source = _source;
        if (source != null) DetachSource(source);
        if (_input != null) DisposeStep("input", _input.Dispose);
        if (_privacy != null) DisposeStep("privacy screen", _privacy.Dispose);
        if (source != null) DisposeStep("video source", source.Dispose);
        StopAudio();
        if (_lease != null) DisposeStep("virtual display", _lease.Dispose);
    }
}
