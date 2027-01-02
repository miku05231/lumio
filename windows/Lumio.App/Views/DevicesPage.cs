using System.Numerics;
using Lumio.App.Controls;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Theme;
using Lumio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Lumio.App.Views;

/// <summary>Devices stand side by side on one line, each as wide as its own screen, like on a shelf.</summary>
public sealed partial class ShelfPanel : Panel
{
    private const double Gap = 32, RowGap = 32;

    private IEnumerable<(List<UIElement> Row, double Height)> Rows(double width)
    {
        var row = new List<UIElement>();
        double x = 0, h = 0;
        foreach (var c in Children)
        {
            double w = c.DesiredSize.Width;
            if (row.Count > 0 && x + w > width + 0.5) { yield return (row, h); row = []; (x, h) = (0, 0); }
            row.Add(c);
            x += w + Gap;
            h = Math.Max(h, c.DesiredSize.Height);
        }
        if (row.Count > 0) yield return (row, h);
    }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size available)
    {
        double width = double.IsInfinity(available.Width) ? 800 : available.Width;
        foreach (var c in Children) c.Measure(new(width, double.PositiveInfinity));
        var rows = Rows(width).ToList();
        return new(width, rows.Sum(r => r.Height) + RowGap * Math.Max(0, rows.Count - 1));
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size final)
    {
        double y = 0;
        foreach (var (row, height) in Rows(final.Width))
        {
            double x = 0;
            foreach (var c in row) { c.Arrange(new(x, y, c.DesiredSize.Width, height)); x += c.DesiredSize.Width + Gap; }
            y += height + RowGap;
        }
        return final;
    }
}

public sealed partial class DevicesPage : UserControl, IPage
{
    private readonly Hub _hub;
    private readonly MainWindow _window;
    private readonly TextBox _search = new() { PlaceholderText = "搜索，或输入 IP 地址", Width = 260, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _addressRow = new() { ColumnSpacing = 8, Visibility = Visibility.Collapsed };
    private readonly TextBlock _addressText = Ui.Text("", "Text15");
    private readonly Button _addressGo, _addressExtend;
    private readonly ThisComputer _me;
    private readonly ShelfPanel _cards = new();
    private readonly Dictionary<string, DeviceCard> _byId = [];
    private readonly TextBlock _count = Ui.Text("", "Text13Soft");
    private readonly Radar _miniRadar = new(18, 1) { Visibility = Visibility.Collapsed };
    private readonly Grid _empty = new() { MinHeight = 232, Visibility = Visibility.Collapsed };
    private readonly Radar _radar = new(168, 3);
    private readonly TextBlock _emptyTitle = Ui.Text("", "Text15Strong"), _emptyText = Ui.Text("", "Text13Soft", TextWrapping.Wrap);
    private readonly DispatcherTimer _searching = new() { Interval = TimeSpan.FromSeconds(4) };
    // Latest-screen previews are expensive to decode and upload. Only refresh them once the
    // devices page is actually on screen and has been resting for a moment, coalescing bursts.
    private readonly DispatcherTimer _pictures = new() { Interval = TimeSpan.FromMilliseconds(2400) };
    private string? _pendingPicture, _cameHome;
    private bool _appeared;

    public DevicesPage(Hub hub, MainWindow window)
    {
        (_hub, _window) = (hub, window);
        IsTabStop = false;
        _addressGo = Ui.Button("PrimaryButton", "连接", () => ConnectAddress(StreamMode.Mirror));
        _addressExtend = Ui.Button("PlainButton", "作为扩展屏", () => ConnectAddress(StreamMode.Extend));
        AutomationProperties.SetName(_search, "搜索设备，或输入 IP 地址直接连接");
        _search.TextChanged += (_, _) => Filter(true);
        _search.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && _addressRow.Visibility == Visibility.Visible) { e.Handled = true; ConnectAddress(StreamMode.Mirror); }
            else if (e.Key == VirtualKey.Enter && Visible().FirstOrDefault() is { } first) { e.Handled = true; first.Open(StreamMode.Mirror); }
            else if (e.Key == VirtualKey.Escape && _search.Text != "") { e.Handled = true; _search.Text = ""; }
        };

