using Lumio.App.Controls;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Theme;
using Lumio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Lumio.App.Views;

public sealed partial class SettingsPage : UserControl, IPage
{
    private readonly Hub _hub;
    private readonly MainWindow _window;
    private readonly StackPanel _body = new() { MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ScrollViewer _scroll;
    private readonly List<Action> _read = [];
    private readonly TextBlock _driverState = Ui.Text("", "Text13Soft", TextWrapping.Wrap);
    private readonly Button _driverInstall;
    private readonly TextBlock _folder = Ui.Text("", "Text13Soft");
    private bool _installing;
    private readonly TextBlock _updateState = Ui.Text("", "Text13Soft", TextWrapping.Wrap);
    private readonly Button _updateAction;
    private UpdateInfo? _updateInfo;
    private string? _feedShown;
    private bool _updateBusy;

    private LumioSettings S => _hub.Settings;

    public SettingsPage(Hub hub, MainWindow window)
    {
        (_hub, _window) = (hub, window);
        IsTabStop = false;
        var title = Ui.Text("设置", "Text28");
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        _body.Children.Add(new Grid { MinHeight = 40, Children = { title } });

        Group("这台电脑",
            Row("名称", "其他设备上看到的名字", NameBox()),
            Toggle("打开时允许连接", "流光一启动，就能被同一网络里的设备找到", () => S.HostAtStart, v => S.HostAtStart = v),
            Toggle("开机时启动", "登录 Windows 后在后台运行", () => S.StartWithWindows, v => S.StartWithWindows = v),
            Toggle("关闭窗口后留在托盘", "关掉的话，关闭窗口就退出流光", () => S.CloseToTray, v => S.CloseToTray = v));

        Group("别的设备连进来时",
            Toggle("允许控制", "用对方的鼠标、键盘和触摸操作这台电脑", () => S.AllowControl, v => S.AllowControl = v),
            Toggle("共享剪贴板", "两边复制的文字和图片互相可用", () => S.AllowClipboard, v => S.AllowClipboard = v),
            Toggle("接收文件", "只接收已配对设备发来的文件", () => S.AllowFiles, v => S.AllowFiles = v),
            Toggle("允许锁定、重启和关机", null, () => S.AllowPower, v => S.AllowPower = v),
            Toggle("传送声音", "把这台电脑正在播放的声音一起送过去", () => S.ShareAudio, v => S.ShareAudio = v));

        Group("看别的设备时",
            Pick("分辨率", "原始画质最清楚，网络弱时可以降低", Quality.Resolutions, () => S.Resolution, v => S.Resolution = v),
            Pick("帧率", "高于 60 需要两边的屏幕都支持", Quality.Rates, () => S.Fps.ToString(), v => S.Fps = int.Parse(v)),
            Row("码率", "自动会随网络调整", BitrateBox()),
            Pick("编码", "自动会选两边都支持的最好的一种", Quality.Codecs, () => S.Codec, v => S.Codec = v),
            Pick("画面大小", null, Quality.Scales, () => S.Scale, v => S.Scale = v),
            Toggle("全屏时接管系统快捷键", "Win 和 Alt+Tab 送到对方电脑，按 Ctrl+Alt+Shift+Q 可以随时释放", () => S.CaptureSystemKeys, v => S.CaptureSystemKeys = v),
            Toggle("显示性能信息", "帧率、码率和延迟", () => S.ShowStats, v => S.ShowStats = v));

        var change = Ui.Button("PlainButton", "更改", ChangeFolder, "更改接收文件的位置");
        Group("文件", Row("保存位置", _folder, change));

        Group("外观",
            Pick("主题", null, [("system", "跟随系统"), ("light", "浅色"), ("dark", "深色")], () => S.Theme, v => S.Theme = v),
            Pick("动效", "减弱后，移动和缩放换成短暂的淡入淡出", [("full", "完整"), ("system", "跟随系统"), ("reduced", "减弱")],
                () => S.ReduceMotion ? "reduced" : S.Motion, v => { S.ReduceMotion = false; S.Motion = v; }));

        var shortcuts = new List<FrameworkElement>();
        foreach (var (action, label, _) in Shortcuts.All) shortcuts.Add(ShortcutBox(action, label));
        Group("快捷键", shortcuts.ToArray());

        _updateAction = Ui.Button("PlainButton", "检查更新", UpdateAction, "检查更新");
        Group("更新",
            Row("更新地址", "留空时不检查更新；也可以填本机 JSON 文件的路径", UpdateFeedBox()),
            Row("更新", _updateState, _updateAction));

        _driverInstall = Ui.Button("PlainButton", "安装", InstallDriver, "安装虚拟显示器驱动");
        Group("扩展屏", Row("虚拟显示器驱动", _driverState, _driverInstall));

        Group("关于",
            Row($"流光 {Diagnostics.Version}", $"设备号 {hub.Node.DeviceId}", new LumioMark { Width = 32, Height = 32 }),
            Row("诊断信息", "导出一份文本，不含名称、地址、设备号和文件路径", Ui.Button("PlainButton", "导出", Export, "导出诊断信息")));

        // The reading column keeps a comfortable measure on wide windows and stays centred in the page.
        // Starts at the same edge as the other pages, so the title does not jump when the page changes.
        var column = new Grid { Children = { _body } };
        column.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 860 });
        _scroll = new ScrollViewer { HorizontalScrollMode = ScrollMode.Disabled, Content = new Grid { Padding = new Thickness(28, 12, 36, 36), Children = { column } } };
        _body.HorizontalAlignment = HorizontalAlignment.Stretch;
        Content = _scroll;
        hub.SettingsChanged += Read;
        Read();
    }

    public ScrollViewer Scroll => _scroll;
    public void Shown() => Read();

    private void Read()
    {
        foreach (var r in _read) r();
        _folder.Text = _hub.DownloadFolder;
        ToolTipService.SetToolTip(_folder, _hub.DownloadFolder);
        ShowDriver();
        RefreshUpdate();
    }

    // ---------------------------------------------------------------- building blocks

    private void Group(string title, params FrameworkElement[] rows)
    {
        var t = Ui.Text(title, "Text15Strong");
        t.Margin = new Thickness(0, 28, 0, 10);
        AutomationProperties.SetHeadingLevel(t, AutomationHeadingLevel.Level2);
        _body.Children.Add(t);
        var box = new StackPanel();
        foreach (var r in rows)
        {
            if (box.Children.Count > 0) box.Children.Add(new Border { Style = Look.Style("Hairline"), Margin = new Thickness(20, 0, 20, 0) });
            box.Children.Add(r);
        }
        _body.Children.Add(new Border { Style = Look.Style("Panel"), Child = box });
    }

    private static SettingRow Row(string title, string? note, FrameworkElement control) =>
        new(title, note == null ? null : Ui.Text(note, "Text13Soft", TextWrapping.Wrap), control);
    private static SettingRow Row(string title, TextBlock note, FrameworkElement control) => new(title, note, control);

    private SettingRow Toggle(string title, string? note, Func<bool> get, Action<bool> set)
    {
        var s = new Switch();
        AutomationProperties.SetName(s, title);
        if (note != null) AutomationProperties.SetHelpText(s, note);
        s.Flipped += v => { set(v); _hub.SaveSettings(); };
        _read.Add(() => s.IsChecked = get());
        return Row(title, note, s);
    }

    private SettingRow Pick(string title, string? note, (string, string)[] items, Func<string> get, Action<string> set)
    {
        var s = new Segments().Fill(title, items);
        s.Chosen += v => { set(v); _hub.SaveSettings(); };
        _read.Add(() => { if (s.Selected != get()) s.Selected = get(); });
        return Row(title, note, s);
    }

    private TextBox NameBox()
    {
        var box = new TextBox { Width = 220, MaxLength = 40, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(box, "这台电脑的名称");
        void Save()
        {
            string name = box.Text.Trim();
            if (name == "") { box.Text = S.DeviceName; return; }
            if (name == S.DeviceName) return;
            S.DeviceName = name;
            _hub.SaveSettings();
        }
        box.LostFocus += (_, _) => Save();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { Save(); e.Handled = true; }
            if (e.Key == Windows.System.VirtualKey.Escape) { box.Text = S.DeviceName; e.Handled = true; }
        };
        _read.Add(() => { if (box.FocusState == FocusState.Unfocused) box.Text = S.DeviceName; });
        return box;
    }

    private FrameworkElement BitrateBox()
    {
        var q = new BitratePicker();
        q.Chosen += v => { S.BitrateKbps = v; _hub.SaveSettings(); };
        _read.Add(() => q.Kbps = S.BitrateKbps);
        return q;
    }

    private SettingRow ShortcutBox(string action, string label)
    {
        var box = new TextBox { Width = 200, MaxLength = 40, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(box, $"{label}快捷键");
        var note = Ui.Text("", "Text13Soft");
        void Save()
        {
            var raw = new Dictionary<string, string>(Shortcuts.Current(_hub.Store.Value.Shortcuts));
            raw[action] = box.Text;
            if (!Shortcuts.TryNormalize(raw, out var normalized, out var error))
            {
                _hub.Say(error!, NoticeKind.Warning);
                box.Text = Shortcuts.Current(_hub.Store.Value.Shortcuts)[action];
                return;
            }
            if (normalized.All(kv => _hub.Store.Value.Shortcuts.TryGetValue(kv.Key, out var old) && old == kv.Value)) return;
            _hub.Store.Value.Shortcuts = normalized;
            _hub.Store.Touch();
            _hub.SaveSettings();
            box.Text = Shortcuts.Current(_hub.Store.Value.Shortcuts)[action];
        }
        box.LostFocus += (_, _) => Save();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { Save(); e.Handled = true; }
            if (e.Key == Windows.System.VirtualKey.Escape) { box.Text = Shortcuts.Current(_hub.Store.Value.Shortcuts)[action]; e.Handled = true; }
        };
        _read.Add(() =>
        {
            string now = Shortcuts.Current(_hub.Store.Value.Shortcuts)[action];
            if (box.FocusState == FocusState.Unfocused) box.Text = now;
            note.Text = Shortcuts.IsFree(now) ? $"现在是 {now}" : $"现在是 {now}，被其他程序占用";
        });
        return Row(label, note, box);
    }

    private TextBox UpdateFeedBox()
    {
        var box = new TextBox { Width = 240, MaxLength = 500, PlaceholderText = "https://", VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(box, "更新地址");
        void Save()
        {
            string feed = box.Text.Trim();
            if (feed == _hub.Store.Value.UpdateFeed) return;
            _hub.Store.Value.UpdateFeed = feed;
            _hub.Store.Touch();
            RefreshUpdate();
        }
        box.LostFocus += (_, _) => Save();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { Save(); e.Handled = true; }
            if (e.Key == Windows.System.VirtualKey.Escape) { box.Text = _hub.Store.Value.UpdateFeed; e.Handled = true; }
        };
        _read.Add(() => { if (box.FocusState == FocusState.Unfocused) box.Text = _hub.Store.Value.UpdateFeed; });
        return box;
    }

    private void RefreshUpdate()
    {
        if (_updateBusy) return;
        string feed = _hub.Store.Value.UpdateFeed;
        if (feed != _feedShown)
        {
            _feedShown = feed;
            _updateInfo = null;
            _updateState.Text = string.IsNullOrWhiteSpace(feed) ? "还没有设置更新地址" : "还没有检查过这个更新源";
            _updateAction.Content = "检查更新";
            _updateAction.IsEnabled = true;
        }
    }

    private async void UpdateAction()
    {
        if (_updateBusy) return;
        if (_updateInfo is { } pending) { await InstallUpdate(pending); return; }
        string feed = _hub.Store.Value.UpdateFeed.Trim();
        if (feed == "") { RefreshUpdate(); return; }
        _updateBusy = true;
        _updateAction.IsEnabled = false;
        _updateState.Text = "正在检查更新…";
        try
        {
            var found = await Updater.FetchAsync(feed);
            if (found == null || !Updater.IsNewer(found.Version, Diagnostics.Version))
            {
                _updateInfo = null;
                _updateAction.Content = "检查更新";
                _updateState.Text = $"已经是最新版本（{Diagnostics.Version}）";
            }
            else
            {
                _updateInfo = found;
                _updateAction.Content = "下载并安装";
                _updateState.Text = $"可以更新到 {found.Version}，SHA-256 {found.Sha256}";
            }
        }
        catch (Exception e)
        {
            Log.Error("update check", e);
            _updateInfo = null;
            _updateAction.Content = "检查更新";
            _updateState.Text = "检查更新失败：" + e.Message;
        }
        finally { _updateBusy = false; _updateAction.IsEnabled = true; }
    }

    private async Task InstallUpdate(UpdateInfo info)
    {
        _updateBusy = true;
        _updateAction.IsEnabled = false;
        _updateState.Text = $"正在下载 {info.Version} 并校验 SHA-256…";
        try
        {
            var (path, error) = await Task.Run(() => Updater.DownloadAsync(info, Updater.DownloadFolder));
            if (path == null)
            {
                _updateState.Text = error ?? "下载失败。";
                _updateInfo = null;
                _updateAction.Content = "检查更新";
                return;
            }
            _updateState.Text = $"已通过校验，正在静默安装 {info.Version}";
            Updater.Install(path);
            _updateInfo = null;
            _updateAction.Content = "检查更新";
        }
        catch (Exception e)
        {
            Log.Error("update install", e);
            _updateState.Text = "更新没有完成：" + e.Message;
            _updateAction.Content = "检查更新";
        }
        finally { _updateBusy = false; _updateAction.IsEnabled = true; }
    }

    private void ChangeFolder() => _hub.Do("不能更改位置", async () =>
    {
        if (await Views.Pick.FolderAsync(_window.Chrome.Hwnd) is not { } path) return;
        S.DownloadFolder = path;
        _hub.SaveSettings();
    });

    private void ShowDriver()
    {
        bool ready = _hub.Parts.DriverState() == VirtualDisplayState.Ready;
        _driverState.Text = _installing ? "正在安装，屏幕可能会闪一下" : ready ? "已安装，别的设备可以把自己当作这台电脑的扩展屏" : "没有安装。装好后，手机、平板和别的电脑可以当作扩展屏，安装时需要管理员授权。";
        _driverInstall.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        _driverInstall.IsEnabled = !_installing;
    }

    private void InstallDriver()
    {
        _installing = true;
        ShowDriver();
        _hub.Do("驱动没有装上", async () =>
        {
            string? error;
            try { error = await _hub.Parts.InstallDriver(); }
            finally { _installing = false; }
            ShowDriver();
            if (error != null) _hub.Say(error, NoticeKind.Warning); else _hub.Say("虚拟显示器驱动已安装");
        });
    }

    private void Export() => _hub.Do("导出失败", async () =>
    {
        if (await Views.Pick.SaveTextAsync(_window.Chrome.Hwnd, $"流光诊断 {DateTime.Now:yyyy-MM-dd}") is not { } path) return;
        string report = await Task.Run(() => Diagnostics.Report(_hub.Node, _hub.Parts.DriverState()));
        await File.WriteAllTextAsync(path, report);
        _hub.Say("诊断信息已导出", NoticeKind.Info, "打开文件夹", () => _hub.Reveal(path));
    });
}

