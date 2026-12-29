using System.Net;
using System.Net.Sockets;

namespace Lumio.Core;

/// <summary>
/// Listens for viewers. Nothing is captured, encoded or injected until a trusted one starts a stream.
/// One stream is shared by its viewers: one controlling viewer and up to three watching viewers.
/// </summary>
sealed class HostServer(NodeContext ctx)
{
    const int MaxConnections = 32, MaxPerAddress = 8, MaxTransfers = 4, MaxWatchers = 3;

    readonly object _gate = new();
    readonly List<HostConnection> _connections = [];
    readonly Dictionary<IPAddress, int> _perAddress = [];
    readonly SemaphoreSlim _lifecycle = new(1, 1);
    // One membership change at a time: the controller opening a stream, a watcher joining or a takeover.
    readonly SemaphoreSlim _membership = new(1, 1);
    TcpListener? _listener;
    CancellationTokenSource _stop = new();
    Task _accepting = Task.CompletedTask;
    int _open, _transfers;
    HostStream? _stream;
    HostConnection? _opening;

    public PairingGate Pairing { get; } = new(ctx.Timings.PairingBlock);
    public int Port { get; private set; }
    public bool Listening => _listener != null;
    public bool Busy { get { lock (_gate) return _stream != null || _opening != null; } }
    public string? LastError { get; set; }
    public event Action? Changed;

    public HostStatus Status
    {
        get
        {
            HostStream? s;
            HostConnection? opening;
            lock (_gate) { s = _stream; opening = _opening; if (_listener == null) return new HostStatus(HostPhase.Off, null, null, null, 0, 0, 0, 0, LastError); }
            if (s != null)
            {
                var status = s.Status();
                // While the stream is still being prepared it has no member yet; the host is already Active for that viewer.
                if (status.ViewerName == null && opening != null)
                    return new HostStatus(HostPhase.Active, opening.PeerName, null, null, 0, 0, 0, opening.Link.RttMs, null);
                return status;
            }
            if (opening != null) return new HostStatus(HostPhase.Active, opening.PeerName, null, null, 0, 0, 0, opening.Link.RttMs, null);
            return new HostStatus(HostPhase.Listening, null, null, null, 0, 0, 0, 0, LastError);
        }
    }

    public void RaiseChanged() => ctx.Log.Guard("host", "status event", () => Changed?.Invoke());

    // ------------------------------------------------------------------------------------------- listening

