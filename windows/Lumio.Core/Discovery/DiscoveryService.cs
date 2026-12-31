using System.Net;
using System.Net.Sockets;

namespace Lumio.Core;

sealed class Announcement
{
    public string? M { get; set; } = "lumio";
    public int V { get; set; } = 1;
    public string? T { get; set; }
    public string? Id { get; set; }
    public string? Fp { get; set; }
    public string? Name { get; set; }
    public string? Kind { get; set; }
    public int Port { get; set; }
    public bool Host { get; set; }
    public string? Mac { get; set; }
    public string? Os { get; set; }
    public bool Busy { get; set; }
}

sealed record SeenDevice(string Id, string Fingerprint, string Name, DeviceKind Kind, string Os, int Port, bool Host, bool Busy,
    string? Mac, IReadOnlyList<IPAddress> Addresses, DateTimeOffset LastSeen);

/// <summary>
/// Announces this device and collects others (PROTOCOL.md 2). One socket per interface address, because a single
/// socket lets the routing table send every broadcast into a VPN adapter.
/// </summary>
sealed class DiscoveryService : IAsyncDisposable
{
    const int MaxDatagram = 1200, MaxDevices = 256, MaxAddresses = 4;
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    static readonly long OfflineTicks = Clock.FromMs(10_000);

    sealed class Endpoint(NetInterface net, Socket socket) { public readonly NetInterface Net = net; public readonly Socket Socket = socket; }

    sealed class Entry
    {
        public required Announcement Last;
        public readonly Dictionary<IPAddress, long> Addresses = [];
        public long Seen;
        public DateTimeOffset SeenAt;
    }

    readonly int _port;
    readonly string _ownFingerprint;
    readonly Func<Announcement> _self;
    readonly IReadOnlyList<IPEndPoint> _extraPeers;
    readonly ILog _log;
    readonly LogThrottle _faults;
    readonly object _gate = new();
    readonly List<Endpoint> _endpoints = [];
    readonly Dictionary<string, Entry> _devices = new(StringComparer.Ordinal);
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _announceNow = new(0, 1);
    Task _loop = Task.CompletedTask;
    long _replyWindow;
    int _replies;

    public event Action? Changed;

    /// <param name="self">Creates the current announcement; type and mac are filled in here.</param>
    /// <param name="extraPeers">Additional targets for every broadcast, used by tests on one machine.</param>
    public DiscoveryService(int port, string ownFingerprint, Func<Announcement> self, IReadOnlyList<IPEndPoint> extraPeers, ILog log)
    {
        _port = port;
        _ownFingerprint = ownFingerprint;
        _self = self;
        _extraPeers = extraPeers;
        _log = log;
        _faults = new LogThrottle(log, "discovery");
    }

    public void Start()
    {
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        _loop = Task.Run(LoopAsync);
    }

    void OnNetworkChanged(object? sender, EventArgs e) => AnnounceSoon();

    /// <summary>Something in the announcement changed.</summary>
    public void AnnounceSoon()
    {
        lock (_announceNow)
            if (!_stop.IsCancellationRequested && _announceNow.CurrentCount == 0) _announceNow.Release();
    }

    public void Query() => Broadcast("who");

    public List<SeenDevice> Devices()
    {
        lock (_gate)
        {
            long now = Clock.Now;
            var list = new List<SeenDevice>(_devices.Count);
            foreach (var (fp, e) in _devices)
            {
                if (now - e.Seen > OfflineTicks) continue;
                var addresses = e.Addresses.Where(a => now - a.Value <= OfflineTicks).Select(a => a.Key).OrderBy(NetworkMap.Rank).ToList();
                list.Add(new SeenDevice(e.Last.Id!, fp, e.Last.Name!, Wire.Kind(e.Last.Kind), e.Last.Os!, e.Last.Port, e.Last.Host, e.Last.Busy,
                    e.Last.Mac, addresses, e.SeenAt));
            }
            return list;
        }
    }