/// <summary>Title and note on the left, control on the right; the control moves below when the row gets narrow.</summary>
public sealed partial class SettingRow : Grid
{
    public SettingRow(string title, TextBlock? note, FrameworkElement control)
    {
        Padding = new Thickness(20, 12, 20, 12);
        MinHeight = 60;
        ColumnSpacing = 24;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var text = Ui.Column(0, Ui.Text(title, "Text15"));
        text.VerticalAlignment = VerticalAlignment.Center;
        if (note != null) text.Children.Add(note);
        Children.Add(text);
        control.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(control.At(1));
        SizeChanged += (_, e) =>
        {
            bool narrow = control.ActualWidth > 200 && e.NewSize.Width - control.ActualWidth < 220;
            if (narrow == (GetRow(control) == 1)) return;
            SetRow(control, narrow ? 1 : 0);
            SetColumn(control, narrow ? 0 : 1);
            control.Margin = new Thickness(0, narrow ? 10 : 0, 0, 0);
            SetColumnSpan(text, narrow ? 2 : 1);
            SetColumnSpan(control, narrow ? 2 : 1);
        };
    }
}

/// <summary>Choices shared by the settings page and the quality panel of a session.</summary>
public static class Quality
{
    public static readonly (string, string)[] Resolutions = [("native", "原始"), ("local", "跟随本机"), ("1280x720", "720p"), ("1920x1080", "1080p"), ("2560x1440", "2K"), ("3840x2160", "4K")];
    public static readonly (string, string)[] Rates = [("30", "30"), ("60", "60"), ("90", "90"), ("120", "120"), ("144", "144"), ("240", "240")];
    public static readonly (string, string)[] Codecs = [("auto", "自动"), ("h264", "H.264"), ("hevc", "HEVC"), ("av1", "AV1")];
    public static readonly (string, string)[] Scales = [("fit", "适应窗口"), ("fill", "填满"), ("actual", "原始大小")];
}

