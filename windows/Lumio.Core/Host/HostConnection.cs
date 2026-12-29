using System.Security.Cryptography;
using System.Threading.Channels;

namespace Lumio.Core;

/// <summary>
/// One incoming control connection from the TLS handshake to its end.
/// It may carry pairing and file offers, or join the host's shared stream as its controlling or a watching viewer.
/// </summary>
sealed class HostConnection(NodeContext ctx, HostServer server, ControlLink link)
{
    readonly CancellationTokenSource _stop = new();
    readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    Task<Incoming?>? _pendingRead;
    volatile HostViewer? _viewer;
    ClipboardLink? _clipboard;
    Task _worker = Task.CompletedTask;
    int _workerStarted;
    long _powerAt = long.MinValue / 2;

    public ControlLink Link => link;
    public string Fingerprint => link.PeerFingerprint;
    public string PeerName { get; private set; } = "";
    public DeviceKind PeerKind { get; private set; }
    public HostStream? Stream => _viewer?.Stream;

    /// <summary>The stream membership of this connection is decided once; only the connection's worker changes it.</summary>
    public void Attach(HostViewer viewer) => _viewer = viewer;

    // At most one read is outstanding; whoever stops waiting for it leaves it for the next caller.
    Task<Incoming?> NextAsync()
    {
        var t = _pendingRead ?? link.ReadAsync().AsTask();
        _pendingRead = t;
        return Take(t);

        async Task<Incoming?> Take(Task<Incoming?> read)
        {
            var m = await read.ConfigureAwait(false);
            Interlocked.CompareExchange(ref _pendingRead, null, read);
            return m;
        }
    }

    async Task<Incoming?> NextAsync(Task limit, string late)
    {
        var next = NextAsync();
        if (await Task.WhenAny(next, limit).ConfigureAwait(false) != next)
        {
            _ = next.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new LinkException(late);
        }
        return await next.ConfigureAwait(false);
    }

    public async Task RunAsync()
    {
        try
        {
            var first = await NextAsync(Task.Delay(ctx.Timings.Hello), "no hello").ConfigureAwait(false);
            if (first?.Message is not HelloMsg hello) throw new LinkException("first message is not hello");
            PeerName = TextRules.Clean(hello.Name, 64, DeviceIds.FromFingerprint(link.PeerFingerprintBytes));
            PeerKind = Wire.Kind(hello.Kind);

            bool trusted = ctx.Trust.IsTrusted(Fingerprint);
            link.Trusted = trusted;
            if (trusted) Remember(hello);
            link.Post(Welcome(trusted));
            if (!trusted && !await PairAsync(null, hello).ConfigureAwait(false)) return;

            if (hello.Purpose == "file") await ReceiveFilesAsync().ConfigureAwait(false);
            else await SessionAsync(hello).ConfigureAwait(false);
        }
        catch (LinkException e) { ctx.Log.Info("host", $"connection ended: {e.Message}"); }
        catch (Exception e) { ctx.Log.Error("host", "connection failed", e); }
        finally { await link.CloseAsync("closed").ConfigureAwait(false); }
    }

    void Remember(HelloMsg hello) => ctx.Trust.Add(new TrustedDevice
    {
        Fingerprint = Fingerprint, Name = PeerName, Kind = PeerKind, Os = TextRules.Clean(hello.Os, 64),
        Address = link.Remote.Address.ToString(), LastSeen = DateTimeOffset.Now,
        PairedAt = ctx.Trust.Get(Fingerprint)?.PairedAt ?? DateTimeOffset.Now,
    });

    WelcomeMsg Welcome(bool trusted) => new()
    {
        Id = ctx.Identity.DeviceId, Name = ctx.Name, Kind = Wire.Name(ctx.Kind), Os = ctx.Os, AppVersion = ctx.Options.AppVersion,
        Trusted = trusted,
        Displays = trusted ? [.. ctx.Options.Displays.GetDisplays()] : [],
        Caps = trusted ? HostStream.CapsFor(ctx) : Wire.NoCaps,
    };

