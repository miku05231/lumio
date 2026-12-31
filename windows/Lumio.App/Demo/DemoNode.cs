using System.Diagnostics;
using Lumio.App.Services;
using Lumio.Core;

namespace Lumio.App.Demo;

/// <summary>A lively stand-in for the real node: devices of every kind, pairing, sessions, files and faults.
/// It never touches the network, the registry or the real screen.</summary>
public sealed class DemoNode : ILumioNode
{
    private static readonly (string Name, DeviceKind Kind, string Os, bool Online, bool Accepts, bool Trusted, bool Mac)[] Seed =
    [
        ("工作室台式机", DeviceKind.Pc, "Windows 11", true, true, true, true),
        ("客厅笔记本", DeviceKind.Laptop, "Windows 11", true, true, true, true),
        ("小米手机", DeviceKind.Phone, "Android 15", true, true, false, false),
        ("画画的平板", DeviceKind.Tablet, "Android 14", true, true, true, false),
        ("机房主机", DeviceKind.Pc, "Windows 10", false, false, true, true),
        ("旧手机", DeviceKind.Phone, "Android 11", false, false, true, false),
    ];

    private readonly object _gate = new();
    private readonly List<RemoteDevice> _devices = [];
    private readonly Dictionary<string, string> _pairedCodes = [];
    private readonly Dictionary<int, Stack<DemoPresenter>> _presenters = [];
    private readonly bool _empty;
    private Timer? _hostTimer;
    private int _transfer;

    public DemoNode(bool empty = false)
    {
        _empty = empty;
        Settings = new LumioSettings { DeviceName = "书房电脑" };
        if (empty) return;
        for (int i = 0; i < Seed.Length; i++)
        {
            var s = Seed[i];
            _devices.Add(new($"LM-DEM{i}-{"4K7Q2M9XT5"[i..(i + 4)]}", new string((char)('a' + i), 64), s.Name, s.Kind, s.Os, $"192.168.1.{31 + i}", 47831,
                s.Online, s.Accepts, s.Trusted, s.Mac ? "02:00:00:00:00:0" + i : null, DateTimeOffset.Now.AddHours(s.Online ? 0 : -20 * (i - 3))));
        }
    }

    public string DeviceId => "LM-7K2M-9QXT";
    public string DeviceName => Settings.DeviceName;
    public LumioSettings Settings { get; }
    public IReadOnlyList<RemoteDevice> Devices { get { lock (_gate) return _devices.ToArray(); } }
    public HostStatus Host { get; private set; } = new(HostPhase.Off, null, null, null, 0, 0, 0, 0, null);

    public event Action? DevicesChanged;
    public event Action? HostChanged;
    public event Action<PairingRequest>? PairingRequested;
    public event Action<FileProgress>? FileProgressed;
    public event Action<string>? Notice;

    public void SaveSettings() { }
    public Task StartAsync() => SetHostingAsync(Settings.HostAtStart);

    public Task SetHostingAsync(bool on)
    {
        _hostTimer?.Dispose();
        Host = new(on ? HostPhase.Listening : HostPhase.Off, null, null, null, 0, 0, 0, 0, null);
        HostChanged?.Invoke();
        return Task.CompletedTask;
    }

    public void DisconnectViewer() => SetHostingAsync(true);

    public void SimulateViewer(string name)
    {
        var f = new VideoFormat(VideoCodec.Hevc, 2560, 1440, 60, 24000);
        void Tick() { Host = new(HostPhase.Active, name, f, "NVENC", 59 + Random.Shared.NextDouble(), 22 + Random.Shared.NextDouble() * 4, 0, 1.8, null); HostChanged?.Invoke(); }
        Tick();
        _hostTimer = new Timer(_ => { if (Host.Phase == HostPhase.Active) Tick(); }, null, 1000, 1000);
    }

    public void SimulateHostError() { Host = new(HostPhase.Off, null, null, null, 0, 0, 0, 0, "端口 47831 被其他程序占用，换用了新端口但仍然失败"); HostChanged?.Invoke(); }