    async Task LoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                RefreshSockets();
                Broadcast("here");
                if (_firstRound) { _firstRound = false; Broadcast("who"); }
                RemoveOld();
                await _announceNow.WaitAsync(Interval, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* stopped */ }
        catch (Exception e) { _log.Error("discovery", "stopped", e); }
    }
    bool _firstRound = true;

    void RefreshSockets()
    {
        var wanted = NetworkMap.Interfaces();
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            for (int i = _endpoints.Count - 1; i >= 0; i--)
                if (!wanted.Any(w => w.Equals(_endpoints[i].Net)))
                {
                    _log.Info("discovery", "interface gone: " + _endpoints[i].Net.Name);
                    _endpoints[i].Socket.Dispose();
                    _endpoints.RemoveAt(i);
                }
            foreach (var net in wanted)
            {
                if (_endpoints.Any(e => e.Net.Equals(net))) continue;
                try
                {
                    var endpoint = new Endpoint(net, Open(net));
                    _endpoints.Add(endpoint);
                    _ = ReceiveAsync(endpoint);
                    _log.Info("discovery", $"listening on {net.Name}{(net.Virtual ? " (virtual)" : "")}");
                }
                catch (SocketException e) { _faults.Warn($"interface {net.Name} not usable: {e.SocketErrorCode}"); }
            }
        }
    }

    Socket Open(NetInterface net)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            s.EnableBroadcast = true;
            s.ReceiveBufferSize = 256 << 10;
            SocketTuning.IgnorePortUnreachable(s);
            const int IP_UNICAST_IF = 31;
            s.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IP_UNICAST_IF, IPAddress.HostToNetworkOrder(net.Index));
            s.Bind(new IPEndPoint(net.Address, _port));
            return s;
        }
        catch { s.Dispose(); throw; }
    }

    async Task ReceiveAsync(Endpoint endpoint)
    {
        var buffer = new byte[2048];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var r = await endpoint.Socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _stop.Token).ConfigureAwait(false);
                if (r.ReceivedBytes <= MaxDatagram) Handle(endpoint, buffer.AsSpan(0, r.ReceivedBytes), (IPEndPoint)r.RemoteEndPoint);
            }
            catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException) { return; }
            catch (SocketException e)
            {
                if (e.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted) return;
                _faults.Warn("receive: " + e.SocketErrorCode);
                if (e.SocketErrorCode != SocketError.MessageSize)
                    try { await Task.Delay(200, _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
            }
            catch (Exception e) { _faults.Warn("datagram ignored", e); }
        }
    }

    void Handle(Endpoint endpoint, ReadOnlySpan<byte> data, IPEndPoint from)
    {
        if (Wire.ReadAnnouncement(data) is not { M: "lumio" } a) return;
        if (a.T == "who" && string.IsNullOrEmpty(a.Fp))
        {
            // The phone asks without saying who it is. The answer holds nothing that is not announced every few seconds anyway.
            if (MayReply()) SendTo(endpoint, Build("here", endpoint.Net), from);
            return;
        }
        if (DeviceIds.ParseFingerprint(a.Fp) is not { } raw || a.Fp == _ownFingerprint) return;
        // The id must follow from the fingerprint, so nobody can sit on the id of another device.
        if (a.Id != DeviceIds.FromFingerprint(raw)) return;
        switch (a.T)
        {
            case "who":
                if (Learn(a, from.Address)) Changed?.Invoke();
                if (MayReply()) SendTo(endpoint, Build("here", endpoint.Net), from);
                break;
            case "here":
                if (Learn(a, from.Address)) Changed?.Invoke();
                break;
            case "bye":
                bool removed;
                lock (_gate) removed = _devices.TryGetValue(a.Fp!, out var e) && e.Addresses.ContainsKey(from.Address) && _devices.Remove(a.Fp!);
                if (removed) Changed?.Invoke();
                break;
        }
    }

    bool MayReply()
    {
        lock (_gate)
        {
            long second = Clock.Now / Clock.Frequency;
            if (second != _replyWindow) { _replyWindow = second; _replies = 0; }
            return _replies++ < 40;
        }
    }

    /// <summary>Returns true when something that the user can see changed.</summary>
    bool Learn(Announcement a, IPAddress from)
    {
        a.Name = TextRules.Clean(a.Name, 64, a.Id!);
        a.Os = TextRules.Clean(a.Os, 64);
        a.Mac = WakeOnLan.Parse(a.Mac) != null ? a.Mac!.ToLowerInvariant() : null;
        if (a.Port is < 1 or > 65535) { a.Port = 0; a.Host = false; }
        lock (_gate)
        {
            long now = Clock.Now;
            if (!_devices.TryGetValue(a.Fp!, out var e))
            {
                if (_devices.Count >= MaxDevices) return false;
                _devices[a.Fp!] = e = new Entry { Last = a };
                e.Seen = 0;
            }
            var old = e.Last;
            bool changed = e.Seen == 0 || now - e.Seen > OfflineTicks || old.Name != a.Name || old.Host != a.Host || old.Port != a.Port
                || old.Busy != a.Busy || old.Kind != a.Kind || old.Os != a.Os || !e.Addresses.ContainsKey(from);
            // Only the physical adapter's address wakes the machine; other adapters announce theirs too.
            if (old.Mac != null && (a.Mac == null || NetworkMap.Rank(from) > 0)) a.Mac = old.Mac;
            e.Last = a;
            e.Seen = now;
            e.SeenAt = DateTimeOffset.Now;
            e.Addresses[from] = now;
            if (e.Addresses.Count > MaxAddresses) e.Addresses.Remove(e.Addresses.MinBy(p => p.Value).Key);
            return changed;
        }
    }

    void RemoveOld()
    {
        bool removed = false;
        lock (_gate)
            foreach (var (fp, e) in _devices.ToArray())
                if (Clock.Now - e.Seen > OfflineTicks) removed |= _devices.Remove(fp);
        if (removed) Changed?.Invoke();
    }

    byte[] Build(string type, NetInterface net)
    {
        var a = _self();
        a.T = type;
        a.Mac = net.Mac;
        return Wire.Write(a);
    }

    void Broadcast(string type)
    {
        Endpoint[] all;
        lock (_gate) all = [.. _endpoints];
        foreach (var e in all)
        {
            var data = Build(type, e.Net);
            if (e.Net.Loopback)
            {
                foreach (var peer in _extraPeers) SendTo(e, data, peer);
                continue;
            }
            SendTo(e, data, new IPEndPoint(IPAddress.Broadcast, _port));
            if (!e.Net.Broadcast.Equals(IPAddress.Broadcast) && !e.Net.Broadcast.Equals(e.Net.Address))
                SendTo(e, data, new IPEndPoint(e.Net.Broadcast, _port));
        }
    }

    void SendTo(Endpoint endpoint, byte[] data, IPEndPoint target)
    {
        try { endpoint.Socket.SendTo(data, target); }
        catch (ObjectDisposedException) { /* the interface has just gone away */ }
        catch (SocketException e)
        {
            // Point-to-point adapters refuse broadcasts; that is their nature, not a fault.
            if (!endpoint.Net.Virtual) _faults.Warn($"send on {endpoint.Net.Name}: {e.SocketErrorCode}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        if (_stop.IsCancellationRequested) return;
        Broadcast("bye");
        _stop.Cancel();
        await _loop.ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var e in _endpoints) e.Socket.Dispose();
            _endpoints.Clear();
        }
    }
}
