using System.Numerics;
using Lumio.App.Controls;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Theme;
using Lumio.App.Views;
using Lumio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace Lumio.App.Session;

/// <summary>The pill at the top of a session with its handle, and the panels that grow out of its buttons.</summary>
public sealed partial class SessionDock : UserControl
{
    private readonly SessionView _view;
    private readonly Border _handle = new() { Style = Look.Style("DockHandle"), VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Border _bar;
    private readonly StackPanel _items = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly Border _panel;
    private readonly ContentControl _panelHost = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    private readonly Dictionary<string, Button> _buttons = [];
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly DispatcherTimer _edge = new() { Interval = TimeSpan.FromMilliseconds(70) }; // enough to tell resting from passing by
    private readonly List<Action> _panelRefresh = [];
    private Action? _panelClosed;
    private bool _shown, _over, _narrow, _tiny;
    /// <summary>What a small window can do without; a larger window brings them back.</summary>
    private static readonly string[] Extra = ["display", "input", "keys", "files", "privacy"];

    private SessionController C => _view.Controller;
    private Hub Hub => _view.Hub;
    public string? OpenPanel { get; private set; }

    public SessionDock(SessionView view)
    {
        _view = view;
        IsTabStop = false;
        VerticalAlignment = VerticalAlignment.Top;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Add("display", "\uE7F4", "显示器");
        Add("quality", "\uE9E9", "画质");
        Add("input", "\uE962", "键鼠模式");
        Add("sound", "\uE767", "声音");
        Add("keys", "\uE765", "快捷键");
        Add("files", "\uE8B7", "文件");
        Add("privacy", "\uE727", "隐私屏", () => C.SetPrivacy(!C.Privacy));
        Add("screen", "\uE740", "全屏", () => _view.SetFullScreen(!_view.Chrome.FullScreen));
        Add("more", "\uE712", "更多");
        _items.Children.Add(new Border { Style = Look.Style("Hairline"), Width = 1, Height = 28, Margin = new Thickness(4, 0, 4, 0) });
        Add("stop", "\uE7E8", "断开", _view.RequestClose);
        ToolTipService.SetToolTip(_buttons["screen"], "全屏，右键选择显示器");
        _buttons["screen"].RightTapped += (_, e) => { e.Handled = true; Open("monitors", _buttons["screen"]); };

        _bar = new Border { Style = Look.Style("Dock"), Child = _items, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
        _panel = new Border { Style = Look.Style("Floating"), Child = _panelHost, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 82, 0, 16), Visibility = Visibility.Collapsed, Padding = new Thickness(16) };
        _bar.Shadow = _panel.Shadow = new Microsoft.UI.Xaml.Media.ThemeShadow();
        AutomationProperties.SetName(_bar, "会话工具栏");
        AutomationProperties.SetName(_handle, "显示工具栏");
        Content = new Grid { Children = { _handle, _bar, _panel } };

        _handle.PointerEntered += (_, _) => Show();
        _bar.PointerEntered += (_, _) => { _over = true; _hide.Stop(); };
        _bar.PointerExited += (_, _) => { _over = false; Rest(); };
        _panel.PointerEntered += (_, _) => { _over = true; _hide.Stop(); };
        _panel.PointerExited += (_, _) => { _over = false; Rest(); };
        _hide.Tick += OnHideTick;
        _edge.Tick += OnEdgeTick;
        KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape) return;
            e.Handled = true;
            if (OpenPanel != null) { var b = _buttons.GetValueOrDefault(OpenPanel); ClosePanel(); b?.Focus(FocusState.Keyboard); }
            else { Hide(); _view.FocusPicture(); }
        };
        SizeChanged += (_, e) => { Tiny(e.NewSize.Width < 560); Narrow(e.NewSize.Width < 740); };
    }

    private void Add(string key, string glyph, string label, Action? run = null)
    {
        var icon = Ui.Icon(glyph, 18);
        var text = new TextBlock { Text = label, FontSize = 12, LineHeight = 16, HorizontalAlignment = HorizontalAlignment.Center };
        Button b = null!;
        b = Ui.Button("DockButton", Ui.Column(4, icon, text), () => { if (run != null) { ClosePanel(); run(); } else if (OpenPanel == key) ClosePanel(); else Open(key, b); }, label);
        _buttons[key] = b;
        _items.Children.Add(b);
    }

    private void Tiny(bool on)
    {
        if (on == _tiny) return;
        _tiny = on;
        foreach (var key in Extra) _buttons[key].Visibility = on || key == "privacy" && C.IsPhone ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Labels give way when the window is too small for them.</summary>
    private void Narrow(bool on)
    {
        if (on == _narrow) return;
        _narrow = on;
        foreach (var (key, b) in _buttons)
        {
            var column = (StackPanel)b.Content;
            column.Children[1].Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            b.Width = on ? 42 : 60;
            b.Height = on ? 42 : 52;
            if (key != "screen") ToolTipService.SetToolTip(b, on ? AutomationProperties.GetName(b) : null);
        }
    }

    // ---------------------------------------------------------------- showing and hiding

    /// <summary>Pointer over the picture: resting at the upper edge calls the dock.</summary>
    public void PointerAt(Point p)
    {
        bool top = p.Y < 4 && Math.Abs(p.X - ActualWidth / 2) < 260 && _view.Pointer == PointerMode.Absolute;
        if (top && !_shown) { if (!_edge.IsEnabled) _edge.Start(); }
        else _edge.Stop();
    }

    private bool HasKeyboard()
    {
        if (XamlRoot == null || FocusManager.GetFocusedElement(XamlRoot) is not Control { FocusState: FocusState.Keyboard } c) return false;
        for (DependencyObject? o = c; o != null; o = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(o)) if (o == this) return true;
        return false;
    }

    public void Show()
    {
        Rest();
        if (_shown) return;
        _shown = true;
        Moves.Enter(_bar, new Vector3(0, -24, 0));
        Moves.Fade(_handle, 0);
    }

    private void Hide()
    {
        if (!_shown) return;
        _shown = false;
        ClosePanel();
        Moves.Exit(_bar, new Vector3(0, -12, 0));
        Moves.Fade(_handle, 1);
    }

    public void HideAtOnce() { ClosePanel(); Hide(); }

    /// <summary>A press outside puts the dock away, like any menu. True when a panel was open: then the press was meant for that and for nothing else.</summary>
    public bool PressOutside()
    {
        bool open = OpenPanel != null;
        _hide.Stop();
        HideAtOnce();
        return open;
    }

    internal bool Shown => _shown;
    private void Rest() { _hide.Stop(); _hide.Start(); }

    /// <summary>Keyboard way in and out.</summary>
    public void Toggle(bool focus)
    {
        if (_shown) { Hide(); _view.FocusPicture(); return; }
        Show();
        if (focus) _buttons["display"].Focus(FocusState.Keyboard);
    }

    private void OnHideTick(object? sender, object e)
    {
        _hide.Stop();
        if (!_over && OpenPanel == null && !HasKeyboard()) Hide();
    }

    private void OnEdgeTick(object? sender, object e)
    {
        _edge.Stop();
        Show();
    }

    public void Release()
    {
        _hide.Stop(); _edge.Stop(); _hide.Tick -= OnHideTick; _edge.Tick -= OnEdgeTick; ClosePanel(); _panelHost.Content = null;
        // A closed window and a session that moves to a window of its own take the view away as it is. The next session begins without the bar.
        _shown = false;
        Moves.Gone(_bar);
        var handle = Moves.Visual(_handle);
        handle.StopAnimation("Opacity");
        handle.Opacity = 1;
    }

    /// <summary>Takes the dock back into use when its view is reused for a new session.</summary>
    public void Reactivate()
    {
        _hide.Stop(); _edge.Stop();
        _hide.Tick -= OnHideTick; _edge.Tick -= OnEdgeTick;
        _hide.Tick += OnHideTick; _edge.Tick += OnEdgeTick;
        _over = false;
        _narrow = ActualWidth < 740;
        foreach (var b in _buttons.Values) b.Opacity = 1;
    }

    public void Refresh()
    {
        var caps = C.Session?.Caps;
        bool live = C.Phase == SessionPhase.Streaming;
        void State(string key, bool on, bool enabled, string? glyph = null, string? label = null)
        {
            var b = _buttons[key];
            b.Style = Look.Style(key == "stop" ? "DockButtonStop" : on ? "DockButtonOn" : "DockButton");
            b.IsEnabled = enabled;
            var column = (StackPanel)b.Content;
            if (glyph != null) ((FontIcon)column.Children[0]).Glyph = glyph;
            if (label != null) { ((TextBlock)column.Children[1]).Text = label; AutomationProperties.SetName(b, label); }
            AutomationProperties.SetItemStatus(b, on ? "已打开" : "");
            b.Width = _narrow ? 42 : 60;
            b.Height = _narrow ? 42 : 52;
        }
        State("display", OpenPanel == "display", live);
        State("quality", OpenPanel == "quality", true);
        State("input", OpenPanel == "input" || _view.Pointer == PointerMode.Relative, live && caps?.Input != false);
        State("sound", OpenPanel == "sound", true, C.Muted ? "\uE74F" : "\uE767", C.Muted ? "已静音" : "声音");
        State("keys", OpenPanel == "keys", live && caps?.Input != false);
        State("files", OpenPanel == "files", live && caps?.Files != false);
        State("privacy", C.Privacy, live && caps?.Privacy != false);
        _buttons["privacy"].Visibility = C.IsPhone || _tiny ? Visibility.Collapsed : Visibility.Visible;
        State("screen", OpenPanel == "monitors", true, _view.Chrome.FullScreen ? "\uE73F" : "\uE740", _view.Chrome.FullScreen ? "退出全屏" : "全屏");
        State("more", OpenPanel is "more" or "power", true);
        State("stop", false, true);
        foreach (var r in _panelRefresh.ToArray()) r();
    }

    // ---------------------------------------------------------------- panels

    public void Open(string key) => Open(key, _buttons.GetValueOrDefault(key == "monitors" ? "screen" : key == "power" ? "more" : key) ?? _buttons["more"]);

    private void Open(string key, Button from)
    {
        ClosePanel(false);
        Show();
        _hide.Stop();
        OpenPanel = key;
        var (width, content) = key switch
        {
            "display" => (380.0, DisplayPanel()),
            // Six resolution choices now include the local-screen option; 440 keeps every label on one line.
            "quality" => (440.0, QualityPanel()),
            "input" => (360.0, InputPanel()),
            "sound" => (300.0, SoundPanel()),
            "keys" => (400.0, KeysPanel()),
            "files" => (340.0, FilePanel()),
            "monitors" => (320.0, MonitorPanel()),
            "power" => (320.0, PowerPanel()),
            _ => (300.0, MorePanel()),
        };
        _panel.Width = Math.Min(width, Math.Max(240, ActualWidth - 16));
        _panelHost.Content = new ScrollViewer { Content = content, HorizontalScrollMode = ScrollMode.Disabled, MaxHeight = Math.Max(160, _view.ActualHeight - 32 - 82 - 48), Padding = new Thickness(0) };
        UpdateLayout();
        double center = from.TransformToVisual(this).TransformPoint(new(from.ActualWidth / 2, 0)).X;
        double left = Math.Clamp(center - _panel.Width / 2, 8, Math.Max(8, ActualWidth - _panel.Width - 8));
        left = Math.Round(left / 4) * 4; // keep the popup on the layout grid
        _panel.Margin = new Thickness(left, _narrow ? 72 : 80, 0, 16);
        // From one panel to the next only the content changes, and the place. The first one opens out of its button.
        var v = Moves.Movable(_panel);
        v.CenterPoint = new Vector3((float)(center - left), -10, 0);
        if (_panel.Visibility == Visibility.Collapsed && !Moves.Reduced)
        {
            v.Scale = new Vector3(0.96f, 0.96f, 1);
            Moves.Settle(v, "Scale", Vector3.One);
        }
        Moves.Enter(_panel, Vector3.Zero);
        Refresh();
        if (from.FocusState == FocusState.Keyboard) content.Loaded += (_, _) => (FocusManager.FindFirstFocusableElement(content) as Control)?.Focus(FocusState.Keyboard);
    }

    public void ClosePanel() => ClosePanel(true);
    private void ClosePanel(bool animate)
    {
        if (OpenPanel == null) return;
        OpenPanel = null;
        _panelRefresh.Clear();
        _panelClosed?.Invoke();
        _panelClosed = null;
        if (animate) { Moves.Exit(_panel, new Vector3(0, -4, 0)); Refresh(); Rest(); if (!HasKeyboard()) _view.FocusPicture(); }
    }

    private static TextBlock Head(string text) { var t = Ui.Text(text, "Text13Strong"); t.Margin = new Thickness(0, 0, 0, 2); return t; }
    private static StackPanel Block(string title, FrameworkElement control)
    {
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        return Ui.Column(8, Ui.Text(title, "Text12Soft"), control);
    }

    private static Grid SwitchRow(string title, string? note, bool on, Action<bool> set, out Switch toggle)
    {
        var g = new Grid { ColumnSpacing = 16, MinHeight = 40 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = Ui.Column(0, Ui.Text(title, "Text13"));
        if (note != null) text.Children.Add(Ui.Text(note, "Text12Soft", TextWrapping.Wrap));
        text.VerticalAlignment = VerticalAlignment.Center;
        toggle = new Switch { IsChecked = on, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, title);
        toggle.Flipped += set;
        g.Children.Add(text);
        g.Children.Add(toggle.At(1));
        return g;
    }

    private static Button Tile(string text, string? right, Action run, string style = "TileButton", string? glyph = null)
    {
        var g = new Grid { ColumnSpacing = 8 };
        for (int i = 0; i < 3; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        if (glyph != null) g.Children.Add(Ui.Icon(glyph, 16));
        g.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }.At(1));
        if (right != null) { var r = Ui.Text(right, "Text12Soft"); r.VerticalAlignment = VerticalAlignment.Center; g.Children.Add(r.At(2)); }
        return Ui.Button(style, g, run, right == null ? text : $"{text}，{right}");
    }

    private StackPanel DisplayPanel()
    {
        var map = new DisplayMap { Margin = new Thickness(0, 8, 0, 4) };
        var names = Ui.Column(4);
        map.Chosen += C.SelectDisplay;
        string shown = "";
        void Fill()
        {
            var all = C.Session?.Displays ?? [];
            string key = string.Join("|", all.Select(d => d.Id + d.Width + d.Height)) + C.DisplayId;
            if (key == shown) return;
            shown = key;
            map.Show(all, C.DisplayId, 340, 104);
            names.Children.Clear();
            for (int i = 0; i < all.Count; i++)
            {
                var d = all[i];
                string id = d.Id;
                var b = Tile($"{i + 1}  {d.Name}", $"{d.Width}×{d.Height}  {d.Hz} Hz", () => C.SelectDisplay(id), d.Id == C.DisplayId ? "TileButtonOn" : "TileButton");
                b.Height = 38;
                names.Children.Add(b);
            }
        }
        Fill();
        _panelRefresh.Add(Fill);
        var p = Ui.Column(12, Head(C.IsPhone ? "屏幕" : "看哪一块屏幕"));
        if (!C.IsPhone) p.Children.Add(map);
        p.Children.Add(names);
        if (C.Session?.Caps.Extend == true)
        {
            var mode = new Segments { HorizontalAlignment = HorizontalAlignment.Stretch };
            mode.Fill("连接方式", ("mirror", "看对方的屏幕"), ("extend", "当作扩展屏"));
            mode.Selected = C.Mode == StreamMode.Extend ? "extend" : "mirror";
            mode.Chosen += v => { ClosePanel(); C.SetModeAsync(v == "extend" ? StreamMode.Extend : StreamMode.Mirror, _view.MonitorSize()).Watch("mode"); };
            p.Children.Add(Block("连接方式，切换时会重新连接", mode));
        }
        return p;
    }

    private StackPanel QualityPanel()
    {
        var p = C.Picture;
        var modes = new Segments { HorizontalAlignment = HorizontalAlignment.Stretch };
        void Take(DevicePicture next) { _view.SetPicture(p = _view.Named(next)); modes.Selected = p.Mode.ToString(); }
        Segments Choice(string name, (string, string)[] items, string now, Action<string> set)
        {
            var g = new Segments { HorizontalAlignment = HorizontalAlignment.Stretch };
            g.Fill(name, items);
            g.Selected = now;
            g.Chosen += set;
            return g;
        }
        var actual = Ui.Text("", "Text12Soft", TextWrapping.Wrap);
        void Fill() => actual.Text = C.Session?.Format is { } f ? $"现在是 {f.Width}×{f.Height}，{f.Fps} fps，{Units.Codec(f.Codec)}，{f.BitrateKbps / 1000.0:0} Mbps" : "还没有画面";
        Fill();
        _panelRefresh.Add(Fill);
        var size = Choice("分辨率", Quality.Resolutions, p.Resolution, v => Take(p with { Resolution = v }));
        var fps = Choice("帧率", Quality.Rates, p.Fps.ToString(), v => Take(p with { Fps = int.Parse(v) }));
        var codec = Choice("编码", Quality.Codecs, p.Codec, v => Take(p with { Codec = v }));
        var rate = new BitratePicker { Kbps = p.BitrateKbps };
        rate.Chosen += v => Take(p with { BitrateKbps = v });
        modes.Fill("画质模式", PictureModes.All.Select(m => (m.ToString(), PictureModes.Label(m))).ToArray());
        modes.Selected = _view.Named(p).Mode.ToString();
        modes.Chosen += v =>
        {
            var mode = Enum.Parse<PictureMode>(v);
            // The values below stay as they are; the person changes them there.
            if (mode == PictureMode.Custom) return;
            var m = _view.MonitorSize();
            Take(PictureModes.Resolve(mode, m.Width, m.Height, _view.Chrome.Hz));
            (size.Selected, fps.Selected, codec.Selected, rate.Kbps) = (p.Resolution, p.Fps.ToString(), p.Codec, p.BitrateKbps);
        };
        return Ui.Column(12, Ui.Column(0, Head("画质"), actual),
            Block("模式，只对这台设备有效。“游戏”延迟最低，其他更平稳", modes),
            Block("分辨率，切换时会重新连接", size),
            Block("帧率", fps),
            Block("码率", rate),
            Block("编码，切换时会重新连接", codec),
            Block("画面大小", Choice("画面大小", Quality.Scales, Hub.Settings.Scale, v => { Hub.Settings.Scale = v; Hub.SaveSettings(); _view.ApplyScale(); })));
    }

    private StackPanel InputPanel()
    {
        var mode = new Segments { HorizontalAlignment = HorizontalAlignment.Stretch };
        mode.Fill("鼠标", ("absolute", "普通"), ("relative", "游戏"));
        mode.Selected = _view.Pointer == PointerMode.Relative ? "relative" : "absolute";
        mode.Chosen += v => _view.SetPointer(v == "relative" ? PointerMode.Relative : PointerMode.Absolute);
        var keys = SwitchRow("全屏时接管系统快捷键", "Win 和 Alt+Tab 送到对方电脑", Hub.Settings.CaptureSystemKeys, v => { Hub.Settings.CaptureSystemKeys = v; Hub.SaveSettings(); }, out _);
        var watch = SwitchRow("只看不操作", "键盘、鼠标和剪贴板都不发给对方", C.ViewOnly, C.SetViewOnly, out _);
        string release = Shortcuts.Current(Hub.Store.Value.Shortcuts)["release"];
        var p = Ui.Column(12, Head("键盘和鼠标"), Block("鼠标", mode),
            Ui.Text($"游戏模式把鼠标锁在画面里，适合转动视角。按 {release} 释放。", "Text12Soft", TextWrapping.Wrap));
        if (!C.IsPhone) p.Children.Add(keys);
        if (!C.IsPhone) p.Children.Add(watch);
        else p.Children.Add(FullControlRow());
        return p;
    }

    private StackPanel SoundPanel()
    {
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = C.Volume * 100, IsEnabled = !C.Muted, IsThumbToolTipEnabled = false };
        AutomationProperties.SetName(slider, "音量");
        var value = new RollingText("Text13") { Text = $"{C.Volume * 100:0}%", VerticalAlignment = VerticalAlignment.Center };
        slider.ValueChanged += (_, e) => { C.SetVolume(e.NewValue / 100); value.Text = $"{e.NewValue:0}%"; };
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        row.Children.Add(slider);
        value.HorizontalAlignment = HorizontalAlignment.Right;
        row.Children.Add(value.At(1));
        var mute = SwitchRow("静音", "不再接收对方的声音", C.Muted, C.SetMuted, out var toggle);
        var hostMute = SwitchRow("被控端静音", C.IsPhone ? "只关掉手机的扬声器，这里照常有声音" : "只关掉对方电脑的扬声器，画面声音照常播放", C.MuteHost, C.SetMuteHost, out _);
        _panelRefresh.Add(() => { slider.IsEnabled = !C.Muted; toggle.IsChecked = C.Muted; });
        return Ui.Column(8, Head("声音"), row, mute, hostMute);
    }

    private StackPanel KeysPanel()
    {
        var g = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition());
        void Put(params (string Text, string? Right, Action Run)[] items)
        {
            for (int i = 0; i < items.Length; i++)
            {
                if (i % 2 == 0) g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                g.Children.Add(Tile(items[i].Text, items[i].Right, items[i].Run).At(i % 2, i / 2));
            }
        }
        if (C.IsPhone)
            Put(("返回", null, () => C.Session?.SystemAction(1)), ("主页", null, () => C.Session?.SystemAction(2)), ("最近任务", null, () => C.Session?.SystemAction(3)),
                ("通知", null, () => C.Session?.SystemAction(4)), ("锁定屏幕", null, () => C.Session?.SystemAction(5)));
        else
        {
            // Two of them are power actions, which the other side may not allow.
            bool power = C.Session?.Caps.Power == true;
            var keys = new List<(string, string?, Action)>();
            if (power) keys.Add(("任务管理器", null, () => C.Session?.Power("taskManager")));
            keys.AddRange([("开始菜单", "Win", () => C.Chord(0x5B)), ("切换窗口", "Alt+Tab", () => C.Chord(0xA4, 0x09)),
                ("显示桌面", "Win+D", () => C.Chord(0x5B, 0x44)), ("关闭窗口", "Alt+F4", () => C.Chord(0xA4, 0x73))]);
            if (power) keys.Add(("锁定", "Win+L", () => C.Session?.Power("lock")));
            keys.AddRange([("复制", "Ctrl+C", () => C.Chord(0xA2, 0x43)), ("粘贴", "Ctrl+V", () => C.Chord(0xA2, 0x56))]);
            Put(keys.ToArray());
        }
        var box = new TextBox { PlaceholderText = "用自己的输入法写字，按回车发送" };
        AutomationProperties.SetName(box, "发送文字到对方");
        box.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter || box.Text == "") return;
            e.Handled = true;
            C.Session?.SendText(box.Text);
            box.Text = "";
        };
        var p = Ui.Column(12, Head(C.IsPhone ? "手机按键" : "快捷键"), g);
        if (!C.IsPhone && C.Session?.Caps.Power == true) p.Children.Add(Ui.Text("Windows 不允许远程发送 Ctrl+Alt+Del，任务管理器可以代替它。", "Text12Soft", TextWrapping.Wrap));
        p.Children.Add(box);
        return p;
    }

    private StackPanel FilePanel()
    {
        var list = Ui.Column(8);
        var watched = new List<Transfer>();
        void Fill()
        {
            foreach (var t in watched) t.Changed -= Fill;
            watched.Clear();
            list.Children.Clear();
            foreach (var t in Hub.Transfers.Where(t => t.DeviceId == C.Device?.Id || t.Device == C.Name).Take(3))
            {
                watched.Add(t);
                t.Changed += Fill;
                var line = new ProgressLine();
                string state = t.State switch { TransferState.Done => "已送达", TransferState.Failed => t.Error ?? "失败", TransferState.Canceled => "已取消", TransferState.Waiting => "排队中", _ => $"{t.Part * 100:0}%" };
                var g = new Grid { ColumnSpacing = 8 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.Children.Add(Ui.Text(t.Name, "Text13"));
                g.Children.Add(Ui.Text(state, "Text12Soft").At(1));
                var c = Ui.Column(4, g);
                if (t.Live) { line.Part = t.Part; c.Children.Add(line); }
                list.Children.Add(c);
            }
        }
        Fill();
        System.Collections.Specialized.NotifyCollectionChangedEventHandler changed = (_, _) => Fill();
        Hub.Transfers.CollectionChanged += changed;
        _panelClosed = () => { Hub.Transfers.CollectionChanged -= changed; foreach (var t in watched) t.Changed -= Fill; };
        var pick = Ui.Button("PrimaryButton", "选择文件", () => Hub.Do("打不开文件选择", async () =>
        {
            var files = await Pick.FilesAsync(_view.Chrome.Hwnd);
            if (files.Count > 0 && C.Device is { } d) Hub.Send(d, files);
        }));
        pick.HorizontalAlignment = HorizontalAlignment.Stretch;
        return Ui.Column(12, Ui.Column(0, Head("发送文件到" + C.Name), Ui.Text("也可以把文件直接拖到画面上。", "Text12Soft")), pick, list);
    }

    private StackPanel MonitorPanel()
    {
        var p = Ui.Column(8, Head("在哪块显示器上全屏"));
        foreach (var m in Monitors.All())
            p.Children.Add(Tile(m.Name + (m.Primary ? "，主屏" : ""), $"{m.Width}×{m.Height}", () => _view.SetFullScreen(true, m.Device)));
        if (_view.Chrome.FullScreen) p.Children.Add(Tile("退出全屏", null, () => _view.SetFullScreen(false)));
        p.Children.Add(Tile("打开 Windows 显示设置", null, () => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:display") { UseShellExecute = true }), glyph: "\uE7F4"));
        return p;
    }

    private Grid FullControlRow()
    {
        string id = C.Device?.Id ?? "";
        Switch toggle = null!;
        var row = SwitchRow("完整控制", "手势实时跟手，微信、QQ 也能操作。手机要打开 USB 调试并连着这台电脑", Hub.Store.Value.FullControl.Contains(id), on =>
        {
            if (on) Try().Watch("full control");
            else { Hub.Store.Value.FullControl.Remove(id); Hub.Store.Touch(); _view.Say("下次连接不再自动开启，手机重启后失效"); }
        }, out toggle);
        return row;

        async Task Try()
        {
            toggle.IsEnabled = false;
            _view.Say("正在开启完整控制");
            var r = await _view.EnableFullControlAsync();
            toggle.IsEnabled = true;
            if (!r.Ok) toggle.IsChecked = false;
        }
    }

    private StackPanel MorePanel()
    {
        var p = Ui.Column(8,
            Tile("截图", null, () => { ClosePanel(); _view.TakeSnapshot(); }, glyph: "\uE722"),
            Tile(C.Recorder == null ? "录像" : "停止录像", null, () => { ClosePanel(); _view.ToggleRecording(); }, glyph: C.Recorder == null ? "\uE714" : "\uE71A"),
            Tile("选择全屏显示器", null, () => Open("monitors"), glyph: "\uE7F4"));
        if (!_view.OwnWindow) p.Children.Add(Tile("移到独立窗口", null, () => { ClosePanel(); _view.RequestPopOut(); }, glyph: "\uE8A7"));
        if (C.IsPhone)
        {
            p.Children.Add(Tile("手机按键", null, () => Open("keys"), glyph: "\uE8EA"));
            p.Children.Add(FullControlRow());
        }
        if (C.Session?.Caps.Power == true && !C.IsPhone) p.Children.Add(Tile("电源", null, () => Open("power"), glyph: "\uE7E8"));
        var top = SwitchRow("窗口置顶", null, _view.Chrome.OnTop, v => _view.Chrome.OnTop = v, out var topSwitch);
        topSwitch.IsEnabled = !_view.Chrome.FullScreen;
        p.Children.Add(top);
        p.Children.Add(SwitchRow("性能信息", null, Hub.Settings.ShowStats, _ => _view.ToggleStats(), out _));
        if (C.Session?.Caps.Power != false) p.Children.Add(SwitchRow("断开后锁定", "会话结束后自动锁上对方电脑", C.LockOnEnd, C.SetLockOnEnd, out _));
        Slider opacity = null!;
        p.Children.Add(SwitchRow("小窗模式", "置顶，可拖动边缘调整大小", _view.Small, v =>
        {
            _view.SetSmall(v);
            opacity.IsEnabled = v;
            // The window has another size now, so the panel must find its button again.
            DispatcherQueue.TryEnqueue(() => { ClosePanel(false); UpdateLayout(); Open("more"); });
        }, out _));
        opacity = new Slider { Minimum = 30, Maximum = 100, Value = _view.SmallOpacity * 100, StepFrequency = 1, Width = 140, IsEnabled = _view.Small };
        AutomationProperties.SetName(opacity, "小窗不透明度");
        var amount = Ui.Text($"{_view.SmallOpacity * 100:0}%", "Text12Soft");
        opacity.ValueChanged += (_, e) => { _view.SetSmallOpacity(e.NewValue / 100); amount.Text = $"{e.NewValue:0}%"; };
        p.Children.Add(Block("小窗不透明度", Ui.Row(8, opacity, amount)));
        return p;
    }

    private StackPanel PowerPanel()
    {
        var p = Ui.Column(8);
        void Choices()
        {
            p.Children.Clear();
            p.Children.Add(Head($"{C.Name}的电源"));
            p.Children.Add(Tile("锁定", null, () => { C.Session?.Power("lock"); ClosePanel(); _view.Say("已锁定"); }, glyph: "\uE72E"));
            p.Children.Add(Tile("睡眠", null, () => Confirm("睡眠", "sleep", "连接会断开，之后可以在设备页唤醒它。"), glyph: "\uE708"));
            p.Children.Add(Tile("重新启动", null, () => Confirm("重新启动", "restart", "没有保存的内容会丢失。"), glyph: "\uE777"));
            p.Children.Add(Tile("关机", null, () => Confirm("关机", "shutdown", "没有保存的内容会丢失。关机后只能用网络唤醒或电源键打开。"), glyph: "\uE7E8"));
        }
        void Confirm(string word, string action, string note)
        {
            p.Children.Clear();
            var back = Ui.Button("PlainButton", "取消", Choices);
            var go = Ui.Button("StopButton", word, () => { C.Session?.Power(action); ClosePanel(); _view.Say($"已让{C.Name}{word}"); });
            back.HorizontalAlignment = go.HorizontalAlignment = HorizontalAlignment.Stretch;
            var row = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(back);
            row.Children.Add(go.At(1));
            p.Children.Add(Ui.Text($"让{C.Name}{word}？", "Text15Strong", TextWrapping.Wrap));
            p.Children.Add(Ui.Text(note, "Text13Soft", TextWrapping.Wrap));
            p.Children.Add(row);
            Moves.Enter(p, new Vector3(0, 6, 0));
            back.Loaded += (_, _) => back.Focus(FocusState.Programmatic);
        }
        Choices();
        ConfirmForShot = () => Confirm("重新启动", "restart", "没有保存的内容会丢失。");
        return p;
    }

    /// <summary>Lets the screenshot harness open the confirmation without a click.</summary>
    internal Action? ConfirmForShot { get; private set; }
}
