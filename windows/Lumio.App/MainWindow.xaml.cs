using System.Numerics;
using Lumio.App.Controls;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Session;
using Lumio.App.Theme;
using Lumio.App.Views;
using Lumio.Core;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace Lumio.App;

public sealed partial class MainWindow : Window
{
    private static readonly (string Key, string Title, string Glyph)[] Items =
        [("devices", "设备", "\uE975"), ("files", "文件", "\uE8B7"), ("settings", "设置", "\uE713")];

    private readonly Hub _hub;
    private readonly Dictionary<string, FrameworkElement> _pages = [];
    private readonly Dictionary<string, Button> _rail = [];
    private readonly SlideMark _mark;
    private readonly NoticeBar _notice = new();
    private string _page = "";
    private PairingSheet? _pairing;
    private SessionView? _session;
    private SessionView? _spare;
    private Task _closing = Task.CompletedTask;
    private bool _hostNoticed;
    private const int PrivacyHotkeyId = 0x7001;
    /// <summary>Finishes after the last closed session has released its presenter and connections.</summary>
    internal Task Closing => _closing;
    private FrameworkElement? _origin;
    private Placement? _beforeSession;

    public WindowChrome Chrome { get; }
    public DevicesPage Devices { get; }
    public FilesPage Files { get; }
    public SettingsPage Settings { get; }
    public SessionView? Session => _session;
    public bool AllowClose { get; set; }
    /// <summary>Asked when the user closes the window while the app should stay in the tray.</summary>
    public event Action? HiddenToTray;
    public event Action? VisibilityChanged2;

    public MainWindow(Hub hub)
    {
        _hub = hub;
        InitializeComponent();
        Chrome = new WindowChrome(this, 880, 600);
        Chrome.Hotkey += id => { if (id == PrivacyHotkeyId) FirePrivacyHotkey(); };
        if (!Native.RegisterHotKey(Chrome.Hwnd, PrivacyHotkeyId, Shortcuts.ModCtrl | Shortcuts.ModAlt | Shortcuts.NoRepeat, 0x50))
            Log.Info("hotkey Ctrl+Alt+P for privacy is in use by another program");
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;

        Devices = new DevicesPage(hub, this);
        Files = new FilesPage(hub, this);
        Settings = new SettingsPage(hub, this);
        _pages["devices"] = Devices;
        _pages["files"] = Files;
        _pages["settings"] = Settings;
        foreach (var p in _pages.Values) { p.Visibility = Visibility.Collapsed; Pages.Children.Add(p); }
        Notices.Children.Add(_notice);

        foreach (var (key, title, glyph) in Items)
        {
            var b = Ui.Button("RailButton", Ui.Row(12, Ui.Icon(glyph), new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center }), () => Go(key), title);
            _rail[key] = b;
            Rail.Children.Add(b);
        }
        _mark = new SlideMark(RailMark, true, 1.5f, "Teal");
        Rail.SizeChanged += (_, _) => PlaceMark(false);