        var head = new Grid { MinHeight = 40 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = Ui.Text("设备", "Text28");
        AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        head.Children.Add(title);
        head.Children.Add(_search.At(1));

        for (int i = 0; i < 3; i++) _addressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 0 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        _addressText.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(_addressText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _addressRow.Children.Add(_addressText);
        _addressRow.Children.Add(_addressExtend.At(1));
        _addressRow.Children.Add(_addressGo.At(2));
        var address = new Border { Style = Look.Style("Panel"), Padding = new Thickness(20, 12, 12, 12), Child = _addressRow };
        _addressPanel = address;
        address.Visibility = Visibility.Collapsed;

        _me = new ThisComputer(hub);

        var near = new Grid { Margin = new Thickness(0, 28, 0, 12), ColumnSpacing = 8, MinHeight = 36 };
        for (int i = 0; i < 4; i++) near.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var nearTitle = Ui.Text("附近", "Text20");
        nearTitle.VerticalAlignment = _count.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(nearTitle, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        near.Children.Add(nearTitle);
        near.Children.Add(_count.At(1));
        _miniRadar.HorizontalAlignment = HorizontalAlignment.Right;
        near.Children.Add(_miniRadar.At(2));
        near.Children.Add(Ui.IconButton("\uE72C", "重新查找设备", Search).At(3));

        var words = Ui.Column(4, _emptyTitle, _emptyText);
        words.VerticalAlignment = VerticalAlignment.Center;
        words.MaxWidth = 380;
        _emptyRow = Ui.Row(32, _radar, words);
        _empty.Children.Add(_emptyRow);
        _radar.Active = false;

        Content = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled,
            Content = new StackPanel
            {
                Padding = new Thickness(28, 12, 36, 36),
                Children = { head, Spaced(address, 16), Spaced(_me, 20), near, _cards, _empty },
            },
        };
        _searching.Tick += (_, _) => { _searching.Stop(); _searchingNow = false; Update(); };
        hub.DevicesChanged += Update;
        hub.SessionsChanged += () => { foreach (var c in _byId.Values) c.Refresh(); };
        hub.Screens.Changed += id => hub.Ui(() =>
        {
            if (!_byId.TryGetValue(id, out var card)) return;
            // The picture that has just flown home belongs on its screen now, not in a few seconds.
            if (id == _cameHome) { _cameHome = null; card.LoadPicture(); return; }
            _pendingPicture = id;
            if (_window.Page == "devices" && _window.Session == null && _window.OnScreen) ArmPictures();
        });
        _pictures.Tick += (_, _) => ReloadPendingPicture();
        window.VisibilityChanged2 += UpdateThumbnail;
        window.VisibilityChanged2 += () => { if (_pendingPicture != null && _window.Page == "devices" && _window.Session == null && _window.OnScreen) ArmPictures(); };
        Loaded += (_, _) => { Update(); UpdateThumbnail(); };
    }

    private readonly Border _addressPanel;
    private readonly StackPanel _emptyRow;
    private bool _searchingNow;

    private static T Spaced<T>(T e, double top) where T : FrameworkElement { e.Margin = new Thickness(0, top, 0, 0); return e; }

    public ThisComputer Me => _me;
    public TextBox SearchBox => _search;
    public void FocusSearch() { _search.Focus(FocusState.Keyboard); _search.SelectAll(); }
    public void Shown() => Moves.AfterFrame(() => { Search(); UpdateThumbnail(); if (_pendingPicture != null) ArmPictures(); });

    /// <summary>Called when the devices page becomes visible again after a session with the given device.</summary>
    public void NoteShown(string? id) { _cameHome = id; UpdateThumbnail(); if (_pendingPicture != null) ArmPictures(); }

    private void ArmPictures() { _pictures.Stop(); _pictures.Start(); }

    private void ReloadPendingPicture()
    {
        _pictures.Stop();
        if (_pendingPicture is not { } id) return;
        if (_window.Page != "devices" || _window.Session != null || !_window.OnScreen) return;
        _pendingPicture = null;
        if (_byId.TryGetValue(id, out var card)) card.LoadPicture();
    }

    public DeviceScreen? ScreenOf(string target) => _byId.GetValueOrDefault(target)?.Screen;
    public DeviceCard? CardOf(string id) => _byId.GetValueOrDefault(id);
    public IEnumerable<DeviceCard> Visible() => _cards.Children.OfType<DeviceCard>();

    private void UpdateThumbnail() => _me.Live = _window.OnScreen && _window.Page == "devices" && _window.Session == null;

    public void Search()
    {
        _hub.Do("查找失败", () => { _hub.Node.Refresh(); return Task.CompletedTask; });
        _searchingNow = true;
        _searching.Stop();
        _searching.Start();
        Update();
    }

    // ---------------------------------------------------------------- list

    private void Update()
    {
        var devices = _hub.Node.Devices;
        foreach (var gone in _byId.Keys.Where(id => devices.All(d => d.Id != id)).ToList())
        {
            _cards.Children.Remove(_byId[gone]);
            _byId.Remove(gone);
        }
        foreach (var d in devices)
        {
            if (_byId.TryGetValue(d.Id, out var card)) card.Show(d);
            else
            {
                card = new DeviceCard(_hub, _window, d);
                _byId[d.Id] = card;
            }
        }
        Filter();
    }

    private void Filter(bool typing = false)
    {
        string q = _search.Text.Trim();
        bool address = LocalNet.LooksLikeAddress(q);
        var wanted = _byId.Values
            .Where(c => q == "" || address && c.Device.Address.StartsWith(q.Split(':')[0]) || c.Device.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                || c.Device.Id.Contains(q, StringComparison.OrdinalIgnoreCase) || Ui.KindName(c.Device.Kind).Contains(q))
            .OrderByDescending(c => c.Device.Online).ThenByDescending(c => c.Device.Trusted).ThenBy(c => c.Device.Kind).ThenBy(c => c.Device.Name, StringComparer.CurrentCulture).ToList();
        for (int i = 0; i < wanted.Count; i++)
        {
            int at = _cards.Children.IndexOf(wanted[i]);
            if (at == i) continue;
            bool fresh = at < 0;
            if (!fresh) _cards.Children.RemoveAt(at);
            _cards.Children.Insert(i, wanted[i]);
            // What is known at the start simply stands there. Only a device that turns up later shows that it is new.
            if (fresh && _appeared && !typing) Moves.Enter(wanted[i], new Vector3(0, 6, 0));
        }
        foreach (var c in wanted) Moves.GlideOnLayout(c, _appeared && !typing);
        while (_cards.Children.Count > wanted.Count) _cards.Children.RemoveAt(_cards.Children.Count - 1);
        if (wanted.Count > 0) _appeared = true;

        int online = _byId.Values.Count(c => c.Device.Online);
        _count.Text = _byId.Count == 0 ? "" : q != "" ? $"找到 {wanted.Count} 台" : $"{online} 台在线";
        bool nothing = wanted.Count == 0 && !(address && q != "");
        _empty.Visibility = nothing ? Visibility.Visible : Visibility.Collapsed;
        bool byWord = q != "" && _byId.Count > 0;
        _radar.Active = nothing && !byWord;
        _radar.Visibility = byWord ? Visibility.Collapsed : Visibility.Visible;
        _miniRadar.Visibility = _searchingNow && !nothing ? Visibility.Visible : Visibility.Collapsed;
        _miniRadar.Active = _searchingNow && !nothing;
        _emptyTitle.Text = byWord ? $"没有叫“{q}”的设备" : "正在找同一网络里的设备";
        _emptyText.Text = byWord ? "换个名字试试，或直接输入对方的 IP 地址。" : "在另一台电脑或手机上打开流光，它会自己出现在这里。";

        ShowAddress(address ? q : null);
    }

    private void ShowAddress(string? q)
    {
        _addressPanel.Visibility = _addressRow.Visibility = q == null ? Visibility.Collapsed : Visibility.Visible;
        if (q == null) return;
        string? problem = LocalNet.Problem(q);
        _addressText.Style = Look.Style(problem == null ? "Text15" : "Text13Amber");
        _addressText.Text = problem ?? $"连接到 {q}";
        _addressGo.Visibility = _addressExtend.Visibility = problem == null ? Visibility.Visible : Visibility.Collapsed;
        _addressPanel.MinHeight = 62;
    }

    private void ConnectAddress(StreamMode mode)
    {
        string q = _search.Text.Trim();
        if (LocalNet.Problem(q) is { } problem) { _hub.Say(problem, NoticeKind.Warning); return; }
        var known = _byId.Values.FirstOrDefault(c => c.Device.Address == q.Split(':')[0] && (!q.Contains(':') || q.EndsWith(":" + c.Device.Port)));
        _search.Text = "";
        _window.Connect(known?.Device.Id ?? q, mode, known?.Screen);
    }
}

/// <summary>The wide panel for this computer: live picture, name, state, id and the hosting switch.</summary>
public sealed partial class ThisComputer : UserControl
{
    private readonly Hub _hub;
    private readonly DeviceScreen _screen = new(DeviceKind.Pc);