    public Task<bool> SimulatePairing(string name = "小米手机", string code = "482 913")
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        PairingRequested?.Invoke(new(name, DeviceKind.Phone, "192.168.1.33", code.Replace(" ", ""), answer));
        return answer.Task;
    }

    public void Say(string text) => Notice?.Invoke(text);

    public void Refresh() => DevicesChanged?.Invoke();

    public static int VariantOf(DeviceKind k) => k switch { DeviceKind.Laptop => 1, DeviceKind.Phone => 2, DeviceKind.Tablet => 3, _ => 0 };

    public IViewerSession Connect(string target, StreamRequest request)
        => Connect(target, request, false);

    /// <summary>Demo counterpart of the role-carrying connect: one controller at a time, watchers may join.</summary>
    public IViewerSession Connect(string target, StreamRequest request, bool watch)
    {
        var d = Devices.FirstOrDefault(x => x.Id == target) ?? Devices.FirstOrDefault(x => x.Address == target.Split(':')[0])
            ?? new RemoteDevice("LM-NEW0-ADDR", new string('f', 64), target, DeviceKind.Pc, "Windows 11", target.Split(':')[0], 47831, !target.EndsWith(".99"), true, false, null, DateTimeOffset.Now);
        bool busy = !watch && _sessions.Any(s => s.Device.Id == d.Id && !s.IsWatching && s.Phase != SessionPhase.Ended);
        return new DemoSession(this, d, request, watch, busy);
    }

    private readonly List<DemoSession> _sessions = [];

    internal int ViewersOf(string deviceId) { lock (_sessions) return _sessions.Count(s => s.Device.Id == deviceId && s.Phase != SessionPhase.Ended); }
    internal void Add(DemoSession s) { lock (_sessions) _sessions.Add(s); }
    internal void Retire(DemoSession s) { lock (_sessions) _sessions.Remove(s); }

    /// <summary>The demo picture keeps its D3D device and swap chain warm between sessions of one device kind.</summary>
    internal DemoPresenter LeasePresenter(int variant)
    {
        lock (_gate)
        {
            if (_presenters.TryGetValue(variant, out var idle) && idle.Count > 0) return idle.Pop();
        }
        return new DemoPresenter(variant);
    }

    internal void ReturnPresenter(int variant, DemoPresenter presenter)
    {
        presenter.Park();
        lock (_gate)
        {
            if (!_presenters.TryGetValue(variant, out var idle)) _presenters[variant] = idle = new();
            idle.Push(presenter);
        }
    }

    internal void Trust(string id) { Change(id, d => d with { Trusted = true }); }

    private void Change(string id, Func<RemoteDevice, RemoteDevice> how)
    {
        lock (_gate) { int i = _devices.FindIndex(d => d.Id == id); if (i >= 0) _devices[i] = how(_devices[i]); }
        DevicesChanged?.Invoke();
    }

    public async Task SendFilesAsync(string deviceId, IReadOnlyList<string> paths, CancellationToken ct)
    {
        foreach (var path in paths)
        {
            long size = File.Exists(path) ? Math.Max(1, new FileInfo(path).Length) : 48_300_000;
            string id = "demo-" + Interlocked.Increment(ref _transfer), name = Path.GetFileName(path);
            bool fails = name.Contains("失败");
            double done = 0;
            while (done < size)
            {
                FileProgressed?.Invoke(new(id, name, (long)done, size, false, false, null, null));
                try { await Task.Delay(120, ct); }
                catch (OperationCanceledException) { FileProgressed?.Invoke(new(id, name, (long)done, size, false, true, "已取消", null)); throw; }
                done += size / 45.0 * (0.6 + Random.Shared.NextDouble());
                if (fails && done > size * 0.4)
                {
                    FileProgressed?.Invoke(new(id, name, (long)done, size, false, true, "对方的磁盘空间不足", null));
                    throw new IOException("对方的磁盘空间不足");
                }
            }
            FileProgressed?.Invoke(new(id, name, size, size, false, true, null, path));
        }
    }

    public void SimulateTransfer(string id, string name, double part, long size, bool incoming, string? error = null, string? path = null) =>
        FileProgressed?.Invoke(new(id, name, (long)(size * part), size, incoming, part >= 1 || error != null, error, path));

    public async Task WakeAsync(string deviceId)
    {
        await Task.Delay(3000);
        Change(deviceId, d => d with { Online = true, AcceptsSessions = true, LastSeen = DateTimeOffset.Now });
    }

    public void Forget(string deviceId) { lock (_gate) _devices.RemoveAll(d => d.Id == deviceId); DevicesChanged?.Invoke(); }
    public void Rename(string deviceId, string name) => Change(deviceId, d => d with { Name = name });

    /// <summary>Pictures of earlier sessions, so that the cards have something to show.</summary>
    public static IEnumerable<(string Id, Func<byte[]> Png)> Pictures(DemoNode node)
    {
        if (node._empty) yield break;
        foreach (var d in node.Devices)
        {
            if (d.Name is "小米手机") continue; // never connected: shows the idle screen
            yield return (d.Id, () => Picture(VariantOf(d.Kind), d.Online ? 24 : 60).Png);
        }
    }

    internal static (byte[] Bgra, int W, int H, byte[] Png) Picture(int variant, float time)
    {
        using var scene = new SynthScene(variant);
        double k = Math.Min(1, 960.0 / Math.Max(scene.Width, scene.Height));
        int w = (int)(scene.Width * k), h = (int)(scene.Height * k);
        var px = scene.Still(w, h, time);
        return (px, w, h, Png.Encode(px, w, h, w * 4));
    }

    public ValueTask DisposeAsync()
    {
        _hostTimer?.Dispose();
        List<DemoPresenter> idle;
        lock (_gate)
        {
            idle = _presenters.Values.SelectMany(s => s).ToList();
            _presenters.Clear();
        }
        foreach (var presenter in idle) presenter.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class DemoSession : IViewerSession, ISessionExtras
{
    public const string BusyReason = "对方正在被别人使用，暂时只能观看。";
    private readonly DemoNode _node;
    private readonly IVideoPresenter _picture;
    private readonly int _variant;
    private readonly DemoPresenter _presenter;
    private readonly DemoSink _sink = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly StreamRequest _request;
    private readonly Random _random = new(7);
    private readonly bool _watch, _busy;
    private bool _viewOnly, _muteHost, _lockOnEnd;
    private bool _returned;
    private int _fps, _kbps;
    private string _display = "d1";
    private long _recovered;

    public DemoSession(DemoNode node, RemoteDevice device, StreamRequest request, bool watch = false, bool busy = false)
    {
        (_node, Device, _request) = (node, device, request);
        (_watch, _busy) = (watch, busy);
        (_fps, _kbps) = (request.Fps, request.BitrateKbps);
        node.Add(this);
        _variant = DemoNode.VariantOf(device.Kind);
        _presenter = node.LeasePresenter(_variant);
        _picture = _presenter;
        bool phone = device.Kind is DeviceKind.Phone or DeviceKind.Tablet;
        Caps = new(true, true, !phone, true, true, !phone, !phone, !phone, true);
        Displays = phone
            ? [new("d1", "屏幕", _picture.VideoWidth, _picture.VideoHeight, 120, true, false)]
            : [new("d1", "DELL U2723QE", 2560, 1440, 60, true, false), new("d2", "LG 27GP850", 2560, 1440, 144, false, false), new("d3", "竖屏", 1080, 1920, 60, false, false)];
        RunAsync().Watch("demo session");
    }

    public RemoteDevice Device { get; private set; }
    public SessionPhase Phase { get; private set; } = SessionPhase.Connecting;
    public string? PairingCode { get; private set; }
    public string? EndReason { get; private set; }
    public IVideoPresenter Presenter => _picture;
    public IAudioSink Audio => _sink;
    public IReadOnlyList<DisplayInfo> Displays { get; }
    public RemoteCaps Caps { get; internal set; }
    public VideoFormat? Format { get; private set; }

    public bool IsWatching => _watch;
    public int ViewerCount => _node.ViewersOf(Device.Id);
    public bool ViewOnly => _viewOnly;
    public bool MuteHost => _muteHost;
    public bool LockOnEnd => _lockOnEnd;
    private bool AcceptsInput => !_watch && !_viewOnly;

    public void SetViewOnly(bool on) { _viewOnly = on; Input?.Invoke($"viewonly {on}"); Changed?.Invoke(); }
    public void SetMuteHost(bool on) { _muteHost = on; Input?.Invoke($"mutehost {on}"); Changed?.Invoke(); }
    public void SetLockOnEnd(bool on) { _lockOnEnd = on; Input?.Invoke($"lockonend {on}"); Changed?.Invoke(); }

    public event Action? Changed;
    public event Action<SessionStats>? StatsUpdated;
    public event Action<CursorShape>? CursorChanged;
    public event Action<string>? Notice;
    public event Action<int, ushort, ushort>? Rumble { add { } remove { } }

    /// <summary>What reached the session, for tests.</summary>
    public static event Action<string>? Input;

    private void Set(SessionPhase p) { Phase = p; Changed?.Invoke(); }

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        await Task.Delay(500, ct);
        if (!Device.Online) { await Task.Delay(1200, ct); End("设备没有响应。请确认它已开机，并和这台电脑在同一个网络。"); return; }
        if (_busy) { await Task.Delay(240, ct); End(BusyReason); return; }
        if (!Device.Trusted)
        {
            PairingCode = "482913";
            Set(SessionPhase.Pairing);
            await Task.Delay(4200, ct);
            PairingCode = null;
            Device = Device with { Trusted = true };
            _node.Trust(Device.Id);
        }
        Set(SessionPhase.Starting);
        await Task.Delay(260, ct);
        ct.ThrowIfCancellationRequested();
        Format = new(_request.Codecs.Count > 0 ? _request.Codecs[0] : VideoCodec.Hevc, _picture.VideoWidth, _picture.VideoHeight, _fps, _kbps == 0 ? 28000 : _kbps);
        _picture.Configure(Format);
        _presenter.Play(true);
        Set(SessionPhase.Streaming);
        CursorChanged?.Invoke(new(true, 0, 0, 0, 0, 0, null));
        while (true)
        {
            await Task.Delay(1000, ct);
            if (Phase == SessionPhase.Streaming) StatsUpdated?.Invoke(Sample());
        }
    }

    /// <summary>Makes the numbers bad, for the advice.</summary>
    internal Func<SessionStats, SessionStats>? Trouble { get; set; }

    public SessionStats Sample() => Trouble is { } t ? t(Usual()) : Usual();

    private SessionStats Usual()
    {
        double J(double v) => v * (0.85 + 0.3 * _random.NextDouble());
        double host = J(4.6), net = J(1.7), dec = J(2.0), ren = J(3.8);
        if (_random.Next(6) == 0) _recovered++;
        return new(_fps - _random.NextDouble() * 0.6, Format!.BitrateKbps / 1000.0 * (0.8 + 0.2 * _random.NextDouble()), net * 2, host, net, dec, ren, host + net + dec + ren, 0, _recovered, Format, "D3D11VA");
    }

    public void Drop() { _presenter?.Play(false); Set(SessionPhase.Reconnecting); }
    public void Resume() { _presenter?.Play(true); Set(SessionPhase.Streaming); }
    public void End(string reason) { if (Phase == SessionPhase.Ended) return; EndReason = reason; _presenter?.Play(false); Set(SessionPhase.Ended); }
    public void Say(string text) => Notice?.Invoke(text);

    public void PointerAbsolute(double u, double v) { if (AcceptsInput) Input?.Invoke($"abs {u:0.000} {v:0.000}"); }
    public void PointerRelative(int dx, int dy) { if (AcceptsInput) Input?.Invoke($"rel {dx} {dy}"); }
    public void Button(int button, bool down, double u = -1, double v = -1) { if (!AcceptsInput) return; if (down && u >= 0) _presenter?.Tap(u, v); Input?.Invoke($"button {button} {down} {u:0.000} {v:0.000}"); }
    public void Wheel(int vertical, int horizontal) { if (AcceptsInput) Input?.Invoke($"wheel {vertical} {horizontal}"); }
    public void Key(ushort virtualKey, ushort scanCode, bool down) { if (AcceptsInput) Input?.Invoke($"key {virtualKey:X2} {scanCode:X4} {down}"); }
    public void Gamepad(int pad, in PadState state) { if (AcceptsInput) Input?.Invoke($"pad {pad} {state.Buttons:X4}"); }
    public void SystemAction(byte action) { if (AcceptsInput) Input?.Invoke($"system {action}"); }
    public void ReleaseAll() { if (AcceptsInput) Input?.Invoke("release"); }
    public void SendText(string text) { if (AcceptsInput) Input?.Invoke("text " + text); }
    public void SetBitrate(int kbps) { if (!AcceptsInput) return; _kbps = kbps; if (Format != null) { Format = Format with { BitrateKbps = kbps == 0 ? 28000 : kbps }; Changed?.Invoke(); } }
    public void SetFps(int fps) { if (!AcceptsInput) return; _fps = fps; if (Format != null) { Format = Format with { Fps = fps }; _picture.Configure(Format); Changed?.Invoke(); } }
    public void SetAudio(bool on) => Input?.Invoke($"audio {on}");
    public void SelectDisplay(string id) { if (!AcceptsInput) return; _display = id; Input?.Invoke("display " + id); Changed?.Invoke(); }
    public void Power(string action) { if (AcceptsInput) Input?.Invoke("power " + action); }
    public void SetPrivacy(bool on) { if (AcceptsInput) { Input?.Invoke($"privacy {on}"); HostPrivacy.Set(on); } }

    public ValueTask DisposeAsync()
    {
        if (_returned) return ValueTask.CompletedTask;
        _returned = true;
        _stop.Cancel();
        _node.Retire(this);
        _node.ReturnPresenter(_variant, _presenter);
        return ValueTask.CompletedTask;
    }

    private sealed class DemoSink : IAudioSink
    {
        public bool Muted { get; set; }
        public double Volume { get; set; } = 1;
        public double BufferMs => 32;
        public void Submit(uint sequence, ReadOnlySpan<byte> opus) { }
        public void Dispose() { }
    }
}
