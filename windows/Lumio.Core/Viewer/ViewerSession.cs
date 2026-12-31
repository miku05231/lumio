using System.Net;
using System.Security.Cryptography;

namespace Lumio.Core;

/// <summary>A connection attempt or session ended. Retry tells whether another try can help.</summary>
sealed class SessionEnd(string reason, bool retry) : Exception(reason) { public bool Retry { get; } = retry; }

/// <summary>Where to connect and whom to expect there.</summary>
sealed record Destination(RemoteDevice Device, string? ExpectedFingerprint, Func<CancellationToken, Task<IReadOnlyList<IPEndPoint>>> Resolve);

/// <summary>Shows and controls one remote host; reconnects by itself after a short loss of the network.</summary>
sealed class ViewerSession : IViewerSession, IViewerSessionExtras
{
    readonly NodeContext _ctx;
    readonly Destination _destination;
    readonly ViewerRole _role;
    readonly CancellationTokenSource _stop = new();
    readonly object _gate = new();
    readonly object _wishGate = new();
    readonly Task _run;
    readonly DecodeLoadGuard? _decode;
    readonly Dictionary<int, byte[]> _cursors = [];
    StreamRequest _request;
    volatile ControlLink? _link;
    volatile ViewerMedia? _media;
    string? _expected;
    uint _lastAudio;
    bool _privacy, _relative, _streamed;
    int _disposed;
    int _viewers = 1;
    WireCaps _caps = Wire.NoCaps;
    IReadOnlyList<DisplayInfo> _displays = [];

    public RemoteDevice Device { get; private set; }
    public SessionPhase Phase { get; private set; } = SessionPhase.Connecting;
    public string? PairingCode { get; private set; }
    public string? Waiting { get; private set; }

    IMediaRecorder? _recorder;

    public void Record(IMediaRecorder? recorder)
    {
        lock (_gate)
        {
            _recorder = recorder;
            if (_media is { } media) media.Recorder = recorder;
        }
    }
    public string? EndReason { get; private set; }
    public IVideoPresenter Presenter { get; }
    public IAudioSink Audio { get; }
    public IReadOnlyList<DisplayInfo> Displays => _displays;
    public RemoteCaps Caps => _caps.ToCaps();
    public VideoFormat? Format { get; private set; }
    public bool IsWatching => _role == ViewerRole.Watch;
    public int ViewerCount => Volatile.Read(ref _viewers);
    public event Action? Changed;
    public event Action<SessionStats>? StatsUpdated;
    public event Action<CursorShape>? CursorChanged;
    public event Action<string>? Notice;
    public event Action<int, ushort, ushort>? Rumble;
    /// <summary>For the owner: the session is over and will not come back.</summary>
    public event Action<ViewerSession>? Finished;

    public ViewerSession(NodeContext ctx, Destination destination, StreamRequest request, ViewerRole role)
    {
        _ctx = ctx;
        _destination = destination;
        _role = role;
        _request = request;
        _expected = destination.ExpectedFingerprint;
        Device = destination.Device;
        Presenter = ctx.Options.Media.CreatePresenter();
        try { Audio = ctx.Options.Media.CreateAudioSink(); }
        catch { Presenter.Dispose(); throw; }
        if (Presenter is IDecodeLoad load)
            _decode = new DecodeLoadGuard(_wishGate, load, () => _request.Fps,
                fps => _ctx.Log.Guard("viewer", "frame rate wish", () => _link?.Post(new SetMsg { Fps = fps })),
                _ctx.Timings.DecodeRetry, _ctx.Timings.DecodeRetryMax);
        Presenter.NeedKeyFrame += OnNeedKeyFrame;
        _run = Task.Run(RunAsync);
    }

    void Raise() => _ctx.Log.Guard("viewer", "change event", () => Changed?.Invoke());

    void SetPhase(SessionPhase phase)
    {
        lock (_gate)
        {
            if (Phase == phase || Phase == SessionPhase.Ended) return;
            Phase = phase;
        }
        Raise();
    }