    /// <summary>The wide lit screen at the top of the devices page.</summary>
    public DeviceScreen Screen => _screen;
    private readonly TextBlock _name = Ui.Text("", "Text20");
    private readonly TextBlock _status = Ui.Text("", "Text13Soft", TextWrapping.Wrap);
    private readonly LiveDot _dot = new() { Visibility = Visibility.Collapsed };
    private readonly Button _stop;
    private readonly RollingText _numbers = new("Text13Soft") { Visibility = Visibility.Collapsed };
    private readonly Switch _switch = new();
    private readonly TextBlock _id = Ui.Text("", "Text15Strong"), _address = Ui.Text("", "Text13Soft");
    private readonly FontIcon _copyIcon = Ui.Icon("\uE8C8", 15);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _copied = new() { Interval = TimeSpan.FromSeconds(1.6) };
    /// <summary>The colours of the own screen fall softly on the panel around it.</summary>
    private readonly ScreenLight _light = new();
    private WriteableBitmap? _bitmap;
    private bool _busy;

    public ThisComputer(Hub hub)
    {
        _hub = hub;
        IsTabStop = false;
        _stop = Ui.Button("GhostStopButton", "断开", hub.Node.DisconnectViewer, "断开正在查看这台电脑的设备");
        _stop.Height = 30;
        AutomationProperties.SetName(_switch, "允许其他设备连接这台电脑");
        _switch.Flipped += on => hub.Do("切换失败", async () => { try { await hub.Node.SetHostingAsync(on); } finally { Show(); } });
        Typography.SetNumeralAlignment(_id, FontNumeralAlignment.Tabular);
        _id.CharacterSpacing = 20;

        var top = new Grid { ColumnSpacing = 12 };
        for (int i = 0; i < 3; i++) top.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 0 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        top.Children.Add(_name);
        var label = Ui.Text("允许连接", "Text13");
        label.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(label.At(1));
        top.Children.Add(_switch.At(2));

        _dot.Margin = new Thickness(0, 0, 8, 0);
        _stop.Margin = new Thickness(8, 0, 0, 0);
        var status = new Grid { MinHeight = 30, Margin = new Thickness(0, 4, 0, 0) };
        for (int i = 0; i < 3; i++) status.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        _status.VerticalAlignment = VerticalAlignment.Center;
        _status.MaxLines = 2;
        status.Children.Add(_dot);
        status.Children.Add(_status.At(1));
        status.Children.Add(_stop.At(2));

        var copy = Ui.Button("IconButton", _copyIcon, Copy, "复制设备号", "复制设备号");
        copy.Width = copy.Height = 32;
        _id.VerticalAlignment = _address.VerticalAlignment = VerticalAlignment.Center;
        var idRow = Ui.Row(4, _id, copy);
        idRow.Margin = new Thickness(0, 0, 0, 0);

        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.Children.Add(top);
        right.Children.Add(status.At(0, 1));
        right.Children.Add(_numbers.At(0, 2));
        right.Children.Add(Ui.Column(0, Ui.Text("设备号", "Text12Soft"), idRow, _address).At(0, 4));

        var grid = new Grid { ColumnSpacing = 24 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _screen.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(_screen);
        grid.Children.Add(right.At(1));
        grid.Margin = new Thickness(24, 24, 24, 20);
        Content = new Border { Style = Look.Style("Panel"), Padding = new Thickness(0), Child = new Grid { Children = { _light, grid } } };
        SizeChanged += (_, e) => _screen.Fit(e.NewSize.Width < 640 ? 216 : 320, 190);

        _timer.Tick += (_, _) => Shoot();
        _copied.Tick += (_, _) => { _copied.Stop(); _copyIcon.Glyph = "\uE8C8"; };
        hub.HostChanged += Show;
        hub.SettingsChanged += Show;
        Show();
    }

    /// <summary>Takes pictures only while true.</summary>
    public bool Live
    {
        set { if (value == _timer.IsEnabled) return; if (value) { _timer.Start(); Shoot(); } else _timer.Stop(); }
    }

    private void Copy()
    {
        var p = new DataPackage();
        p.SetText(_hub.Node.DeviceId);
        try { Clipboard.SetContent(p); }
        catch (System.Runtime.InteropServices.COMException e) { Log.Error("clipboard", e); _hub.Say("剪贴板正被别的程序占用，请再点一次", NoticeKind.Warning); return; }
        _copyIcon.Glyph = "\uE73E";
        _copied.Stop();
        _copied.Start();
    }

    private void Show()
    {
        var h = _hub.Node.Host;
        _name.Text = _hub.Node.DeviceName;
        _id.Text = _hub.Node.DeviceId;
        AutomationProperties.SetName(_id, "设备号 " + _hub.Node.DeviceId);
        _address.Text = (_hub.Parts.Demo ? "192.168.1.20" : LocalNet.Address()) is { } ip ? $"IP 地址 {ip}" : "没有连上网络";
        _switch.IsChecked = h.Phase != HostPhase.Off;
        bool live = h.Phase == HostPhase.Active;
        _dot.Visibility = _stop.Visibility = _numbers.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        _status.Style = Look.Style(h.Error != null ? "Text13Amber" : live ? "Text13Strong" : "Text13Soft");
        _status.Text = h.Error ?? h.Phase switch
        {
            HostPhase.Active => $"{h.ViewerName ?? "其他设备"}正在查看",
            HostPhase.Listening => "同一网络的设备可以连接，第一次需要你允许。",
            _ => "已关闭，其他设备看不到也连不上这台电脑。",
        };
        if (live && h.Format is { } f) _numbers.Text = $"{h.Fps:0} fps   {h.SentMbps:0.0} Mbps   {f.Width}×{f.Height}";
        _screen.Lit = _light.On = h.Phase != HostPhase.Off;
    }

    private async void Shoot()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var source = _hub.Parts.Thumbnail;
            var px = await Task.Run(source.Take);
            if (px == null) return;
            var (w, h) = source.Size;
            if (_bitmap == null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
            {
                _bitmap = new WriteableBitmap(w, h);
                _screen.SetPicture(_bitmap, w / (double)h);
            }
            using (var s = _bitmap.PixelBuffer.AsStream()) s.Write(px, 0, w * h * 4);
            _bitmap.Invalidate();
            _light.Take(px, w, h);
        }
        catch (Exception e) { Log.Error("thumbnail", e); _timer.Stop(); }
        finally { _busy = false; }
    }
}

/// <summary>A device: its screen, its name, and what can be done with it.</summary>
public sealed partial class DeviceCard : UserControl
{
    private readonly Hub _hub;
    private readonly MainWindow _window;
    private readonly Button _open;
    private readonly TextBlock _name = Ui.Text("", "Text15Strong"), _status = Ui.Text("", "Text13Soft");
    private readonly LiveDot _live = new() { Visibility = Visibility.Collapsed };
    private readonly Microsoft.UI.Xaml.Shapes.Ellipse _dot = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _statusRow;
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = 4, IsHitTestVisible = false };
    private readonly Border _drop;
    private readonly TextBlock _dropText = Ui.Text("松开发送", "Text13Strong");
    private bool _hover, _waking;