/// <summary>0 is automatic, otherwise 2 to 150 Mbps.</summary>
public sealed partial class BitratePicker : UserControl
{
    private readonly Segments _mode = new();
    private readonly Slider _slider = new() { Minimum = 2, Maximum = 150, StepFrequency = 1, Width = 150, VerticalAlignment = VerticalAlignment.Center, IsThumbToolTipEnabled = false };
    private readonly TextBlock _value = Ui.Text("", "Text13");
    private readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _quiet;
    public event Action<int>? Chosen;

    public BitratePicker()
    {
        IsTabStop = false;
        _mode.Fill("码率", ("auto", "自动"), ("fixed", "固定"));
        AutomationProperties.SetName(_slider, "码率，Mbps");
        _value.Width = 66;
        _value.TextAlignment = TextAlignment.Right;
        _value.VerticalAlignment = VerticalAlignment.Center;
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_value, FontNumeralAlignment.Tabular);
        Content = Ui.Row(12, _slider, _value, _mode);
        _mode.Chosen += v => { ShowSlider(v == "fixed"); Chosen?.Invoke(v == "auto" ? 0 : (int)_slider.Value * 1000); };
        _slider.ValueChanged += (_, e) => { _value.Text = $"{e.NewValue:0} Mbps"; if (_quiet) return; _settle.Stop(); _settle.Start(); };
        _settle.Tick += (_, _) => { _settle.Stop(); if (_mode.Selected == "fixed") Chosen?.Invoke((int)_slider.Value * 1000); };
        _quiet = true; _slider.Value = 40; _quiet = false;
    }

    public int Kbps
    {
        set
        {
            _quiet = true;
            if (value > 0) _slider.Value = value / 1000.0;
            string m = value > 0 ? "fixed" : "auto";
            if (_mode.Selected != m) _mode.Selected = m;
            ShowSlider(value > 0);
            _quiet = false;
        }
    }

    private void ShowSlider(bool on) => _slider.Visibility = _value.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
}