    // ------------------------------------------------------------------------------------------- pairing

    /// <summary>Runs the exchange and asks the person here. Everything that is not part of it is dropped.</summary>
    async Task<bool> PairAsync(PairMsg? opening, HelloMsg hello)
    {
        var limit = Task.Delay(ctx.Timings.Pairing);
        const string late = "pairing not completed in time";
        while (opening == null)
        {
            if (await NextAsync(limit, late).ConfigureAwait(false) is not { } m) return false;
            opening = m.Message as PairMsg;
        }
        var address = link.Remote.Address;
        bool scored = false;
        void Score(bool refused) { if (scored) return; scored = true; server.Pairing.Failed(address, refused); }
        if (server.Pairing.IsBlocked(address)) return RefusePairing("尝试次数过多，请过一分钟再试");
        if (!server.Pairing.TryEnter()) return RefusePairing("对方正在与另一台设备配对，请稍后再试");
        try
        {
            if (Wire.Base64(opening.Commit, 32) is not { } commit) throw new LinkException("bad commitment");
            var hostNonce = RandomNumberGenerator.GetBytes(32);
            link.Post(new PairNonceMsg { Nonce = Convert.ToBase64String(hostNonce) });
            byte[]? viewerNonce = null;
            while (viewerNonce == null)
            {
                if (await NextAsync(limit, late).ConfigureAwait(false) is not { } m) return false;
                if (m.Message is PairRevealMsg r) viewerNonce = Wire.Base64(r.Nonce, 32) ?? throw new LinkException("bad nonce");
            }
            if (!CryptographicOperations.FixedTimeEquals(PairingCode.Commit(viewerNonce), commit))
            {
                Score(true);
                throw new LinkException("commitment does not match");
            }
            var code = PairingCode.Code(link.PeerFingerprintBytes, ctx.Identity.FingerprintBytes, viewerNonce, hostNonce);
            var request = new PairingRequest(PeerName, PeerKind, address.ToString(), code,
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            try
            {
                if (!ctx.AskPairing(request)) return RefusePairing("对方现在无法确认配对");
                while (true)
                {
                    var next = NextAsync();
                    var done = await Task.WhenAny(request.Answer.Task, next, limit).ConfigureAwait(false);
                    if (done == next)
                    {
                        // Watching the connection meanwhile: the question goes away when the viewer does.
                        if (await next.ConfigureAwait(false) == null) { Score(false); return false; }
                        continue;
                    }
                    _ = next.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    if (done == limit) { Score(false); return RefusePairing("对方没有回应"); }
                    bool allowed = request.Answer.Task.IsCompletedSuccessfully && request.Answer.Task.Result;
                    if (!allowed) { Score(true); return RefusePairing("对方拒绝了配对"); }
                    break;
                }
            }
            catch (LinkException) { Score(false); throw; }
            finally { request.Answer.TrySetResult(false); }

            server.Pairing.Succeeded(address);
            Remember(hello);
            link.Trusted = true;
            link.Post(new PairResultMsg { Ok = true });
            link.Post(Welcome(true));
            ctx.Log.Info("host", "paired with " + DeviceIds.FromFingerprint(link.PeerFingerprintBytes));
            ctx.DevicesChanged();
            return true;
        }
        catch (LinkException)
        {
            // Giving up or sending malformed pairing messages still counts as an abandoned attempt.
            Score(false);
            throw;
        }
        finally { server.Pairing.Leave(); }
    }

    bool RefusePairing(string reason)
    {
        link.Post(new PairResultMsg { Ok = false, Reason = reason });
        return false;
    }

    // ------------------------------------------------------------------------------------------- files

    async Task ReceiveFilesAsync()
    {
        link.StartKeepAlive(ctx.Timings.FileSilence);
        if (!server.TryEnterTransfer())
        {
            link.Post(new RefuseMsg { Reason = "对方正在接收太多文件，请稍后再试" });
            return;
        }
        try
        {
            var receiver = new FileReceiver(link, Fingerprint, ctx.Parts, () => ctx.DownloadFolder,
                () => ctx.Settings.AllowFiles && ctx.Trust.IsTrusted(Fingerprint), ctx.FileProgressed, ctx.Log);
            await receiver.RunAsync(NextAsync, link.Closed).ConfigureAwait(false);
        }
        finally { server.LeaveTransfer(); }
    }

    // ------------------------------------------------------------------------------------------- session

    /// <summary>Only the controlling viewer that is not viewing-only may copy anything, in either direction.</summary>
    bool ClipboardAllowed()
    {
        var v = _viewer;
        return ctx.Settings.AllowClipboard && v is { Controller: true, ViewOnly: false };
    }

    async Task SessionAsync(HelloMsg hello)
    {
        link.StartKeepAlive(ctx.Timings.Silence);
        _clipboard = new ClipboardLink(link, ctx.Clipboard, ClipboardAllowed);
        ctx.Clipboard.Add(_clipboard);
        ctx.Options.Displays.Changed += OnDisplaysChanged;
        var worker = _worker = Task.Run(WorkAsync);
        Interlocked.Exchange(ref _workerStarted, 1);
        try
        {
            while (await NextAsync().ConfigureAwait(false) is { } m)
            {
                if (!ctx.Trust.IsTrusted(Fingerprint)) throw new LinkException("trust was withdrawn");
                if (m.Message is PairMsg again)
                {
                    // The viewer has forgotten this computer while we still know it: it may ask for the code again
                    // as long as no stream membership has been decided on this connection.
                    if (_viewer != null || !await PairAsync(again, hello).ConfigureAwait(false)) return;
                    continue;
                }
                Handle(m);
            }
        }
        finally
        {
            ctx.Options.Displays.Changed -= OnDisplaysChanged;
            ctx.Clipboard.Remove(_clipboard);
            _stop.Cancel();
            _work.Writer.TryComplete();
            await worker.ConfigureAwait(false);
            CloseShared();
        }
    }

    void Queue(Func<Task> work) => _work.Writer.TryWrite(work);

    async Task WorkAsync()
    {
        await foreach (var work in _work.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (_stop.IsCancellationRequested) continue;
            try { await work().ConfigureAwait(false); }
            catch (StreamException e) { Fail(e); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception e)
            {
                ctx.Log.Error("host", "stream operation failed", e);
                if (_viewer != null) Fail(new StreamException("internal", "对方电脑上出现错误，连接已结束", e));
            }
        }
    }

    void Fail(StreamException e)
    {
        ctx.Log.Warn("host", $"stream failed: {e.Code}", e.InnerException ?? e);
        CloseShared();
        server.LastError = e.Message;
        link.Post(new FailedMsg { Code = e.Code, Message = e.Message });
    }

    /// <summary>The shared stream tells one of its viewers that it failed; that viewer's connection leaves it and reports why.</summary>
    internal void NotifyFailure(StreamException e)
    {
        CloseShared();
        link.Post(new FailedMsg { Code = e.Code, Message = e.Message });
    }

    void Handle(Incoming m)
    {
        switch (m.Message)
        {
            case StartMsg s: Queue(() => StartAsync(s)); return;
            case StopMsg: Queue(() => { End("对方已结束连接"); return Task.CompletedTask; }); return;
        }
        var v = _viewer;
        if (v == null) return; // nothing else has a meaning, or a right, without a running stream
        var stream = v.Stream;
        if (_clipboard!.TryHandle(m)) return;
        switch (m.Message)
        {
            // A key frame is for everybody: any viewer's request counts, a watcher's included.
            case IdrMsg i: stream.Post(() => { stream.OnIdr(v, i.LastGood); return Task.CompletedTask; }); break;
            // Only the controlling viewer steers the shared picture: its statistics drive the rate control.
            case StatsMsg s: if (v.Controller) stream.ControllerStats(s); break;
            case SetMsg s: stream.Post(() => { stream.ApplySet(v, s); return Task.CompletedTask; }); break;
            case TextMsg t: if (v.Controller && !v.ViewOnly) stream.InputText(t.Text); break;
            case PrivacyMsg p: if (v.Controller) stream.Post(() => { if (v.IsAlive) stream.SetPrivacyNow(p.On); return Task.CompletedTask; }); break;
            case PowerMsg p: if (v.Controller) Power(p.Action); break;
        }
    }

    void Power(string? action)
    {
        if (!ctx.Settings.AllowPower) { ctx.Log.Info("host", "power action refused by the settings"); return; }
        if (Clock.MsSince(_powerAt) < 500) return;
        _powerAt = Clock.Now;
        Action? run = action switch
        {
            "lock" => ctx.Power.Lock, "sleep" => ctx.Power.Sleep, "restart" => ctx.Power.Restart, "shutdown" => ctx.Power.Shutdown,
            "taskManager" => ctx.Power.TaskManager, "desktop" => ctx.Power.ShowDesktop, _ => null,
        };
        if (run == null) return;
        ctx.Log.Info("host", "power action: " + action);
        _ = Task.Run(() => ctx.Log.Guard("host", "power action", run));
    }

    /// <summary>Runs on this connection's worker: joins the host's shared stream as controller or watcher.</summary>
    async Task StartAsync(StartMsg start)
    {
        if (_viewer != null) { ctx.Log.Warn("host", "a session already runs on this connection, start ignored"); return; }
        if (start.Role == "watch") await server.JoinWatcherAsync(this, start, _stop.Token).ConfigureAwait(false);
        else await server.StartControllerAsync(this, start, _stop.Token).ConfigureAwait(false);
    }

    /// <summary>Leaves the shared stream (if attached). The others keep running; the stream ends with its last member.</summary>
    void CloseShared()
    {
        var v = Interlocked.Exchange(ref _viewer, null);
        if (v != null) v.Stream.Leave(v);
    }

    void End(string reason)
    {
        if (_viewer == null) return;
        CloseShared();
        link.Post(new EndedMsg { Reason = reason });
    }

    void OnDisplaysChanged() => Queue(() =>
    {
        // A connection with a stream gets display messages from the stream itself; the list is for ones still idle.
        if (_viewer == null) link.Post(new DisplaysMsg { Displays = [.. ctx.Options.Displays.GetDisplays()] });
        return Task.CompletedTask;
    });

    /// <summary>Tells the viewer why, then closes. Its stream membership is left before this returns.</summary>
    public async Task EndAsync(string reason)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The membership belongs to the worker: leave there, never beside a Start that is still running.
        bool queued = Volatile.Read(ref _workerStarted) != 0 && !_stop.IsCancellationRequested
            && _work.Writer.TryWrite(() => { CloseShared(); closed.TrySetResult(); return Task.CompletedTask; });
        if (queued)
        {
            await Task.WhenAny(closed.Task, Task.Delay(5000)).ConfigureAwait(false);
            if (!closed.Task.IsCompleted)
            {
                // The worker is stuck or has stopped taking work: do not keep the caller waiting for ever.
                await Task.WhenAny(_worker, Task.Delay(1000)).ConfigureAwait(false);
                CloseShared();
            }
        }
        else
        {
            // No worker owns the membership any more (or it never started): let a last operation run out, then leave.
            await Task.WhenAny(_worker, Task.Delay(3000)).ConfigureAwait(false);
            CloseShared();
        }
        link.Post(new EndedMsg { Reason = reason });
        await link.CloseAsync(reason).ConfigureAwait(false);
    }

    /// <summary>Last resort at process exit: only what would outlive the process matters.</summary>
    public void Abort()
    {
        var v = Interlocked.Exchange(ref _viewer, null);
        v?.Stream.Dispose();
    }
}