    void OnNeedKeyFrame() => _media?.RequestKeyFrame();

    // ------------------------------------------------------------------------------------------- life

    async Task RunAsync()
    {
        string reason;
        int attempt = 0;
        var delays = _ctx.Timings.Reconnect;
        while (true)
        {
            long began = Clock.Now;
            _streamed = false;
            SessionEnd end;
            try { end = await ConnectOnceAsync(attempt == 0 ? SessionPhase.Connecting : SessionPhase.Reconnecting).ConfigureAwait(false); }
            catch (SessionEnd e) { end = e; }
            catch (LinkException e)
            {
                _ctx.Log.Info("viewer", "connection lost: " + e.Message);
                end = new SessionEnd("连接已中断", true);
            }
            catch (OperationCanceledException) { end = new SessionEnd("已断开", false); }
            catch (Exception e)
            {
                _ctx.Log.Error("viewer", "session failed", e);
                end = new SessionEnd("连接出错：" + e.Message, false);
            }
            if (_stop.IsCancellationRequested) { reason = "已断开"; break; }
            // The tries count from the last time a picture was there.
            if (_streamed) attempt = 0;
            else if (attempt == 0) { reason = end.Message; break; }
            if (!end.Retry) { reason = end.Message; break; }
            if (attempt == delays.Length) { reason = "连接已中断，重试后仍无法恢复"; break; }
            SetPhase(SessionPhase.Reconnecting);
            _ctx.Log.Info("viewer", $"reconnecting, try {attempt + 1}, after {Clock.MsSince(began)} ms");
            try { await Task.Delay(delays[attempt++], _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { reason = "已断开"; break; }
        }
        lock (_gate) { EndReason = reason; PairingCode = null; Waiting = null; Phase = SessionPhase.Ended; }
        Raise();
        _ctx.Log.Guard("viewer", "finished event", () => Finished?.Invoke(this));
    }

    async Task<SessionEnd> ConnectOnceAsync(SessionPhase phase)
    {
        SetPhase(phase);
        var ct = _stop.Token;
        var targets = await _destination.Resolve(ct).ConfigureAwait(false);
        if (targets.Count == 0) throw new SessionEnd("设备不在线", phase == SessionPhase.Reconnecting);
        ControlLink link;
        try { link = await ControlLink.ConnectAsync(targets, _ctx.Certificate, _ctx.Timings.Connect, _ctx.Log, ct).ConfigureAwait(false); }
        catch (LinkException e)
        {
            _ctx.Log.Info("viewer", e.Message);
            throw new SessionEnd("无法连接到对方，请确认对方已开启远程连接，并且在同一网络中", true);
        }
        await using (link)
        {
            try
            {
                await Handshake.CheckAsync(_ctx, link, _expected).ConfigureAwait(false);
                var welcome = await Handshake.HelloAsync(_ctx, link, "session", ct).ConfigureAwait(false);
                Adopt(link, welcome);
                // "trusted" is the claim of the other side. Only our own store decides whether we know it.
                if (!welcome.Trusted || !_ctx.Trust.IsTrusted(link.PeerFingerprint)) welcome = await PairAsync(link, welcome, ct).ConfigureAwait(false);
                link.Trusted = true;
                _expected = link.PeerFingerprint;
                Remember(link, welcome);
                Adopt(link, welcome);
                link.StartKeepAlive(_ctx.Timings.Silence);
                return await StreamAsync(link, ct).ConfigureAwait(false);
            }
            finally { lock (_wishGate) { _link = null; _begun = false; } }
        }
    }

    void Adopt(ControlLink link, WelcomeMsg w)
    {
        Device = Device with
        {
            Id = DeviceIds.FromFingerprint(link.PeerFingerprintBytes), Fingerprint = link.PeerFingerprint,
            Name = _ctx.Trust.Get(link.PeerFingerprint)?.Alias ?? TextRules.Clean(w.Name, 64, "设备"),
            Kind = Wire.Kind(w.Kind), Os = TextRules.Clean(w.Os, 64), Address = link.Remote.Address.ToString(), Port = link.Remote.Port,
            Online = true, Trusted = _ctx.Trust.IsTrusted(link.PeerFingerprint), LastSeen = DateTimeOffset.Now,
        };
        _displays = Wire.CleanDisplays(w.Displays);
        _caps = w.Caps ?? Wire.NoCaps;
    }

    void Remember(ControlLink link, WelcomeMsg w)
    {
        _ctx.Trust.Add(new TrustedDevice
        {
            Fingerprint = link.PeerFingerprint, Name = TextRules.Clean(w.Name, 64, Device.Id), Kind = Wire.Kind(w.Kind),
            Os = TextRules.Clean(w.Os, 64), Address = link.Remote.Address.ToString(), Port = link.Remote.Port, Mac = Device.Mac,
            LastSeen = DateTimeOffset.Now, PairedAt = _ctx.Trust.Get(link.PeerFingerprint)?.PairedAt ?? DateTimeOffset.Now,
        });
        _ctx.DevicesChanged();
    }

    async Task<WelcomeMsg> PairAsync(ControlLink link, WelcomeMsg before, CancellationToken ct)
    {
        SetPhase(SessionPhase.Pairing);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_ctx.Timings.Pairing + TimeSpan.FromSeconds(5));
        try
        {
            var viewerNonce = RandomNumberGenerator.GetBytes(32);
            link.Post(new PairMsg { Commit = Convert.ToBase64String(Lumio.Core.PairingCode.Commit(viewerNonce)) });
            bool revealed = false, allowed = false;
            while (await link.ReadAsync(limit.Token).ConfigureAwait(false) is { } m)
            {
                switch (m.Message)
                {
                    case PairNonceMsg n when !revealed:
                        var hostNonce = Wire.Base64(n.Nonce, 32) ?? throw new SessionEnd("对方的配对信息无效", false);
                        PairingCode = Lumio.Core.PairingCode.Code(_ctx.Identity.FingerprintBytes, link.PeerFingerprintBytes, viewerNonce, hostNonce);
                        revealed = true;
                        link.Post(new PairRevealMsg { Nonce = Convert.ToBase64String(viewerNonce) });
                        Raise();
                        break;
                    case PairResultMsg r:
                        if (!r.Ok) throw new SessionEnd(TextRules.Clean(r.Reason, 200, "对方拒绝了配对"), false);
                        // "ok" without the exchange would skip the comparison of the code.
                        if (!revealed) throw new SessionEnd("对方的配对信息无效", false);
                        allowed = true;
                        break;
                    case WelcomeMsg w when allowed && w.Trusted:
                        PairingCode = null;
                        return w;
                }
            }
            throw new SessionEnd("对方关闭了连接", false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new SessionEnd("对方没有确认配对", false); }
        catch (LinkException e) { _ctx.Log.Info("viewer", "pairing: " + e.Message); throw new SessionEnd("配对没有完成，连接已关闭", false); }
        finally { PairingCode = null; }
    }

    async Task<SessionEnd> StreamAsync(ControlLink link, CancellationToken ct)
    {
        if (Phase != SessionPhase.Reconnecting) SetPhase(SessionPhase.Starting);
        Volatile.Write(ref _viewers, 1);
        var clipboard = new ClipboardLink(link, _ctx.Clipboard, () => _ctx.Settings.AllowClipboard && Caps.Clipboard);
        var decoders = _ctx.Options.Media.DecoderCodecs;
        StreamRequest request;
        lock (_wishGate)
        {
            // The wishes and the link they are sent to must change together: a set made while the session is
            // being rebuilt belongs either to this Start or to the Set that follows it, never to neither.
            var codecs = _request.Codecs.Where(decoders.Contains).Distinct().ToList();
            if (codecs.Count == 0) codecs = [.. decoders];
            request = _request;
            link.Post(new StartMsg
            {
                Mode = request.Mode == StreamMode.Extend ? "extend" : "mirror", DisplayId = request.DisplayId,
                Width = request.Width, Height = request.Height, Fps = request.Fps, BitrateKbps = request.BitrateKbps,
                Codecs = [.. codecs.Select(Wire.Name)], Audio = request.Audio, MaxDatagram = Math.Clamp(request.MaxDatagram, Datagram.MinSize, Datagram.MaxSize),
                Role = _role == ViewerRole.Watch ? "watch" : "control",
            });
            _link = link;
        }
        _ctx.Clipboard.Add(clipboard);
        var statistics = Task.CompletedTask;
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        SessionEnd? slow = null;
        try
        {
            while (await link.ReadAsync(ct).ConfigureAwait(false) is { } m)
            {
                switch (m.Message)
                {
                    case StartedMsg s:
                        Waiting = null;
                        CloseMedia();
                        Begin(link, s, request);
                        if (statistics.IsCompleted) statistics = StatisticsAsync(link, e => { slow = e; link.Close(e.Message); }, over.Token);
                        Raise();
                        break;
                    case ConfigMsg c when ReadFormat(c) is { } f:
                        // News about what is allowed must not make the decoder start again.
                        bool samePicture = c.Caps != null && c.FirstFrame == null && Format is { } old && (old.Codec, old.Width, old.Height, old.Fps) == (f.Codec, f.Width, f.Height, f.Fps);
                        Format = f;
                        if (c.Caps != null) _caps = c.Caps;
                        lock (_wishGate)
                            if (_request.Mode == StreamMode.Mirror && c.DisplayId is { Length: > 0 and < 256 } id) _request = _request with { DisplayId = id };
                        if (!samePicture) _media?.Reconfigure(f, c.FirstFrame);
                        Raise();
                        break;
                    case WaitingMsg w: Waiting = TextRules.Clean(w.Message, 120, "请在对方设备上同意投屏"); Raise(); break;
                    case FailedMsg f: return new SessionEnd(TextRules.Clean(f.Message, 200, "对方无法开始投屏"), false);
                    case EndedMsg e: return new SessionEnd(TextRules.Clean(e.Reason, 200, "对方结束了连接"), false);
                    case DisplaysMsg d: _displays = Wire.CleanDisplays(d.Displays); Raise(); break;
                    case CursorMsg c: OnCursor(c); break;
                    case RumbleMsg r when r.Pad is >= 0 and < 4:
                        _ctx.Log.Guard("viewer", "rumble event", () => Rumble?.Invoke(r.Pad, (ushort)Math.Clamp(r.Low, 0, 65535), (ushort)Math.Clamp(r.High, 0, 65535)));
                        break;
                    case ViewersMsg v when v.Count >= 0:
                        Volatile.Write(ref _viewers, v.Count);
                        Raise();
                        break;
                    default: clipboard.TryHandle(m); break;
                }
            }
            return new SessionEnd("对方关闭了连接", true);
        }
        catch (LinkException) when (slow != null) { return slow; }
        finally
        {
            _ctx.Clipboard.Remove(clipboard);
            over.Cancel();
            await statistics.ConfigureAwait(false);
            CloseMedia();
        }
    }

    static VideoFormat? ReadFormat(MediaMsg m)
    {
        if (Wire.Codec(m.Codec) is not { } codec || m.Width is < 16 or > 16384 || m.Height is < 16 or > 16384 || m.Fps is < 1 or > 1000) return null;
        return new VideoFormat(codec, m.Width, m.Height, m.Fps, Math.Clamp(m.BitrateKbps, 0, 10_000_000));
    }

    void Begin(ControlLink link, StartedMsg s, StreamRequest request)
    {
        var format = ReadFormat(s);
        var key = Wire.Base64(s.Key, 16);
        var salt = Wire.Base64(s.Salt, 4);
        if (format == null || key == null || salt == null || s.UdpPort is < 1 or > 65535) throw new SessionEnd("对方返回的参数无效", false);
        if (!_ctx.Options.Media.DecoderCodecs.Contains(format.Codec)) throw new SessionEnd("这台设备无法解码对方的视频格式", false);
        Format = format;
        if (s.Caps != null) _caps = s.Caps;
        Presenter.Configure(format);
        _decode?.StreamStarted();
        // The callback travels with the constructor: delivery threads start inside it and the first
        // picture can arrive before the constructor returns, so a later subscription would miss it.
        var media = new ViewerMedia(link, new MediaKeys(key, salt, (ushort)s.SessionId), s.UdpPort, request.MaxDatagram, format, _lastAudio,
            Presenter, Audio, _ctx.Options.MediaTap, _ctx.Log,
            () =>
            {
                _streamed = true;
                SetPhase(SessionPhase.Streaming);
            });
        _relative = false;
        lock (_gate)
        {
            _media = media;
            if (_recorder != null) media.Recorder = _recorder;
        }
        if (_privacy) link.Post(new PrivacyMsg { On = true });
        // A new connection starts with everything off on the other side.
        lock (_wishGate)
        {
            _begun = true;
            if (_viewOnly) link.Post(new SetMsg { ViewOnly = true });
            if (_muteHost) link.Post(new SetMsg { MuteHost = true });
            if (_lockOnEnd) link.Post(new SetMsg { LockOnEnd = true });
        }
    }

    void CloseMedia()
    {
        ViewerMedia? media;
        lock (_gate) { media = _media; _media = null; }
        if (media == null) return;
        media.Dispose();
        _lastAudio = media.LastAudio;
        // The host cannot take back any more what its game had set; without this the controller would go on shaking.
        for (int i = 0; i < 4; i++) { int pad = i; _ctx.Log.Guard("viewer", "rumble event", () => Rumble?.Invoke(pad, 0, 0)); }
        _decode?.StreamEnded();
    }

    void OnCursor(CursorMsg c)
    {
        if (c.Width is < 0 or > 1024 || c.Height is < 0 or > 1024) return;
        byte[]? png = null;
        if (c.Png is { Length: <= 4 << 20 } text)
        {
            png = new byte[text.Length / 4 * 3 + 3];
            if (!Convert.TryFromBase64String(text, png, out int n)) return;
            Array.Resize(ref png, n);
            if (_cursors.Count >= 256) _cursors.Clear();
            _cursors[c.Id] = png;
        }
        else _cursors.TryGetValue(c.Id, out png);
        var shape = new CursorShape(c.Visible, c.Id, c.HotX, c.HotY, c.Width, c.Height, png);
        _ctx.Log.Guard("viewer", "cursor event", () => CursorChanged?.Invoke(shape));
    }

    // ------------------------------------------------------------------------------------------- statistics

    async Task StatisticsAsync(ControlLink link, Action<SessionEnd> giveUp, CancellationToken ct)
    {
        VideoReassembler.Totals before = default;
        long bytesBefore = 0, last = Clock.Now, began = Clock.Now;
        ViewerMedia? watched = null;
        try
        {
            while (true)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                if (_media is not { } media || Format is not { } format) continue;
                if (media != watched) { watched = media; before = default; bytesBefore = 0; began = Clock.Now; }
                long now = Clock.Now;
                media.Alive(now);
                var t = media.Totals;
                long bytes = Interlocked.Read(ref media.ReceivedBytes);
                var render = Presenter.Stats;
                double seconds = Clock.ToMs(now - last) / 1000;
                last = now;
                long ok = t.FramesOk - before.FramesOk, total = t.ShardsTotal - before.ShardsTotal;
                long lost = Math.Clamp(t.ShardsLost - before.ShardsLost, 0, total);
                double host = ok > 0 ? (t.HostUs - before.HostUs) / 1000.0 / ok : 0;
                double assembly = ok > 0 ? Clock.ToMs(t.AssemblyTicks - before.AssemblyTicks) / ok : 0;
                link.Post(new StatsMsg
                {
                    FramesOk = ok, FramesLost = t.FramesLost - before.FramesLost, ShardsLost = lost, ShardsTotal = total,
                    Recovered = t.Recovered - before.Recovered, DecodeMs = Finite(render.DecodeMs), QueueMs = Finite(render.RenderWaitMs),
                    RenderFps = Finite(render.Fps), RttMs = Math.Round(link.RttMs, 2),
                });
                double network = link.RttMs / 2 + assembly;
                var stats = new SessionStats(render.Fps, (bytes - bytesBefore) * 8 / 1e6 / seconds, link.RttMs, host, network,
                    render.DecodeMs, render.RenderWaitMs, host + network + render.DecodeMs + render.RenderWaitMs,
                    total > 0 ? 100.0 * lost / total : 0, t.Recovered, format, render.DecoderName);
                before = t;
                bytesBefore = bytes;
                _ctx.Log.Guard("viewer", "statistics event", () => StatsUpdated?.Invoke(stats));
                if (!_streamed && Clock.ToMs(now - began) > _ctx.Timings.FirstPicture.TotalMilliseconds)
                {
                    giveUp(new SessionEnd(Volatile.Read(ref media.VideoDatagrams) == 0
                        ? "没有收到画面，请检查防火墙是否允许 Lumio 使用 UDP" : "画面无法恢复，网络丢包过多", false));
                    return;
                }
            }
        }
        catch (OperationCanceledException) { /* the connection ended */ }
        catch (Exception e) { _ctx.Log.Error("viewer", "statistics", e); }

        static double Finite(double v) => double.IsFinite(v) ? Math.Round(v, 2) : 0;
    }

    // ------------------------------------------------------------------------------------------- input

    static ushort Unit(double v, int max = 65535) => (ushort)Math.Clamp(Math.Round(v * 65535), 0, max);

    void PointerMode(bool relative)
    {
        if (_relative == relative) return;
        _relative = relative;
        _link?.Post(new SetMsg { CursorInPicture = relative });
    }

    public void PointerAbsolute(double u, double v)
    {
        if (_media is not { } m) return;
        PointerMode(false);
        m.Input.PointerAbsolute(Unit(u), Unit(v));
    }

    public void PointerRelative(int dx, int dy)
    {
        if (_media is not { } m) return;
        PointerMode(true);
        m.Input.PointerRelative(dx, dy);
    }

    public void Button(int button, bool down, double u = -1, double v = -1)
    {
        if (button is < 1 or > 5) return;
        bool here = u < 0 || v < 0 || double.IsNaN(u) || double.IsNaN(v);
        _media?.Input.Discrete(new InputEvent
        {
            // 65535,65535 means "where the pointer is", so the real corner is one step inside.
            Kind = InputKind.Button, A = button, B = down ? 1 : 0, C = here ? 65535 : Unit(u, 65534), D = here ? 65535 : Unit(v, 65534),
        });
    }

    public void Wheel(int vertical, int horizontal)
    {
        while (vertical != 0 || horizontal != 0)
        {
            int v = Math.Clamp(vertical, -32760, 32760), h = Math.Clamp(horizontal, -32760, 32760);
            _media?.Input.Discrete(new InputEvent { Kind = InputKind.Wheel, A = v, B = h });
            vertical -= v;
            horizontal -= h;
        }
    }

    public void Key(ushort virtualKey, ushort scanCode, bool down)
    {
        if (virtualKey <= 254) _media?.Input.Discrete(new InputEvent { Kind = InputKind.Key, A = virtualKey, B = scanCode, C = down ? 1 : 0 });
    }

    public void Gamepad(int pad, in PadState state) => _media?.Input.Gamepad(pad, state);

    public void SystemAction(byte action)
    {
        if (action is >= 1 and <= 5) _media?.Input.Discrete(new InputEvent { Kind = InputKind.System, A = action });
    }

    public void ReleaseAll() => _media?.Input.Discrete(new InputEvent { Kind = InputKind.ReleaseAll });

    public void SendText(string text)
    {
        for (int at = 0; at < text.Length;)
        {
            int n = Math.Min(4000, text.Length - at);
            if (at + n < text.Length && char.IsHighSurrogate(text[at + n - 1])) n--;
            _link?.Post(new TextMsg { Text = text.Substring(at, n) });
            at += n;
        }
    }

    // ------------------------------------------------------------------------------------------- wishes; kept for a reconnect

    public void SetBitrate(int kbps)
    {
        kbps = Math.Max(kbps, 0);
        lock (_wishGate)
        {
            _request = _request with { BitrateKbps = kbps };
            _link?.Post(new SetMsg { BitrateKbps = kbps, AutoBitrate = kbps == 0 });
        }
    }

    public void SetFps(int fps)
    {
        lock (_wishGate)
        {
            _request = _request with { Fps = fps };
            _link?.Post(new SetMsg { Fps = fps });
            _decode?.ChoiceChanged();
        }
    }

    public void SetAudio(bool on)
    {
        lock (_wishGate)
        {
            _request = _request with { Audio = on };
            _link?.Post(new SetMsg { Audio = on });
        }
    }

    public void SelectDisplay(string id)
    {
        lock (_wishGate)
        {
            _request = _request with { DisplayId = id };
            _link?.Post(new SetMsg { DisplayId = id });
        }
    }

    public void Power(string action)
    {
        if (!Caps.Power) { _ctx.Log.Guard("viewer", "notice event", () => Notice?.Invoke("对方没有允许电源操作")); return; }
        _link?.Post(new PowerMsg { Action = action });
    }

    public void SetPrivacy(bool on)
    {
        if (on && !Caps.Privacy) { _ctx.Log.Guard("viewer", "notice event", () => Notice?.Invoke("对方不支持隐私屏")); return; }
        _privacy = on;
        _link?.Post(new PrivacyMsg { On = on });
    }

    // ------------------------------------------------------------------------------------------- watching, view only, mute, lock

    // Kept here: before the stream has started there is nobody to tell, and a reconnect needs them again.
    bool _viewOnly, _muteHost, _lockOnEnd, _begun;

    public void SetViewOnly(bool on) { lock (_wishGate) { _viewOnly = on; if (_begun) _link?.Post(new SetMsg { ViewOnly = on }); } }

    public void SetMuteHost(bool on) { lock (_wishGate) { _muteHost = on; if (_begun) _link?.Post(new SetMsg { MuteHost = on }); } }

    public void SetLockOnEnd(bool on) { lock (_wishGate) { _lockOnEnd = on; if (_begun) _link?.Post(new SetMsg { LockOnEnd = on }); } }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                if (_link is { } link)
                {
                    // The media may already be closing on the run thread; input must never block teardown.
                    try { ReleaseAll(); } catch (ObjectDisposedException) { }
                    link.Post(new StopMsg());
                    // Closing the link cleanly may take a moment; no reconnect attempt may start in that time.
                    _stop.Cancel();
                    await link.CloseAsync("viewer left").ConfigureAwait(false);
                }
            }
            finally
            {
                _stop.Cancel();
                try { await _run.ConfigureAwait(false); }
                finally
                {
                    _decode?.Dispose();
                    Presenter.NeedKeyFrame -= OnNeedKeyFrame;
                    _ctx.Log.Guard("viewer", "presenter dispose", Presenter.Dispose);
                    _ctx.Log.Guard("viewer", "audio dispose", Audio.Dispose);
                }
            }
        }
        else await _run.ConfigureAwait(false);
    }
}
