using System.Net;
using System.Net.Sockets;

namespace Lumio.Core;

/// <summary>One installation of Lumio: identity, trust, discovery, host and viewers. Events come on any thread.</summary>
public sealed class LumioNode : ILumioNode, ILumioNodeExtras
{
    readonly LumioNodeOptions _options;
    readonly ILog _log;
    readonly FileLog? _ownLog;
    readonly NodeContext _ctx;
    readonly SettingsStore _store;
    readonly HostServer _server;
    readonly DiscoveryService? _discovery;
    readonly object _gate = new();
    readonly List<ViewerSession> _sessions = [];
    int _started, _disposed;

    public LumioNode(LumioNodeOptions options)
    {
        _options = options;
        Directory.CreateDirectory(options.DataFolder);
        _log = options.Log ?? (_ownLog = new FileLog(Path.Combine(options.DataFolder, "logs", "lumio.log")));
        _store = new SettingsStore(options.DataFolder, _log);
        Settings = _store.Load();
        _ctx = new NodeContext
        {
            Options = options, Log = _log, Settings = Settings,
            Identity = DeviceIdentity.LoadOrCreate(options.DataFolder, _log),
            Trust = new TrustStore(options.DataFolder, _log),
            Clipboard = new ClipboardHub(options.Clipboard, _log),
            Parts = new PartIndex(options.DataFolder, _log),
            Power = options.Power ?? new WindowsPowerActions(),
            Notice = Tell,
            FileProgressed = p => _log.Guard("node", "file event", () => FileProgressed?.Invoke(p)),
            AskPairing = AskPairing,
            DevicesChanged = OnDevicesChanged,
        };
        _server = new HostServer(_ctx);
        _server.Changed += OnHostChanged;
        if (options.DiscoveryPort != 0)
        {
            _discovery = new DiscoveryService(options.DiscoveryPort, _ctx.Identity.Fingerprint, Announce, options.DiscoveryPeers, _log);
            _discovery.Changed += OnDiscovered;
        }
    }

    public string DeviceId => _ctx.Identity.DeviceId;
    public string DeviceName => _ctx.Name;
    public LumioSettings Settings { get; }
    public HostStatus Host => _server.Status;
    /// <summary>The port that is really listened on, 0 while hosting is off.</summary>
    public int ControlPort => _server.Listening ? _server.Port : 0;

    public event Action? DevicesChanged;
    public event Action? HostChanged;
    public event Action<PairingRequest>? PairingRequested;
    public event Action<FileProgress>? FileProgressed;
    public event Action<string>? Notice;

    void Tell(string text) => _log.Guard("node", "notice event", () => Notice?.Invoke(text));

    bool AskPairing(PairingRequest request)
    {
        if (PairingRequested is not { } ask) return false;
        try { ask(request); return true; }
        catch (Exception e) { _log.Error("node", "pairing question", e); return false; }
    }

    // ------------------------------------------------------------------------------------------- life

