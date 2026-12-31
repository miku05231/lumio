using Lumio.App.Controls;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Session;
using Lumio.App.Theme;
using Lumio.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Lumio.App;

public partial class App : Application
{
    private readonly string _folder;
    private Hub? _hub;
    private MainWindow? _main;
    private Tray? _tray;
    private CornerWindow? _badge;
    private LiveBadge? _badgeView;
    private CornerWindow? _pairing;
    private readonly BadgeRule _badgeRule = new();
    private DispatcherTimer? _badgeTimer;
    private bool _quitting;

    public App() : this(Path.GetTempPath()) { }

    public App(string folder)
    {
        _folder = folder;
        InitializeComponent();
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        // The page that failed may be broken, but a running session of the user must not die with it.
        UnhandledException += (_, e) => { Log.Error("ui", e.Exception); e.Handled = !Program.Options.Detached; if (Program.Options.Detached) Environment.ExitCode = 3; };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var o = Program.Options;
        if (o.Contrast) Look.UseContrastEverywhere();
        var parts = AppComposition.Create(o);
        _hub = new Hub(parts, _folder, DispatcherQueue.GetForCurrentThread());
        // Demo devices have been "used before": give them the last picture so cards and captures have something to show.
        if (parts.Node is Lumio.App.Demo.DemoNode seed)
            foreach (var (id, png) in Lumio.App.Demo.DemoNode.Pictures(seed))
                if (_hub.Screens.Find(id) == null) _hub.Screens.Put(id, png());
        if (o.Theme is "light" or "dark") _hub.Settings.Theme = o.Theme;
        if (o.ReduceMotion) _hub.Settings.ReduceMotion = true;
        _main = new MainWindow(_hub);
        _main.Go(o.Page is "files" or "settings" ? o.Page : "devices");
        if (o.Size is { } size) _main.Chrome.SizeTo(size.W, size.H);
        else if (!_main.Chrome.Restore(_hub.Store.Value.Main)) _main.Chrome.SizeTo(1080, 720);

        if (o.Detached) { new Harness(_hub, _main, o).Run().Watch("harness"); return; }

        _tray = new Tray(() => _main.OpenFromTray(), TrayMenu);
        _main.HiddenToTray += OnHidden;
        _main.VisibilityChanged2 += UpdateBadge;
        _hub.HostChanged += () => { UpdateBadge(); UpdateTip(); };
        _hub.SessionsChanged += UpdateTip;
        _hub.PairingRequested += OnPairing;
        _hub.SettingsChanged += ApplyStartup;
        _hub.SettingsChanged += UpdateBadge;
        if (Program.Instance is { } instance)
        {
            instance.Called += a => _hub.Ui(() => Handle(Options.Parse(a)));
            instance.Listen();
        }
        Updater.Exit = () => _hub.Ui(Quit);
        if (o.Updated is { } updated)
        {
            _hub.Ui(() => _hub.Say(updated ? $"已更新到 {Diagnostics.Version}" : "更新没有完成，仍在使用原来的版本", updated ? NoticeKind.Info : NoticeKind.Warning));
            Task.Delay(8000).ContinueWith(_ => UpdateFinisher.Clean(updated)).Watch("clean after update");
        }
        if (!o.Minimized) _main.Activate();
        _hub.Do("启动失败", _hub.Node.StartAsync);
        if (o.Connect != null) _main.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => Handle(o));
        Log.Info($"window after {System.Diagnostics.Stopwatch.GetElapsedTime(Program.StartTicks).TotalMilliseconds:0} ms");
    }

    /// <summary>Arguments of this or of a second start.</summary>
    private void Handle(Options o)
    {
        if (_main == null) return;
        if (!o.Minimized) _main.OpenFromTray();
        // An update that gave up while this copy was running.
        if (o.Updated == false) _hub!.Say("更新没有完成，仍在使用原来的版本", NoticeKind.Warning);
        if (o.Theme is "light" or "dark" or "system") { _hub!.Settings.Theme = o.Theme; _hub.SaveSettings(); }
        if (o.Page != null) _main.Go(o.Page);
        if (o.Size is { } s) _main.Chrome.SizeTo(s.W, s.H);
        if (o.Connect != null)
        {
            if (_hub!.Device(o.Connect) == null && LocalNet.Problem(o.Connect) is { } problem) { _hub.Say(problem, NoticeKind.Warning); return; }
            _main.Go("devices");
            _main.Connect(o.Connect, o.Extend ? StreamMode.Extend : StreamMode.Mirror, _main.Devices.ScreenOf(o.Connect), o.FullScreen);
        }
    }

    private IReadOnlyList<TrayItem?> TrayMenu()
    {
        var host = _hub!.Node.Host;
        var list = new List<TrayItem?> { new("打开流光", () => _main!.OpenFromTray()), null };
        bool on = host.Phase != HostPhase.Off;
        list.Add(new("允许其他设备连接", () => _hub.Do("切换失败", () => _hub.Node.SetHostingAsync(!on)), on));
        if (host.Phase == HostPhase.Active) list.Add(new($"断开 {host.ViewerName}", _hub.Node.DisconnectViewer));
        foreach (var s in _hub.Sessions.ToList()) list.Add(new($"结束对 {s.Name} 的连接", () => s.CloseAsync().Watch("close")));
        list.Add(new("打开接收文件夹", () => _hub.Reveal(null)));
        list.Add(null);
        list.Add(new("退出", Quit));
        return list;
    }

    private void UpdateTip()
    {
        if (_tray == null) return;
        var h = _hub!.Node.Host;
        _tray.Tip = h.Phase switch
        {
            HostPhase.Active => $"流光：{h.ViewerName} 正在使用这台电脑",
            HostPhase.Listening => "流光：可以被连接",
            _ => "流光：不接受连接",
        };
    }

    private void OnHidden()
    {
        if (_hub!.Store.Value.TrayHintShown) return;
        _hub.Store.Value.TrayHintShown = true;
        _hub.Store.Touch();
        _tray?.Balloon("流光还在运行", "点托盘图标可以重新打开，右键可以退出。");
    }

    /// <summary>While someone uses this computer and the main window is out of sight, a small window says so.</summary>
    private void UpdateBadge()
    {
        if (_quitting) return;
        var h = _hub!.Node.Host;
        bool keep = _hub.Store.Value.KeepBadge;
        bool wanted = _badgeRule.Wanted(h.Phase == HostPhase.Active ? h.ViewerName ?? "" : null, _main!.OnScreen, keep, System.Diagnostics.Stopwatch.GetElapsedTime(Program.StartTicks), h.Viewers);
        string who = (h.ViewerName ?? "其他设备") + (h.Viewers > 1 ? $" 等 {h.Viewers} 台设备" : "");
        if (wanted && !keep)
        {
            _badgeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _badgeTimer.Tick -= OnBadgeTick;
            _badgeTimer.Tick += OnBadgeTick;
            _badgeTimer.Start();
        }
        else _badgeTimer?.Stop();
        if (wanted && _badge == null)
        {
            _badgeView = new LiveBadge(_hub.Node.DisconnectViewer, () => { _badgeRule.Dismiss(); UpdateBadge(); }) { Viewer = who };
            _badge = new CornerWindow(_hub, _badgeView, 332, 64, "流光 远程控制提示");
            // Local people must see it, the remote picture does not need it.
            Native.SetWindowDisplayAffinity(_badge.Chrome.Hwnd, 0x11);
            _badge.ShowQuietly();
        }
        else if (!wanted && _badge != null) { _badge.Close(); _badge = null; _badgeView = null; }
        else if (_badgeView != null) _badgeView.Viewer = who;
    }

    private void OnBadgeTick(object? sender, object e) => UpdateBadge();

    private void OnPairing(PairingRequest request)
    {
        if (_main!.OnScreen && _main.Session == null) return;
        _pairing?.Close();
        var sheet = new PairingSheet(request, _hub!) { HorizontalAlignment = HorizontalAlignment.Stretch };
        var w = new CornerWindow(_hub!, sheet, 332, 272, "流光 配对请求");
        sheet.FillWindow();
        _pairing = w;
        sheet.Gone += () => { w.Close(); if (_pairing == w) _pairing = null; };
        w.ShowQuietly();
    }

    private bool? _startup;
    private void ApplyStartup()
    {
        bool on = _hub!.Settings.StartWithWindows;
        if (_hub.Parts.Demo || Program.Options.Detached || _startup == on) return;
        _startup = on;
        try { Startup.Apply(on); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { Log.Error("startup entry", e); _hub.Say("不能修改开机启动：" + e.Message, NoticeKind.Warning); }
    }

    public async void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        try
        {
            _tray?.Dispose();
            _badge?.Close();
            _pairing?.Close();
            _main!.AllowClose = true;
            _main.AppWindow.Hide();
            await _hub!.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        }
        catch (Exception e) { Log.Error("shutdown", e); }
        if (_hub!.Recording)
        {
            // A long recording takes a while to complete. The program is out of sight and can already be started again.
            Program.Instance?.Dispose();
            Log.Info("waiting for a recording to be completed");
            try { await _hub.Saved.WaitAsync(TimeSpan.FromMinutes(15)); }
            catch (Exception e) { Log.Error("recording at the end", e); }
        }
        Log.Info("exit");
        Exit();
    }
}