        // The registered combination or the covers themselves, whichever saw the keys.
        HostPrivacy.Lifted += () => hub.Ui(() => hub.Say("隐私屏已关闭"));
        hub.Noticed += n =>
        {
            // The word appears where the person is, which may be a session in a window of its own.
            if (SessionWindow.Nearest(OnScreen) is { } own) own.Say(n.Text, n.Action, n.Run);
            else if (_session is not { Leaving: false }) { _notice.Show(n); if (n.Keep && (!OnScreen || AfterSession != null)) _missed = n; }
            else _session.Say(n.Text, n.Action, n.Run);
        };
        hub.SessionsChanged += ShowLive;
        hub.HostChanged += ShowLive;
        hub.SettingsChanged += ApplyTheme;
        hub.PairingRequested += OnPairing;
        Root.ActualThemeChanged += (_, _) => PaintCaption();
        AppWindow.Closing += OnClosing;
        VisibilityChanged2 += ShowMissed;
        AppWindow.Changed += (_, e) => { if (e.DidVisibilityChange || e.DidPresenterChange) VisibilityChanged2?.Invoke(); };
        Activated += (_, _) => VisibilityChanged2?.Invoke();
        AddKeys();
        ApplyTheme();
        ShowLive();
    }

    public FrameworkElement View => Root;
    /// <summary>True when a person can see this window now.</summary>
    public bool OnScreen => AppWindow.IsVisible && !Chrome.Minimized;

    // ---------------------------------------------------------------- navigation

    public string Page => _page;

    public void Go(string page)
    {
        if (!_pages.ContainsKey(page) || page == _page) return;
        if (_pages.TryGetValue(_page, out var old)) Moves.Exit(old, new Vector3(0, 0, 0));
        bool first = _page == "";
        _page = page;
        var now = _pages[page];
        if (first) { now.Visibility = Visibility.Visible; }
        else Moves.Enter(now, new Vector3(0, 10, 0), TimeSpan.FromMilliseconds(60));
        foreach (var (key, b) in _rail)
        {
            b.Style = Look.Style(key == page ? "RailButtonOn" : "RailButton");
            AutomationProperties.SetItemStatus(b, key == page ? "已选中" : "");
        }
        PlaceMark(!first);
        (now as IPage)?.Shown();
    }

    private void PlaceMark(bool animate)
    {
        if (!_rail.TryGetValue(_page, out var b) || b.ActualHeight == 0) return;
        double y = b.TransformToVisual(Rail).TransformPoint(default).Y;
        _mark.MoveTo(y + 10, b.ActualHeight - 20, animate);
    }

    private void AddKeys()
    {
        void Key(VirtualKey k, VirtualKeyModifiers m, Action run)
        {
            var a = new KeyboardAccelerator { Key = k, Modifiers = m };
            a.Invoked += (_, e) => { if (_session != null) return; e.Handled = true; run(); };
            Root.KeyboardAccelerators.Add(a);
        }
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        Key(VirtualKey.Number1, VirtualKeyModifiers.Control, () => Go("devices"));
        Key(VirtualKey.Number2, VirtualKeyModifiers.Control, () => Go("files"));
        Key(VirtualKey.Number3, VirtualKeyModifiers.Control, () => Go("settings"));
        Key(VirtualKey.F, VirtualKeyModifiers.Control, () => { Go("devices"); Devices.FocusSearch(); });
        Key(VirtualKey.F5, VirtualKeyModifiers.None, () => Devices.Search());
    }

    // ---------------------------------------------------------------- live block in the rail

    private void ShowLive()
    {
        _session?.Redraw();
        RailLive.Children.Clear();
        void Block(string name, string note, string button, Action stop)
        {
            var text = Ui.Column(0, Ui.Text(name, "Text13Strong"), Ui.Text(note, "Text12Soft"));
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(12, 0, 8, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new LiveDot());
            row.Children.Add(text.At(1));
            RailLive.Children.Add(new Border { Style = Look.Style("Hairline"), Margin = new Thickness(12, 0, 12, 12) });
            RailLive.Children.Add(row);
            var b = Ui.Button("GhostStopButton", "断开", stop, button);
            b.HorizontalAlignment = HorizontalAlignment.Left;
            b.Margin = new Thickness(20, 0, 0, 0);
            RailLive.Children.Add(b);
        }
        if (_hub.Node.Host is { Phase: HostPhase.Active } h)
        {
            Block(h.ViewerName ?? "其他设备", "正在查看这台电脑", "断开" + h.ViewerName, _hub.Node.DisconnectViewer);
            if (!_hostNoticed)
            {
                _hostNoticed = true;
                if (_session == null)
                    _hub.Say($"{h.ViewerName ?? "其他设备"} 正在{(_hub.Settings.AllowControl ? "控制" : "查看")}这台电脑", NoticeKind.Warning, "断开", _hub.Node.DisconnectViewer);
            }
        }
        else _hostNoticed = false;
        foreach (var s in _hub.Sessions.ToList())
            if (_session?.Controller != s) Block(s.Name, s.Phase == SessionPhase.Streaming ? "已连接" : "正在连接", "断开" + s.Name, () => s.CloseAsync().Watch("close session"));
    }

    // ---------------------------------------------------------------- pairing and host notices

    private void OnPairing(PairingRequest request)
    {
        if (!OnScreen || _session != null) return; // App shows the corner window instead
        ShowPairing(request);
    }

    public void ShowPairing(PairingRequest request)
    {
        _pairing?.Dismiss();
        var sheet = new PairingSheet(request, _hub);
        _pairing = sheet;
        Sheets.Children.Add(sheet);
        sheet.Gone += () => { Sheets.Children.Remove(sheet); if (_pairing == sheet) _pairing = null; };
        sheet.Open();
    }

    // ---------------------------------------------------------------- sessions

    /// <summary>Opens a remote screen. It grows out of the given device screen when there is one.</summary>
    public void Connect(string target, StreamMode mode, DeviceScreen? from, bool fullScreen = false)
    {
        if (_hub.Device(target) is { } known && _hub.SessionOf(known.Id) is { } running)
        {
            if (running == _session?.Controller) Chrome.BringForward(); else SessionWindow.Find(running)?.Chrome.BringForward();
            return;
        }
        var controller = new SessionController(_hub, target, mode);
        _hub.Sessions.Add(controller);
        if (_session != null || _hub.Store.Value.SessionsInOwnWindow)
        {
            SessionWindow.Open(_hub, controller, this, from?.Picture, fullScreen);
            return;
        }
        SessionView view;
        if (_spare != null)
        {
            // Reuse the one embedded view: a removed WinUI subtree stays referenced by the XAML host for good.
            view = _spare;
            _spare = null;
            view.Leaving = false;
            view.Reuse(controller);
        }
        else
        {
            view = new SessionView(_hub, controller, Chrome, false);
            view.CloseRequested += () => EndSession(view);
            view.PopOutRequested += () => PopOut(view);
            view.Grown += () => { if (_session == view && !view.Leaving) { Home.Visibility = Visibility.Collapsed; Rise(); } };
        }
        _session = view;
        _origin = from?.Sheet;
        _beforeSession = Chrome.Remember();
        SessionLayer.Children.Add(view);
        view.UpdateLayout();
        view.Attach(this);
        Rect? start = _origin == null ? null : RectOf(_origin);
        if (_origin != null) Moves.Visual(_origin).Opacity = 0;
        Sink(true);
        view.Grow(start, from?.Picture, from?.Picture == null ? null : from.Sheet.ActualWidth / from.Sheet.ActualHeight);
        PaintCaption();
        controller.Start(view.MonitorSize());
        if (fullScreen) view.SetFullScreen(true);
        ShowLive();
    }

    /// <summary>The page steps back a little while a screen comes forward, and returns when it goes home.</summary>
    private void Sink(bool away)
    {
        if (Moves.Reduced) return;
        var v = Moves.Visual(Home);
        v.CenterPoint = new((float)Home.ActualWidth / 2, (float)Home.ActualHeight / 2, 0);
        var far = new Vector3(0.94f, 0.94f, 1);
        v.StopAnimation("Scale");
        v.Scale = away ? Vector3.One : far;
        Moves.Morph(v, "Scale", away ? far : Vector3.One);
        v.StopAnimation("Opacity");
        v.Opacity = away ? 1 : 0;
        Moves.Fade(v, away ? 0.35f : 1, TimeSpan.FromMilliseconds(260));
    }

    private void Rise() { var v = Moves.Visual(Home); v.StopAnimation("Scale"); v.StopAnimation("Opacity"); v.Scale = Vector3.One; v.Opacity = 1; }

    /// <summary>Where the element is at rest: a scale that is still moving does not count.</summary>
    private Rect RectOf(FrameworkElement e) => e.TransformToVisual(Root).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight));

    private async void EndSession(SessionView view)
    {
        if (view != _session || view.Leaving) return;
        view.Leaving = true;
        view.EndSmall();
        if (Chrome.FullScreen) Chrome.SetFullScreen(false);
        Chrome.Aspect = 0;
        Chrome.OnTop = false;
        Chrome.SetMinimum(880, 600);
        if (_beforeSession is { Maximized: false } p) AppWindow.MoveAndResize(new(p.X, p.Y, p.Width, p.Height));
        Home.Visibility = Visibility.Visible;
        Home.UpdateLayout();
        Sink(false);
        var closing = view.Controller.CloseAsync();
        _closing = closing;
        Rect? back = _origin is { IsLoaded: true, ActualWidth: > 0 } && _page == "devices" ? RectOf(_origin) : null;
        await view.Shrink(back);
        SessionLayer.Children.Remove(view);
        view.Release();
        _spare = view;
        if (_origin != null) Moves.Visual(_origin).Opacity = 1;
        _session = null;
        Devices.NoteShown();
        _origin = null;
        SetTitleBar(TitleBar);
        PaintCaption();
        ShowLive();
        _rail[_page].Focus(FocusState.Programmatic);
        (var after, AfterSession) = (AfterSession, null);
        after?.Invoke();
        await closing;
    }

    private void PopOut(SessionView view)
    {
        if (view != _session) return;
        var c = view.Controller;
        view.EndSmall();
        // While the view still listens, or its strip would stay hidden for the next session.
        if (Chrome.FullScreen) Chrome.SetFullScreen(false);
        Home.Visibility = Visibility.Visible;
        view.Release();
        SessionLayer.Children.Remove(view);
        _spare = view;
        _session = null;
        Devices.NoteShown();
        if (_origin != null) Moves.Visual(_origin).Opacity = 1;
        _origin = null;
        Chrome.Aspect = 0;
        Chrome.OnTop = false;
        Chrome.SetMinimum(880, 600);
        if (_beforeSession is { Maximized: false } p) AppWindow.MoveAndResize(new(p.X, p.Y, p.Width, p.Height));
        SetTitleBar(TitleBar);
        PaintCaption();
        SessionWindow.Open(_hub, c, this, null, false);
        ShowLive();
    }

    // ---------------------------------------------------------------- window

    public void ApplyTheme()
    {
        Root.RequestedTheme = _hub.Settings.Theme switch { "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        Moves.AppReduced = _hub.Settings.ReduceMotion || _hub.Settings.Motion == "reduced";
        Moves.FollowSystem = _hub.Settings.Motion == "system";
        PaintCaption();
    }

    private void PaintCaption()
    {
        var bar = AppWindow.TitleBar;
        bool session = _session != null;
        bar.PreferredHeightOption = session ? TitleBarHeightOption.Standard : TitleBarHeightOption.Tall;
        var theme = session ? ElementTheme.Dark : Root.ActualTheme;
        var ink = Look.Color("Ink", theme);
        var hover = Look.Color("Hover", theme);
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = ink;
        bar.ButtonInactiveForegroundColor = Look.Color("InkFaint", theme);
        bar.ButtonHoverBackgroundColor = hover;
        bar.ButtonPressedBackgroundColor = Look.Color("Press", theme);
        Tray.UseDarkMenus(theme == ElementTheme.Dark);
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        _hub.Store.Value.Main = _beforeSession != null && _session != null ? _beforeSession : Chrome.Remember();
        _hub.Store.Touch();
        if (AllowClose) return;
        e.Cancel = true;
        // One click is enough: the session ends, then the window goes where it goes without a session.
        if (_session is { } view) { if (view.Leaving) return; AfterSession = Leave; EndSession(view); return; }
        Leave();
    }

    /// <summary>What to do once the session that is ending has gone.</summary>
    internal Action? AfterSession { get; set; }

    private void Leave()
    {
        if (_hub.Settings.CloseToTray) { AppWindow.Hide(); HiddenToTray?.Invoke(); }
        else ((App)Application.Current).Quit();
    }

    /// <summary>Said while no window was open, for example how a recording ended.</summary>
    private Notice? _missed;

    private void ShowMissed()
    {
        if (!OnScreen || AfterSession != null || _missed is not { } missed) return;
        _missed = null;
        _notice.Show(missed);
    }

    public void OpenFromTray()
    {
        Chrome.BringForward();
        VisibilityChanged2?.Invoke();
    }

    /// <summary>Ctrl+Alt+P always ends the host's privacy screen while somebody is watching.</summary>
    internal void FirePrivacyHotkey()
    {
        HostPrivacy.ForceOff();
    }
}

/// <summary>Told when the page comes into view.</summary>
public interface IPage { void Shown(); }