    public async Task StartAsync()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_started != 0) return;
            _started = 1;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
            _discovery?.Start();
        }
        if (Settings.HostAtStart) await _server.StartAsync().ConfigureAwait(false);
        // Dispose may have run while the listener was starting: it must not stay open after the node is gone.
        if (Volatile.Read(ref _disposed) != 0) await _server.StopAsync().ConfigureAwait(false);
    }

    public Task SetHostingAsync(bool on)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return on ? _server.StartAsync() : _server.StopAsync();
    }

    // Virtual displays and a black privacy screen would outlive the process.
    void OnProcessExit(object? sender, EventArgs e) => _server.Abort();

    void OnUnhandled(object? sender, UnhandledExceptionEventArgs e)
    {
        _log.Error("node", "the process is about to end", e.ExceptionObject as Exception);
        _server.Abort();
    }

    public async ValueTask DisposeAsync()
    {
        ViewerSession[] sessions;
        lock (_gate)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            sessions = [.. _sessions];
        }
        foreach (var s in sessions) await s.DisposeAsync().ConfigureAwait(false);
        await _server.StopAsync().ConfigureAwait(false);
        if (_discovery != null) await _discovery.DisposeAsync().ConfigureAwait(false);
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
        _ctx.Dispose();
        _ownLog?.Dispose();
    }

    public void SaveSettings()
    {
        try { _store.Save(Settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Error("node", "settings not saved", e);
            Tell("设置没有保存成功：" + e.Message);
        }
        _server.SettingsChanged();
        _discovery?.AnnounceSoon();
    }

    // ------------------------------------------------------------------------------------------- devices

    Announcement Announce() => new()
    {
        Id = DeviceId, Fp = _ctx.Identity.Fingerprint, Name = _ctx.Name, Kind = Wire.Name(_ctx.Kind), Os = _ctx.Os,
        Port = _server.Listening ? _server.Port : _options.ControlPort, Host = _server.Listening, Busy = _server.Busy,
    };

    bool _wasBusy, _wasListening;

    void OnHostChanged()
    {
        // The status changes every second during a session; only these two are part of the announcement.
        bool busy = _server.Busy, listening = _server.Listening;
        if (busy != _wasBusy || listening != _wasListening)
        {
            (_wasBusy, _wasListening) = (busy, listening);
            _discovery?.AnnounceSoon();
        }
        _log.Guard("node", "host event", () => HostChanged?.Invoke());
    }

    void OnDevicesChanged() => _log.Guard("node", "devices event", () => DevicesChanged?.Invoke());

    void OnDiscovered()
    {
        foreach (var d in _discovery!.Devices())
            _ctx.Trust.Update(d.Fingerprint, t =>
            {
                t.LastSeen = d.LastSeen;
                var address = d.Addresses.Count > 0 ? d.Addresses[0].ToString() : t.Address;
                if (t.Name == d.Name && t.Os == d.Os && t.Kind == d.Kind && t.Mac == (d.Mac ?? t.Mac) && t.Address == address && t.Port == d.Port) return false;
                (t.Name, t.Os, t.Kind, t.Mac, t.Address, t.Port) = (d.Name, d.Os, d.Kind, d.Mac ?? t.Mac, address, d.Port);
                return true;
            });
        OnDevicesChanged();
    }

    public IReadOnlyList<RemoteDevice> Devices
    {
        get
        {
            var trusted = _ctx.Trust.All().ToDictionary(t => t.Fingerprint);
            var list = new List<RemoteDevice>();
            foreach (var d in _discovery?.Devices() ?? [])
            {
                trusted.Remove(d.Fingerprint, out var t);
                list.Add(new RemoteDevice(d.Id, d.Fingerprint, string.IsNullOrWhiteSpace(t?.Alias) ? d.Name : t.Alias, d.Kind, d.Os,
                    d.Addresses.Count > 0 ? d.Addresses[0].ToString() : "", d.Port, true, d.Host, t != null, d.Mac ?? t?.Mac, d.LastSeen));
            }
            foreach (var t in trusted.Values)
                list.Add(new RemoteDevice(t.Id, t.Fingerprint, t.ShownName, t.Kind, t.Os, t.Address ?? "", t.Port, false, false, true, t.Mac, t.LastSeen));
            return [.. list.OrderByDescending(d => d.Online).ThenByDescending(d => d.Trusted).ThenBy(d => d.Name, StringComparer.CurrentCulture).ThenBy(d => d.Id)];
        }
    }

    public void Refresh() => _discovery?.Query();

    public void Forget(string deviceId)
    {
        if (_ctx.Trust.FindById(deviceId) is not { } t) return;
        _ctx.Trust.Remove(t.Fingerprint);
        _server.Revoke(t.Fingerprint);
        ViewerSession[] sessions;
        lock (_gate) sessions = [.. _sessions.Where(s => s.Device.Fingerprint == t.Fingerprint)];
        foreach (var s in sessions)
            _ = s.DisposeAsync().AsTask().ContinueWith(x => _log.Error("node", "ending a session", x.Exception), TaskContinuationOptions.OnlyOnFaulted);
        OnDevicesChanged();
    }

    public void Rename(string deviceId, string name)
    {
        if (_ctx.Trust.FindById(deviceId) is not { } t) return;
        var alias = TextRules.Clean(name, 64);
        _ctx.Trust.Update(t.Fingerprint, d => { d.Alias = alias.Length == 0 || alias == d.Name ? null : alias; return true; });
        OnDevicesChanged();
    }

    public async Task WakeAsync(string deviceId)
    {
        var device = Devices.FirstOrDefault(d => d.Id == deviceId);
        if (WakeOnLan.Parse(device?.Mac) is not { } mac) throw new InvalidOperationException("不知道这台设备的网卡地址，暂时无法唤醒");
        IPAddress.TryParse(device!.Address, out var address);
        if (await WakeOnLan.SendAsync(mac, address, _log).ConfigureAwait(false) == 0) throw new InvalidOperationException("当前没有可用的网络");
        // A computer that wakes up needs a while; asking now and then shows it as soon as it answers.
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 20 && _disposed == 0; i++)
            {
                await Task.Delay(2000).ConfigureAwait(false);
                if (_disposed != 0 || Devices.Any(d => d.Id == deviceId && d.Online)) return;
                Refresh();
            }
        });
    }

    // ------------------------------------------------------------------------------------------- connecting

    public IViewerSession Connect(string target, StreamRequest request)
        => Connect(target, request, ViewerRole.Control);

    public IViewerSession Connect(string target, StreamRequest request, ViewerRole role)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var session = new ViewerSession(_ctx, Find(target.Trim()), request, role);
            _sessions.Add(session);
            session.Finished += Remove;
            if (session.Phase == SessionPhase.Ended) Remove(session);
            return session;
        }

        void Remove(ViewerSession s) { lock (_gate) _sessions.Remove(s); }
    }

    Destination Find(string target)
    {
        var device = Devices.FirstOrDefault(d => string.Equals(d.Id, target, StringComparison.OrdinalIgnoreCase));
        if (device != null) return new Destination(device, device.Fingerprint, _ => Task.FromResult(AddressesOf(device.Fingerprint)));

        var unknown = new RemoteDevice("", "", target, DeviceKind.Pc, "", target, 0, false, false, false, null, DateTimeOffset.Now);
        return new Destination(unknown, null, ct => ResolveAsync(target, ct));
    }

    /// <summary>Asked again before every try, so a changed address is found after a reconnect.</summary>
    IReadOnlyList<IPEndPoint> AddressesOf(string fingerprint)
    {
        var list = new List<IPEndPoint>();
        if (_discovery?.Devices().FirstOrDefault(d => d.Fingerprint == fingerprint) is { Port: > 0 } seen)
            list.AddRange(seen.Addresses.Select(a => new IPEndPoint(a, seen.Port)));
        if (_ctx.Trust.Get(fingerprint) is { Address: { } last, Port: > 0 } t && IPAddress.TryParse(last, out var address)
            && !list.Any(e => e.Address.Equals(address))) list.Add(new IPEndPoint(address, t.Port));
        return list;
    }

    static async Task<IReadOnlyList<IPEndPoint>> ResolveAsync(string target, CancellationToken ct)
    {
        int port = LumioNodeOptions.DefaultControlPort;
        var host = target;
        int colon = target.LastIndexOf(':');
        if (colon > 0 && target.IndexOf(':') == colon)
        {
            if (!int.TryParse(target.AsSpan(colon + 1), out port) || port is < 1 or > 65535) throw new SessionEnd("端口不正确", false);
            host = target[..colon];
        }
        if (IPAddress.TryParse(host, out var address)) return [new IPEndPoint(address, port)];
        try
        {
            var found = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
            return [.. found.Take(4).Select(a => new IPEndPoint(a, port))];
        }
        catch (Exception e) when (e is SocketException or ArgumentException) { throw new SessionEnd("找不到这个地址", false); }
    }

    // ------------------------------------------------------------------------------------------- files

    /// <summary>
    /// Sends files, and the files inside folders, one after the other. A refused file is reported through FileProgressed
    /// and does not stop the others. Throws when the device cannot be reached or does not know us.
    /// </summary>
    public async Task SendFilesAsync(string deviceId, IReadOnlyList<string> paths, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var destination = Find(deviceId.Trim());
        if (destination.ExpectedFingerprint is not { } fingerprint || !_ctx.Trust.IsTrusted(fingerprint))
            throw new InvalidOperationException("请先与对方配对，连接一次即可");
        var files = Expand(paths);
        var ids = files.Select(_ => Guid.NewGuid().ToString("N")).ToArray();
        int next = 0, failures = 0;
        while (next < files.Count)
        {
            int before = next;
            try
            {
                var targets = await destination.Resolve(ct).ConfigureAwait(false);
                if (targets.Count == 0) throw new SessionEnd("设备不在线", false);
                await using var link = await ControlLink.ConnectAsync(targets, _ctx.Certificate, _ctx.Timings.Connect, _log, ct).ConfigureAwait(false);
                await Handshake.CheckAsync(_ctx, link, fingerprint).ConfigureAwait(false);
                var welcome = await Handshake.HelloAsync(_ctx, link, "file", ct).ConfigureAwait(false);
                if (!welcome.Trusted) throw new SessionEnd("对方已取消配对，请重新连接一次", false);
                if (welcome.Caps is { Files: false }) throw new SessionEnd("对方关闭了文件接收", false);
                link.Trusted = true;
                link.StartKeepAlive(_ctx.Timings.FileSilence);
                using var sender = new FileSender(link, _ctx.FileProgressed);
                for (; next < files.Count; next++)
                {
                    try { await sender.SendAsync(files[next], ids[next], next, files.Count, ct).ConfigureAwait(false); }
                    catch (Exception e) when (e is FileRefusedException or UnauthorizedAccessException or IOException and not LinkException)
                    {
                        _log.Warn("files", "file not sent", e);
                        Report(next, e is FileRefusedException ? e.Message : "无法读取文件：" + e.Message);
                    }
                    failures = 0;
                }
                await link.CloseAsync("done").ConfigureAwait(false);
            }
            catch (OperationCanceledException) { ReportRest("已取消"); throw; }
            catch (SessionEnd e) when (!e.Retry) { ReportRest(e.Message); throw new InvalidOperationException(e.Message, e); }
            catch (Exception e) when (e is LinkException or SessionEnd)
            {
                if (next > before) failures = 0;
                if (++failures > 3)
                {
                    const string text = "无法连接到对方，请确认对方在线并开启了远程连接";
                    ReportRest(text);
                    throw new InvalidOperationException(text, e);
                }
                _log.Info("files", $"connection lost, try {failures}: {e.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(failures * 0.5), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { ReportRest("已取消"); throw; }
            }
        }

        void Report(int i, string error) =>
            _ctx.FileProgressed(new FileProgress(ids[i], Path.GetFileName(files[i]), 0, Length(files[i]), false, true, error, null));
        void ReportRest(string error) { for (int i = next; i < files.Count; i++) Report(i, error); }
        static long Length(string path) { var f = new FileInfo(path); return f.Exists ? f.Length : 0; }
    }

    static List<string> Expand(IReadOnlyList<string> paths)
    {
        var files = new List<string>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        foreach (var p in paths)
        {
            if (Directory.Exists(p)) files.AddRange(Directory.EnumerateFiles(p, "*", options));
            else files.Add(p);
        }
        return files;
    }

    public void DisconnectViewer() => _server.DisconnectViewer();
}