    public async Task StartAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_listener != null) return;
            _stop = new CancellationTokenSource();
            _listener = Listen(ctx.Options.ControlPort);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            LastError = null;
            _accepting = Task.Run(() => AcceptAsync(_listener, _stop.Token));
            ctx.Log.Info("host", "listening on port " + Port);
        }
        catch (SocketException e)
        {
            LastError = "无法开始监听：" + e.Message;
            ctx.Log.Error("host", "cannot listen", e);
        }
        finally { _lifecycle.Release(); }
        RaiseChanged();
    }

    TcpListener Listen(int port)
    {
        try { return Open(port); }
        catch (SocketException e) when (port != 0 && e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            ctx.Log.Warn("host", $"port {port} is busy, taking a free one");
            return Open(0);
        }
    }

    TcpListener Open(int port)
    {
        var l = new TcpListener(ctx.Options.ListenAddress ?? IPAddress.Any, port) { ExclusiveAddressUse = true };
        try { l.Start(16); return l; }
        catch { l.Dispose(); throw; }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_listener == null) return;
            _stop.Cancel();
            _listener.Dispose();
            _listener = null;
            await _accepting.ConfigureAwait(false);
            HostConnection[] all;
            lock (_gate) all = [.. _connections];
            await Task.WhenAll(all.Select(c => c.EndAsync("对方关闭了远程连接"))).ConfigureAwait(false);
            for (int i = 0; i < 200 && Volatile.Read(ref _open) > 0; i++) await Task.Delay(10).ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
        RaiseChanged();
    }

    async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (Exception e) when (ct.IsCancellationRequested && e is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
            catch (SocketException e)
            {
                ctx.Log.Warn("host", "accept: " + e.SocketErrorCode);
                await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
                continue;
            }
            _ = ServeAsync(tcp, ct);
        }
    }

    async Task ServeAsync(TcpClient tcp, CancellationToken ct)
    {
        await Task.Yield();
        IPAddress address;
        try { address = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address; }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { tcp.Dispose(); return; }
        if (!Enter(address)) { tcp.Dispose(); return; }
        HostConnection? connection = null;
        try
        {
            await using var link = await ControlLink.AcceptAsync(tcp, ctx.Certificate, ctx.Log, ct).ConfigureAwait(false);
            connection = new HostConnection(ctx, this, link);
            lock (_gate) _connections.Add(connection);
            if (ct.IsCancellationRequested) return;
            await connection.RunAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is LinkException or OperationCanceledException or IOException) { ctx.Log.Info("host", "connection refused: " + e.Message); }
        catch (Exception e) { ctx.Log.Error("host", "connection failed", e); }
        finally
        {
            if (connection != null) lock (_gate) _connections.Remove(connection);
            Leave(address);
        }
    }

    bool Enter(IPAddress address)
    {
        lock (_gate)
        {
            _perAddress.TryGetValue(address, out int here);
            if (_open >= MaxConnections || here >= MaxPerAddress) return false;
            _open++;
            _perAddress[address] = here + 1;
            return true;
        }
    }

    void Leave(IPAddress address)
    {
        lock (_gate)
        {
            _open--;
            if (--_perAddress[address] == 0) _perAddress.Remove(address);
        }
    }

    public bool TryEnterTransfer() { lock (_gate) { if (_transfers >= MaxTransfers) return false; _transfers++; return true; } }
    public void LeaveTransfer() { lock (_gate) _transfers--; }

    // ------------------------------------------------------------------------------------------- membership

    static StreamException BusyError(string name) =>
        new("busy", $"对方正在被“{name}”使用，请稍后再试；只想观看时，请以观看方式加入");

    /// <summary>
    /// A controlling viewer asks for a stream. Without one a stream is created (and its display and encoder are prepared);
    /// with a stream whose controller is still there another device is refused with busy; the same device's old connection
    /// makes room; watchers left without a controller get a new one on the stream they already have.
    /// </summary>
    public async Task StartControllerAsync(HostConnection connection, StartMsg start, CancellationToken ct)
    {
        await _membership.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                HostStream? stream;
                HostViewer? controller;
                lock (_gate) { stream = _stream; controller = stream?.Controller; }
                if (stream == null) break;
                if (stream.Closed)
                {
                    // The last member left and the stream is being let go; wait for it to be unregistered.
                    await Task.Delay(1, ct).ConfigureAwait(false);
                    continue;
                }
                if (controller != null)
                {
                    if (controller.Connection.Fingerprint != connection.Fingerprint) throw BusyError(controller.Connection.PeerName);
                    ctx.Log.Info("host", "viewer came back, the old connection makes room");
                    await controller.Connection.EndAsync("连接已由同一设备的新连接接替").ConfigureAwait(false);
                    continue;
                }
                // No controller, watchers still on: the new controlling viewer takes the running stream over.
                var joined = stream.CreateViewer(connection, start, controller: true);
                if (!stream.TryAdd(joined, true))
                {
                    joined.Dispose();
                    throw BusyError(stream.FirstMemberName ?? "其他人");
                }
                connection.Attach(joined);
                stream.RefreshInputEnabled();
                stream.RefreshAudio();
                joined.Start();
                ctx.Log.Info("host", "now controlled by " + connection.PeerName + $" ({stream.Count} viewers)");
                RaiseChanged();
                return;
            }

            ct.ThrowIfCancellationRequested();
            var created = new HostStream(this, ctx, start);
            created.StatusChanged += RaiseChanged;
            lock (_gate) { _opening = connection; _stream = created; }
            RaiseChanged();
            try
            {
                await created.OpenSharedAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var viewer = created.CreateViewer(connection, start, controller: true);
                if (!created.TryAdd(viewer, true)) { viewer.Dispose(); throw BusyError("其他人"); }
                connection.Attach(viewer);
                created.RefreshAudio();
                viewer.Start();
                lock (_gate) if (ReferenceEquals(_opening, connection)) _opening = null;
                ctx.Log.Info("host", "controller joined: " + connection.PeerName);
                RaiseChanged();
            }
            catch
            {
                lock (_gate) { if (ReferenceEquals(_stream, created)) _stream = null; if (ReferenceEquals(_opening, connection)) _opening = null; }
                created.StatusChanged -= RaiseChanged;
                created.Dispose();
                RaiseChanged();
                throw;
            }
        }
        finally { _membership.Release(); }
    }

    /// <summary>A watching viewer joins the running stream of the host. It never gets the controller's rights.</summary>
    public async Task JoinWatcherAsync(HostConnection connection, StartMsg start, CancellationToken ct)
    {
        await _membership.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                HostStream? stream;
                lock (_gate) stream = _stream;
                if (stream == null || stream.Closed || stream.Count == 0)
                    throw new StreamException("idle", "对方现在没有在共享画面");
                var existing = Array.Find(stream.Members(), v => v.Connection.Fingerprint == connection.Fingerprint);
                if (existing != null)
                {
                    ctx.Log.Info("host", "viewer came back, the old connection makes room");
                    await existing.Connection.EndAsync("连接已由同一设备的新连接接替").ConfigureAwait(false);
                    continue;
                }
                if (stream.WatcherCount >= MaxWatchers)
                    throw new StreamException("busy", "观看人数已满：一台电脑最多再让三位观看者同时观看");
                var viewer = stream.CreateViewer(connection, start, controller: false);
                if (!stream.TryAdd(viewer, false)) { viewer.Dispose(); throw new StreamException("idle", "对方现在没有在共享画面"); }
                connection.Attach(viewer);
                stream.RefreshAudio();
                viewer.Start();
                ctx.Log.Info("host", $"watcher joined: {connection.PeerName} ({stream.Count} viewers)");
                RaiseChanged();
                return;
            }
        }
        finally { _membership.Release(); }
    }

    /// <summary>The last member of a stream has gone: it is no longer the active stream of the host.</summary>
    internal void OnStreamDisposed(HostStream stream)
    {
        lock (_gate) if (ReferenceEquals(_stream, stream)) _stream = null;
        RaiseChanged();
    }

    /// <summary>An operation of the shared stream failed: every viewer of it is told why and leaves; the stream is disposed.</summary>
    public void FailStream(HostStream stream, StreamException e)
    {
        ctx.Log.Warn("host", $"stream failed: {e.Code}", e.InnerException ?? e);
        LastError = e.Message;
        foreach (var v in stream.Members()) v.Connection.NotifyFailure(e);
    }

    public void DisconnectViewer()
    {
        HostStream? s;
        lock (_gate) s = _stream;
        if (s == null) return;
        foreach (var v in s.Members()) Run(v.Connection.EndAsync("对方断开了连接"));
    }

    /// <summary>Ends everything that runs with a device that is no longer trusted.</summary>
    public void Revoke(string fingerprint)
    {
        HostConnection[] all;
        lock (_gate) all = [.. _connections.Where(c => c.Fingerprint == fingerprint)];
        foreach (var c in all) Run(c.EndAsync("对方取消了配对"));
    }

    void Run(Task t) => t.ContinueWith(x => ctx.Log.Error("host", "ending a session", x.Exception), TaskContinuationOptions.OnlyOnFaulted);

    public void SettingsChanged()
    {
        HostStream? s;
        lock (_gate) s = _stream;
        s?.SettingsChanged();
    }

    public void Abort()
    {
        HostStream? s;
        lock (_gate) { s = _stream; _stream = null; }
        ctx.Log.Guard("host", "release at exit", () => s?.Dispose());
    }
}