    public DeviceScreen Screen { get; }
    public RemoteDevice Device { get; private set; }

    public DeviceCard(Hub hub, MainWindow window, RemoteDevice device)
    {
        (_hub, _window, Device) = (hub, window, device);
        IsTabStop = false;
        Moves.Visual(_actions).Opacity = 0;
        Screen = new DeviceScreen(device.Kind);
        _open = Ui.Button("ScreenButton", Screen, () => { if (Device.Online) Open(StreamMode.Mirror); else Wake(); });
        _dropText.HorizontalAlignment = HorizontalAlignment.Center;
        _dropText.VerticalAlignment = VerticalAlignment.Center;
        _dropText.TextWrapping = TextWrapping.Wrap;
        _drop = new Border { Style = Look.Style("DropSheet"), Child = _dropText, Visibility = Visibility.Collapsed, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        // The name and the actions need some room, also under a narrow phone.
        Width = device.Kind switch { DeviceKind.Pc => 224, DeviceKind.Laptop => 224, DeviceKind.Tablet => 188, _ => 148 };
        Screen.Fit(Width, 134);
        var stage = new Grid { Height = 136, Children = { _open } };
        Screen.Children.Add(_drop);

        _statusRow = Ui.Row(8, _dot, _live, _status);
        _statusRow.VerticalAlignment = VerticalAlignment.Center;
        var second = new Grid { Height = 34, Margin = new Thickness(0, 4, 0, 0), Children = { _statusRow, _actions } };
        var root = new Grid { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), Children = { Ui.Column(0, stage, new Border { Height = 12 }, _name, second) } };
        Content = root;

        root.PointerEntered += (_, _) => { _hover = true; Reveal(); };
        root.PointerExited += (_, _) => { _hover = false; Reveal(); };
        root.GotFocus += (_, _) => Reveal();
        root.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(() => Reveal());
        root.RightTapped += (_, e) => { e.Handled = true; Menu().ShowAt(root, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(root) }); };
        root.KeyDown += OnKey;
        AllowDrop = true;
        DragOver += OnDragOver;
        DragLeave += (_, _) => ShowDrop(false);
        Drop += OnDrop;
        LoadPicture();
        Show(device);
    }

    public void LoadPicture() => Screen.LoadFrom(_hub.Screens, Device.Id);

    public void Show(RemoteDevice d)
    {
        // An online device is seen again every few seconds; that alone changes nothing on its card.
        bool same = (d.Online && Device.Online ? d with { LastSeen = Device.LastSeen } : d) == Device && _name.Text != "";
        Device = d;
        if (!same) { if (d.Online) _waking = false; Refresh(); }
    }

    public void Refresh()
    {
        var d = Device;
        bool session = _hub.SessionOf(d.Id) != null;
        _name.Text = d.Name;
        ToolTipService.SetToolTip(_name, $"{d.Name}\n{d.Id}\n{d.Address}\n{d.Os}");
        _status.Text = session ? "正在使用" : _waking ? "正在唤醒" : !d.Online ? (d.Mac != null ? "可唤醒  " : "离线  ") + Units.Ago(d.LastSeen) : !d.AcceptsSessions ? Asks ? "在线，连接时要对方同意" : "在线，没有允许连接" : d.Trusted ? "在线" : "在线，第一次连接要配对";
        _dot.Visibility = session ? Visibility.Collapsed : Visibility.Visible;
        _live.Visibility = session ? Visibility.Visible : Visibility.Collapsed;
        _dot.Style = Look.Style(d.Online && (d.AcceptsSessions || Asks) ? "TealDot" : "FaintDot");
        Screen.Lit = d.Online;
        AutomationProperties.SetName(_open, $"{d.Name}，{Ui.KindName(d.Kind)}，{_status.Text}。{(d.Online ? "连接" : "唤醒")}");
        BuildActions();
        Reveal();
    }

    private object? _built;

    private void BuildActions()
    {
        // A new button under a finger that is already down would lose the click.
        var wanted = (Device.Online, Device.Kind, Device.Trusted, Device.Mac != null, Device.Name);
        if (wanted.Equals(_built)) return;
        _built = wanted;
        _actions.Children.Clear();
        Button Small(string style, string text, Action run)
        {
            var b = Ui.Button(style, text, run, $"{text} {Device.Name}");
            b.Height = 32;
            b.Padding = new Thickness(12, 0, 12, 0);
            return b;
        }
        Button Icon(string glyph, string name, Action run) { var b = Ui.IconButton(glyph, name, run, 15); b.Width = 32; b.Height = 32; return b; }
        if (Device.Online)
        {
            _actions.Children.Add(Small("PrimaryButton", "连接", () => Open(StreamMode.Mirror)));
            if (Device.Kind is DeviceKind.Pc or DeviceKind.Laptop) _actions.Children.Add(Small("PlainButton", "扩展屏", () => Open(StreamMode.Extend)));
            if (Device.Trusted) _actions.Children.Add(Icon("\uE8E5", "发送文件给 " + Device.Name, PickFiles));
        }
        else if (Device.Mac != null) _actions.Children.Add(Small("PlainButton", "唤醒", Wake));
        Button more = null!;
        more = Icon("\uE712", Device.Name + " 的更多操作", () => Menu().ShowAt(more));
        _actions.Children.Add(more);
    }

    /// <summary>Shows the actions instead of the state while the card is pointed at or holds the keyboard focus.</summary>
    public void Reveal(bool force = false)
    {
        bool on = force || _hover || HasKeyboardFocus();
        if (on == _actions.IsHitTestVisible) return;
        _actions.IsHitTestVisible = on;
        Moves.Fade(_actions, on ? 1 : 0);
        Moves.Fade(_statusRow, on ? 0 : 1);
        var v = Moves.Movable(Screen);
        Moves.Settle(v, "Translation", new Vector3(0, on ? -4 : 0, 0));
    }

    private bool HasKeyboardFocus()
    {
        if (XamlRoot == null || FocusManager.GetFocusedElement(XamlRoot) is not Control c || c.FocusState != FocusState.Keyboard) return false;
        for (DependencyObject? o = c; o != null; o = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(o)) if (o == this) return true;
        return false;
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.F2: e.Handled = true; Rename(); break;
            case VirtualKey.Delete: e.Handled = true; Forget(); break;
            case VirtualKey.Application: e.Handled = true; Menu().ShowAt(this); break;
        }
    }

    private MenuFlyout Menu()
    {
        var m = new MenuFlyout { AreOpenCloseAnimationsEnabled = false };
        void Item(string text, string glyph, Action run, bool enabled = true)
        {
            var i = new MenuFlyoutItem { Text = text, Icon = Ui.Icon(glyph), IsEnabled = enabled };
            i.Click += (_, _) => run();
            m.Items.Add(i);
        }
        if (Device.Online)
        {
            Item("连接", "\uE8A7", () => Open(StreamMode.Mirror));
            if (Device.Kind is DeviceKind.Pc or DeviceKind.Laptop) Item("作为扩展屏连接", "\uE7F4", () => Open(StreamMode.Extend));
            Item("发送文件", "\uE8E5", PickFiles, Device.Trusted);
        }
        else Item("唤醒", "\uE7E8", Wake, Device.Mac != null);
        m.Items.Add(new MenuFlyoutSeparator());
        Item("重命名", "\uE8AC", Rename);
        Item("忘记这台设备", "\uE74D", Forget);
        return m;
    }

    /// <summary>A phone that shows nothing yet asks its owner when somebody connects.</summary>
    private bool Asks => Device.Kind is DeviceKind.Phone or DeviceKind.Tablet;

    public void Open(StreamMode mode)
    {
        if (_window.StillSameClick) return;
        if (!Device.AcceptsSessions && Device.Online && !Asks) { _hub.Say($"{Device.Name}没有允许连接，请在它上面打开开关", NoticeKind.Warning); return; }
        _window.Connect(Device.Id, mode, Screen);
    }

    private void Wake()
    {
        if (_window.StillSameClick) return;
        if (Device.Mac == null) { _hub.Say($"{Device.Name}不在线，也不支持远程唤醒", NoticeKind.Warning); return; }
        _waking = true;
        Refresh();
        _hub.Do("唤醒失败", async () =>
        {
            try { await _hub.Node.WakeAsync(Device.Id); }
            catch { _waking = false; Refresh(); throw; }
            await Task.Delay(TimeSpan.FromSeconds(45));
            if (_waking) { _waking = false; Refresh(); _hub.Say($"{Device.Name}没有醒来，请检查它是否开启了网络唤醒", NoticeKind.Warning); }
        });
    }

    private void PickFiles() => _hub.Do("打不开文件选择", async () =>
    {
        var files = await Pick.FilesAsync(_window.Chrome.Hwnd);
        if (files.Count > 0) _hub.Send(Device, files);
    });

    public async void Rename()
    {
        var box = new TextBox { Text = Device.Name, MaxLength = 40 };
        AutomationProperties.SetName(box, "新名称");
        box.SelectAll();
        if (await Ask.Show(XamlRoot, "重命名", box, "保存") && box.Text.Trim() is { Length: > 0 } name) _hub.Do("重命名失败", () => { _hub.Node.Rename(Device.Id, name); return Task.CompletedTask; });
    }

    public async void Forget()
    {
        var text = Ui.Text($"会从列表里移除{Device.Name}，下次连接要重新配对。", "Text13Soft", TextWrapping.Wrap);
        if (!await Ask.Show(XamlRoot, $"忘记{Device.Name}？", text, "忘记", true)) return;
        _hub.Do("移除失败", () => { _hub.Node.Forget(Device.Id); _hub.Screens.Remove(Device.Id); return Task.CompletedTask; });
    }

    // ---------------------------------------------------------------- drop files

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        bool ok = Device is { Online: true, Trusted: true };
        e.AcceptedOperation = ok ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.DragUIOverride.Caption = ok ? $"发送到{Device.Name}" : !Device.Online ? "设备不在线" : "要先连接一次完成配对";
        e.Handled = true;
        ShowDrop(ok);
    }

    public void ShowDrop(bool on)
    {
        _drop.Width = Screen.Sheet.ActualWidth;
        _drop.Height = Screen.Sheet.ActualHeight;
        if (on && _drop.Visibility == Visibility.Collapsed) Moves.Enter(_drop, Vector3.Zero);
        else if (!on) Moves.Exit(_drop, Vector3.Zero);
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        ShowDrop(false);
        e.Handled = true;
        var hold = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            _hub.Send(Device, items.Select(i => i.Path).Where(p => p != "").ToList());
        }
        catch (Exception x) { Log.Error("drop", x); _hub.Say("读不到拖入的文件", NoticeKind.Warning); }
        finally { hold.Complete(); }
    }
}
