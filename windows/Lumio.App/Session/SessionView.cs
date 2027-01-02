using System.Numerics;
using Lumio.App.Controls;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Theme;
using Lumio.Core;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace Lumio.App.Session;

/// <summary>A remote screen: picture, states over it, dock, panels and statistics. Fills its window.</summary>
public sealed partial class SessionView : UserControl
{
    private const double Strip = 32;
    private readonly Hub _hub;
    private readonly WindowChrome _chrome;
    private readonly bool _own;
    private readonly RowDefinition _stripRow = new() { Height = new GridLength(Strip) };
    private readonly Grid _body = new() { Style = Look.Style("SessionBack") };
    private readonly Grid _strip = new() { Style = Look.Style("SessionStrip") };
    private readonly TextBlock _stripName = Ui.Text("", "Text13Strong"), _stripNote = Ui.Text("", "Text12Soft");
    private readonly LiveDot _stripDot = new();
    private readonly Grid _stage = new();
    private readonly Grid _picture = new();
    private readonly Border _idle = new() { Style = Look.Style("SessionIdle") }, _idleFrom = new();
    private readonly Image _still = new() { Stretch = Stretch.Uniform };
    private readonly InputSurface _surface = new();
    // Dark enough that soft text over any remote picture stays above 4.5:1 (even a pure white one).
    private readonly Border _veil = new() { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xD9, 5, 10, 11)) };
    private readonly Grid _card = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(24) };
    private readonly Border _hint = new() { Style = Look.Style("Pill"), Padding = new Thickness(16, 9, 16, 9), VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(16, 16, 16, 56), Visibility = Visibility.Collapsed };
    private readonly StatsLine _stats = new();
    private readonly SessionDock _dock;
    private readonly RecordingPill _recording;
    private readonly AdviceCard _advice;
    private SessionAdvisor _advisor = new();
    private bool _streamed;
    private readonly DispatcherTimer _hintTimer = new();
    private readonly TextBlock _dropText = Ui.Text("松开发送文件", "Text20");
    private readonly Border _drop;
    private KeyboardHook? _hook;
    private GamepadPump? _pads;
    private SessionHotkeys? _hotkeys;
    private Placement? _beforeSmall;
    private bool _topBeforeSmall, _bossed;
    private IVideoPresenter? _bound;
    private volatile bool _capturing;
    private volatile bool _systemKeys;
    // Keys pressed on the other side, modifiers held only here after a shortcut, and keys that Windows sees as well.
    private readonly Dictionary<ushort, ushort> _down = [], _held = [];
    private readonly HashSet<ushort> _passed = [];
    private double _aspect;
    private bool _firstFrame, _released, _fitted, _restarting, _growing, _guessed;
    /// <summary>Counts the ways in and out. The notice that one has ended may come when the next one is already under way.</summary>
    private int _way;
    private string _cardKey = "";
    /// <summary>The waiting card on screen. New words go into it, so that nothing blinks and the radar goes on.</summary>
    private (StackPanel Card, TextBlock Title, TextBlock Note)? _wait;
    private readonly DispatcherTimer _cardTimer = new();
    private byte[]? _shownPicture;
    private PointerMode _pointer = PointerMode.Absolute;

    public SessionController Controller { get; private set; }
    public WindowChrome Chrome => _chrome;
    public Hub Hub => _hub;
    public bool Leaving { get; set; }
    public bool OwnWindow => _own;
    public PointerMode Pointer => _pointer;
    public SessionDock Dock => _dock;
    public StatsLine Stats => _stats;
    /// <summary>A picture of this connection has been drawn.</summary>
    internal bool Pictured => _firstFrame;
    public InputSurface Surface => _surface;
    public Window? Host { get; private set; }

    public event Action? CloseRequested, PopOutRequested, Grown;

    public SessionView(Hub hub, SessionController controller, WindowChrome chrome, bool own)
    {
        (_hub, Controller, _chrome, _own) = (hub, controller, chrome, own);
        RequestedTheme = ElementTheme.Dark;
        IsTabStop = false;
        _dock = new SessionDock(this);
        _recording = new RecordingPill(() => Controller.Recorder is { } r ? (r.Length, r.Bytes) : null, () => { if (Controller.Recorder != null) ToggleRecording(); });

        _advice = new AdviceCard(Follow, () => { _advisor.Dismiss(Seconds); _advice!.Show(null); });

        for (int i = 0; i < 3; i++) _strip.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var name = Ui.Row(8, new LumioMark { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center }, _stripName, _stripDot, _stripNote);
        name.Margin = new Thickness(16, 0, 0, 0);
        name.VerticalAlignment = _stripName.VerticalAlignment = _stripNote.VerticalAlignment = VerticalAlignment.Center;
        _strip.Children.Add(name);
        _strip.Children.Add(new Border { Width = 144 }.At(2)); // caption buttons

        _picture.Children.Add(_idle);
        _picture.Children.Add(_idleFrom);
        _picture.Children.Add(_still);
        _picture.Children.Add(_surface);
        Moves.Visual(_surface).Opacity = 0;
        Moves.Visual(_veil).Opacity = 0;
        _veil.IsHitTestVisible = false;
        _hint.Child = Ui.Text("", "Text13");
        AutomationProperties.SetLiveSetting(_hint.Child, AutomationLiveSetting.Polite);
        _dropText.HorizontalAlignment = HorizontalAlignment.Center;
        _dropText.VerticalAlignment = VerticalAlignment.Center;
        _drop = new Border { Style = Look.Style("DropSheet"), Child = _dropText, Margin = new Thickness(24), Opacity = 0.95, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        foreach (var e in new UIElement[] { _picture, _veil, _card, _stats, _recording, _advice, _hint, _dock, _drop }) _stage.Children.Add(e);

        _body.RowDefinitions.Add(_stripRow);
        _body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _body.Children.Add(_strip);
        _body.Children.Add(_stage.At(0, 1));
        Content = _body;

        _stage.SizeChanged += (_, e) => { _stats.Fit(e.NewSize.Width); _advice.Fit(e.NewSize.Width); FitLater(); };
        _surface.PointerAt += _dock.PointerAt;
        _surface.Pressing = _dock.PressOutside;
        // The picture asks by itself; this is for the title strip and what lies over the picture.
        AddHandler(PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) =>
        {
            for (var x = e.OriginalSource as DependencyObject; x != null; x = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(x)) if (x == _dock || x == _surface) return;
            _dock.PressOutside();
        }), true);
        _surface.GotFocus += (_, _) => UpdateCapture();
        _surface.LostFocus += (_, _) => UpdateCapture();
        _hintTimer.Tick += OnHintTick;
        _cardTimer.Tick += OnCardTick;
        _stage.AllowDrop = true;
        _stage.DragOver += OnDragOver;
        _stage.DragLeave += (_, _) => Moves.Exit(_drop, Vector3.Zero);
        _stage.Drop += OnDrop;

        chrome.ActiveChanged += OnActive;
        chrome.RawMouse += OnRaw;
        chrome.FullScreenChanged += OnFullScreen;
        controller.Changed += Refresh;
        controller.StatsUpdated += OnStats;
        controller.SessionReplaced += Bind;
        controller.CursorChanged += OnCursor;
        controller.Notice += OnNotice;
        controller.Closed += OnClosed;
        hub.SettingsChanged += OnSettings;
        _stats.Visibility = hub.Settings.ShowStats ? Visibility.Visible : Visibility.Collapsed;
        ApplyScale();
        Bind();
        ReadShortcuts();
        _hotkeys = new SessionHotkeys(this);
    }

    /// <summary>Takes over the title area of the window it now lives in.</summary>
    public void Attach(Window window)
    {
        Host = window;
        window.SetTitleBar(_strip);
        _chrome.AspectTop = Strip;
        _chrome.SetMinimum(560, 400);
    }

    public FrameworkSize MonitorSize()
    {
        var b = DisplayArea.GetFromWindowId(_chrome.App.Id, DisplayAreaFallback.Nearest).OuterBounds;
        return new(b.Width, b.Height);
    }

    // ---------------------------------------------------------------- growing and shrinking

    /// <summary>Clip of the whole view plus scale of the picture. All edges follow the same spring, so the
    /// picture stays glued to its frame at every moment of the way.</summary>
    private CompositionRoundedRectangleGeometry ShapeClip()
    {
        var v = Moves.Visual(_body);
        if (v.Clip is CompositionGeometricClip { Geometry: CompositionRoundedRectangleGeometry g }) return g;
        // Not a RectangleClip: its corner radii cannot be animated in the Windows App SDK and starting that throws.
        g = v.Compositor.CreateRoundedRectangleGeometry();
        g.Size = new((float)ActualWidth, (float)ActualHeight);
        v.Clip = v.Compositor.CreateGeometricClip(g);
        return g;
    }

    private static void MorphClip(CompositionRoundedRectangleGeometry g, Rect to, float radius)
    {
        void Go(string property, Vector2 value)
        {
            var a = g.Compositor.CreateSpringVector2Animation();
            (a.FinalValue, a.DampingRatio, a.Period, a.StopBehavior) = (value, Moves.Damping, Moves.MorphPeriod, AnimationStopBehavior.LeaveCurrentValue);
            g.StartAnimation(property, a);
        }
        Go("Offset", new((float)to.X, (float)to.Y));
        Go("Size", new((float)to.Width, (float)to.Height));
        Go("CornerRadius", new(radius));
    }

    /// <summary>Scale and translation that put the picture exactly over the small screen.</summary>
    private (float Scale, Vector3 Move) Onto(Rect small)
    {
        double w = _stage.ActualWidth, h = _stage.ActualHeight, top = ActualHeight - h;
        double pw = w, ph = h;
        if (_aspect > 0 && _hub.Settings.Scale == "fit") { pw = Math.Min(w, h * _aspect); ph = pw / _aspect; }
        double k = Math.Max(small.Width / pw, small.Height / ph);
        double x = small.X + small.Width / 2 - w * k / 2, y = small.Y + small.Height / 2 - h * k / 2 - top;
        return ((float)k, new((float)x, (float)y, 0));
    }

    /// <summary>The part of the view that the picture really covers.</summary>
    private (Vector2 Offset, Vector2 Size) PictureArea()
    {
        double w = _stage.ActualWidth, h = _stage.ActualHeight, pw = w, ph = h;
        if (_aspect > 0 && _hub.Settings.Scale == "fit") { pw = Math.Min(w, h * _aspect); ph = pw / _aspect; }
        return (new((float)((w - pw) / 2), (float)(ActualHeight - h + (h - ph) / 2)), new((float)pw, (float)ph));
    }

    public void Grow(Rect? from, ImageSource? picture, double? aspect)
    {
        // A reused view starts from a clean stage: the previous shrink may have left a clip and a scale.
        Moves.Visual(_body).Clip = null;
        var reset = Moves.Movable(_picture);
        reset.Scale = Vector3.One;
        reset.Properties.InsertVector3("Translation", Vector3.Zero);
        _growing = true;
        int way = ++_way;
        _still.Source = picture;
        _idle.Visibility = _idleFrom.Visibility = picture == null ? Visibility.Visible : Visibility.Collapsed;
        if (picture != null) _aspect = aspect ?? 0;
        else
        {
            Moves.Visual(_idleFrom).Opacity = 1;
            // The card may be light while the session is dark: its colour fades away during the growth.
            _idleFrom.Background = new SolidColorBrush(Look.Color("ScreenIdle", _hub.Settings.Theme switch { "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => Application.Current.RequestedTheme == ApplicationTheme.Light ? ElementTheme.Light : ElementTheme.Dark }));
            Moves.Fade(_idleFrom, 0);
        }
        var strip = Moves.Visual(_strip);
        strip.Opacity = 0;
        Moves.Fade(strip, 1); // it says at once whose screen this is and that it connects
        // A composition batch outlives its completion notice on some Windows versions; never capture this view in it.
        var keep = new WeakReference<SessionView>(this);
        if (from is not { } r || Moves.Reduced)
        {
            var all = Moves.Visual(_body);
            all.Opacity = 0;
            var b = all.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            Moves.Fade(all, 1);
            b.End();
            b.Completed += (_, _) => { if (keep.TryGetTarget(out var self) && self._way == way) self.Arrived(); };
            return;
        }
        // A session without a screen to go home to has faded away as a whole.
        var whole = Moves.Visual(_body);
        whole.StopAnimation("Opacity");
        whole.Opacity = 1;
        var clip = ShapeClip();
        var pic = Moves.Movable(_picture);
        var (k, move) = Onto(r);
        pic.Scale = new(k, k, 1);
        pic.Properties.InsertVector3("Translation", move);
        (clip.Offset, clip.Size, clip.CornerRadius) = (new((float)r.X, (float)r.Y), new((float)r.Width, (float)r.Height), new(14));
        var batch = clip.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        Moves.Morph(pic, "Scale", Vector3.One);
        Moves.Morph(pic, "Translation", Vector3.Zero);
        MorphClip(clip, new Rect(0, 0, ActualWidth, ActualHeight), 0);
        batch.End();
        batch.Completed += (_, _) => { if (keep.TryGetTarget(out var self) && self._way == way) { Moves.Visual(self._body).Clip = null; self.Arrived(); } };
    }

    private void Arrived()
    {
        if (!_growing) return;
        _growing = false;
        Grown?.Invoke();
        // The stored picture tells the shape before the first new one comes, so the window need not change under it.
        if (_shape.W == 0 && (_still.Source as WriteableBitmap) is { PixelWidth: > 0, PixelHeight: > 0 } last) { _shape = (last.PixelWidth, last.PixelHeight); _guessed = true; }
        FitLater();
    }

    /// <summary>The way back into the device screen.</summary>
    public Task Shrink(Rect? to)
    {
        var done = new TaskCompletionSource();
        StopCapture();
        _growing = false;
        _way++;
        _cardTimer.Stop();
        _dock.HideAtOnce();
        _stats.Visibility = Visibility.Collapsed;
        ClearCard();
        Moves.Fade(_veil, 0);
        Moves.Fade(_strip, 0);
        UpdateLayout();
        var body = Moves.Visual(_body);
        var batch = body.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        if (to is { } r && !Moves.Reduced)
        {
            bool growing = Moves.Visual(_body).Clip != null;
            var clip = ShapeClip();
            // Only the picture goes home, not the black around it. An interrupted growth goes back from where it is.
            if (!growing) (clip.Offset, clip.Size) = PictureArea();
            var pic = Moves.Movable(_picture);
            var (k, move) = Onto(r);
            Moves.Morph(pic, "Scale", new Vector3(k, k, 1));
            Moves.Morph(pic, "Translation", move);
            MorphClip(clip, r, 14);
        }
        else Moves.Fade(body, 0);
        batch.End();
        batch.Completed += (_, _) => done.TrySetResult();
        return done.Task;
    }

    // ---------------------------------------------------------------- picture

    private void Bind()
    {
        if (_bound != null) { _bound.FirstFrame -= OnFirstFrame; _bound.VideoSizeChanged -= OnVideoSize; }
        _pads?.Dispose();
        _pads = null;
        _bound = Controller.Session?.Presenter;
        _firstFrame = false;
        StopCapture();
        _surface.Target = null;
        if (_bound == null) { ShowStill(); return; }
        _bound.FirstFrame += OnFirstFrame;
        _bound.VideoSizeChanged += OnVideoSize;
        _surface.Show(_bound);
        Controller.Recognise = p => Named(p).Mode;
        if (_bound != null) _bound.DisplayHz = _chrome.Hz;
        Unsettled();
        ApplyScale();
        _pads = new GamepadPump(Controller.Session!, () => _capturing && !LookOnly);
        if (Controller.Phase == SessionPhase.Streaming) ShowLive();
        Refresh();
    }

    private void OnFirstFrame() => _hub.Ui(ShowLive);
    private void OnVideoSize(int w, int h) => _hub.Ui(() => Follow(w, h));

    private void ShowLive()
    {
        if (_firstFrame || _released) return;
        _firstFrame = true;
        Moves.Fade(_surface, 1);
        if (_bound != null) Follow(_bound.VideoWidth, _bound.VideoHeight);
        if (!Leaving) _surface.Focus(FocusState.Programmatic);
        _restarting = false;
        Refresh();
        if (Controller.IsPhone && Controller.Device?.Id is { } id && _hub.Store.Value.FullControl.Contains(id)) EnableFullControlAsync(true).Watch("full control");
    }

    private void ShowStill()
    {
        if (Controller.LastPicture is { } png && png != _shownPicture)
        {
            _shownPicture = png;
            var b = new BitmapImage();
            using var s = new MemoryStream(png).AsRandomAccessStream();
            b.SetSource(s);
            _still.Source = b;
            _idle.Visibility = _idleFrom.Visibility = Visibility.Collapsed;
        }
        Moves.Fade(_surface, 0);
    }

    /// <summary>Starts the helper on the phone and remembers the wish for the next sessions.</summary>
    internal async Task<PhoneControl.Result> EnableFullControlAsync(bool quiet = false)
    {
        var c = Controller;
        var r = await PhoneControl.EnableAsync(c.Device?.Address, !quiet);
        if (r.Ok && c.Device?.Id is { } id && _hub.Store.Value.FullControl.Add(id)) _hub.Store.Touch();
        if (_released || Leaving || c != Controller) return r;
        if (!quiet) Say(r.Message);
        return r;
    }

    /// <summary>The window takes the shape of the picture, once per shape.</summary>
    private void Follow(int w, int h)
    {
        if (w <= 0 || h <= 0 || _released || Leaving) return;
        double a = w / (double)h;
        bool changed = _guessed || Math.Abs(a - _aspect) > 0.01; // a guess from the stored picture is off by a line or two
        _guessed = false;
        _aspect = a;
        _shape = (w, h);
        if (changed) _fitted = false;
        if (!Small) _chrome.Aspect = a;
        FitLater();
    }

    /// <summary>Fits the window as soon as it can be done: not while it is small, maximised or in full screen.</summary>
    private void FitLater()
    {
        if (_released || Leaving || _growing || _fitted || _fitting || _shape.W <= 0 || Small || _chrome.FullScreen || _chrome.Maximized) return;
        _fitting = true;
        // While the screen still grows a new size would show as a jump; then this is called again when it has arrived.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _fitting = false;
            if (!_released && !Leaving && !_growing && !Small) _fitted = KeepSize || _chrome.FitPicture(_shape.W, _shape.H);
        });
    }

    private (int W, int H) _shape;
    private bool _fitting;

    /// <summary>Set when the window got its size from somewhere else, such as a remembered place.</summary>
    public bool KeepSize { get; set; }
    internal bool WillFit => !_fitted;
    internal string? Message => _hint.Visibility == Visibility.Visible ? (_hint.Child as TextBlock ?? (_hint.Child as Panel)?.Children.OfType<TextBlock>().FirstOrDefault())?.Text : null;

    public void ApplyScale()
    {
        if (_bound != null) _bound.Scale = _hub.Settings.Scale switch { "fill" => ScaleMode.Fill, "actual" => ScaleMode.Actual, _ => ScaleMode.Fit };
        _still.Stretch = _hub.Settings.Scale == "fill" ? Stretch.UniformToFill : Stretch.Uniform;
    }

    private void OnSettings()
    {
        ReadShortcuts();
        _hotkeys?.Refresh();
        ApplyScale();
        UpdateCapture();
        bool on = _hub.Settings.ShowStats;
        if (on == (_stats.Visibility == Visibility.Visible)) return;
        if (on) Moves.Enter(_stats, new Vector3(0, 8, 0)); else Moves.Exit(_stats, new Vector3(0, 8, 0));
    }

    private static double Seconds => Environment.TickCount64 / 1000.0;

    private void OnStats()
    {
        if (Controller.Stats is not { } s) return;
        _stats.Show(s);
        if (_bound != null) _bound.DisplayHz = _chrome.Hz; // the window may be on another monitor by now
        if (Controller.Phase != SessionPhase.Streaming) { Unsettled(); return; }
        var p = Controller.Picture;
        _advice.Show(_advisor.Update(Seconds, s, p.Fps, _chrome.Hz, p.BitrateKbps > 0));
    }

    /// <summary>The stream is starting or has other values now: what was measured before says nothing any more.</summary>
    private void Unsettled() { _advisor.Changed(Seconds); _advice.Show(null); }

    /// <summary>New picture values from the dock or from an advice.</summary>
    internal void SetPicture(DevicePicture next)
    {
        bool again = Controller.SetPicture(next);
        Unsettled();
        if (again) Restart();
    }

    internal DevicePicture Named(DevicePicture p)
    {
        var m = MonitorSize();
        return p with { Mode = PictureModes.Identify(p, m.Width, m.Height, _chrome.Hz) };
    }

    private void Follow(AdviceAction action)
    {
        var p = Controller.Picture;
        var f = Controller.Session?.Format;
        var next = action switch
        {
            AdviceAction.AutomaticBitrate => p with { BitrateKbps = 0 },
            AdviceAction.SwitchCodec => p with { Codec = "h264" },
            AdviceAction.LowerFps => p with { Fps = Lower(f?.Fps ?? p.Fps) },
            _ => p with { Resolution = (f?.Height ?? 1440) switch { > 1440 => "2560x1440", > 1080 => "1920x1080", _ => "1280x720" } },
        };
        if (next == p) { _advisor.Dismiss(Seconds); _advice.Show(null); return; }
        SetPicture(Named(next));
        Say("已调整，只对这台设备有效");

        // The next step that the monitor can show as well.
        int Lower(int now)
        {
            int limit = _chrome.Hz > 0 && _chrome.Hz < now * 0.97 ? _chrome.Hz + 1 : now - 1;
            return Views.Quality.Rates.Select(r => int.Parse(r.Item1)).Where(r => r <= limit).DefaultIfEmpty(30).Max();
        }
    }
    private async void OnCursor(CursorShape c)
    {
        if (_pointer == PointerMode.Relative) return;
        try { await _surface.ShowCursorAsync(c); }
        catch (Exception e) { Log.Error("pointer shape", e); _surface.DefaultCursor(); }
    }

    // ---------------------------------------------------------------- states over the picture

    private void Refresh()
    {
        if (_released || Leaving) return;
        var c = Controller;
        var phase = c.Phase;
        bool streaming = phase == SessionPhase.Streaming && _firstFrame;
        // An advice about the picture has no place over "connecting again" or the end of the session.
        if ((phase == SessionPhase.Streaming) != _streamed) { _streamed = !_streamed; Unsettled(); }
        _surface.Muted = LookOnly;
        _surface.Target = streaming ? c.Session : null;
        _stripName.Text = c.Name;
        _stripNote.Text = _pointer == PointerMode.Relative ? $"鼠标已锁定，按 {Shortcuts.Current(_hub.Store.Value.Shortcuts).GetValueOrDefault("release")} 释放"
            : phase switch
            {
                SessionPhase.Streaming when c.Format() is { } f => $"{(c.Mode == StreamMode.Extend ? "扩展屏" : c.DisplayName())}  {f.Width}×{f.Height}" + (c.ViewerCount > 1 ? $"  ·  {c.ViewerCount} 人观看" : ""),
                SessionPhase.Reconnecting => "正在重新连接",
                SessionPhase.Ended => "已断开",
                _ => "正在连接",
            };
        _stripDot.Visibility = streaming ? Visibility.Visible : Visibility.Collapsed;
        string key = phase switch
        {
            SessionPhase.Pairing => "pair" + c.Session?.PairingCode,
            SessionPhase.Reconnecting => "again" + c.Session?.Waiting,
            SessionPhase.Ended => "ended" + c.EndReason,
            SessionPhase.Streaming when _firstFrame => "",
            _ => "connecting" + c.Session?.Waiting,
        };
        _dock.Refresh();
        _recording.Refresh();
        _hotkeys?.Check();
        if ((phase is SessionPhase.Reconnecting or SessionPhase.Ended || LookOnly) && _pointer == PointerMode.Relative) SetPointer(PointerMode.Absolute);
        UpdateCapture();
        if (key == _cardKey) return;
        _cardKey = key;
        _cardTimer.Stop();
        if (phase == SessionPhase.Ended) _dock.HideAtOnce();
        if (key == "") { ClearCard(); Moves.Fade(_veil, 0); return; }
        // Most connections stand after 0.4 s, before anybody could have read a card. Over the last picture it comes only when it takes longer,
        // and later still when the person has just changed the picture of a running session.
        bool connecting = phase is not (SessionPhase.Pairing or SessionPhase.Ended or SessionPhase.Reconnecting);
        if (connecting && _card.Children.Count == 0 && _still.Source != null)
        {
            _cardTimer.Interval = TimeSpan.FromMilliseconds(_restarting ? 900 : 600);
            _cardTimer.Start();
            return;
        }
        ShowCard();
    }

    private void OnCardTick(object? sender, object e) { _cardTimer.Stop(); if (!_released && !Leaving && _cardKey != "") ShowCard(); }

    private void ClearCard()
    {
        _wait = null;
        foreach (var old in _card.Children.OfType<FrameworkElement>().ToList()) Moves.Exit(old, Vector3.Zero, () => _card.Children.Remove(old));
    }

    private void ShowCard()
    {
        var c = Controller;
        var phase = c.Phase;
        if (phase is not (SessionPhase.Pairing or SessionPhase.Ended))
        {
            var (title, note) = phase == SessionPhase.Reconnecting ? ("正在重新连接", c.Session?.Waiting ?? $"{c.Name}没有回应，画面停在最后一刻。")
                : ($"正在连接{c.Name}", c.Session?.Waiting ?? (c.Mode == StreamMode.Extend ? "对方会多出一块屏幕，显示在这里。" : ""));
            if (_wait is { } there)
            {
                (there.Title.Text, there.Note.Text) = (title, note);
                there.Note.Visibility = note == "" ? Visibility.Collapsed : Visibility.Visible;
                return;
            }
            ClearCard();
            _card.Children.Add(WaitCard(title, note));
        }
        else
        {
            ClearCard();
            _card.Children.Add(phase == SessionPhase.Pairing ? PairCard(c.Session?.PairingCode ?? "") : EndCard(c.EndReason));
        }
        var content = (FrameworkElement)_card.Children[^1];
        Moves.Fade(_veil, 1);
        Moves.Enter(content, new Vector3(0, 8, 0));
        if (phase == SessionPhase.Ended) content.Loaded += (_, _) => FocusManager.FindFirstFocusableElement(content)?.As<Control>().Focus(FocusState.Programmatic);
    }

    private static TextBlock Centered(TextBlock t) { t.TextAlignment = TextAlignment.Center; t.HorizontalAlignment = HorizontalAlignment.Center; t.TextWrapping = TextWrapping.Wrap; return t; }

    private StackPanel WaitCard(string title, string note)
    {
        var (head, more) = (Centered(Ui.Text(title, "Text20")), Centered(Ui.Text(note, "Text13Soft")));
        more.Visibility = note == "" ? Visibility.Collapsed : Visibility.Visible;
        var p = Ui.Column(8, new Radar(56, 2) { Active = true, Margin = new Thickness(0, 0, 0, 16), HorizontalAlignment = HorizontalAlignment.Center }, head, more);
        _wait = (p, head, more);
        var stop = Ui.Button("PlainButton", "取消", RequestClose);
        stop.HorizontalAlignment = HorizontalAlignment.Center;
        stop.Margin = new Thickness(0, 16, 0, 0);
        p.Children.Add(stop);
        p.MaxWidth = 420;
        return p;
    }

    private StackPanel PairCard(string code)
    {
        var stop = Ui.Button("PlainButton", "取消", RequestClose);
        stop.HorizontalAlignment = HorizontalAlignment.Center;
        stop.Margin = new Thickness(0, 16, 0, 0);
        var p = Ui.Column(4, Centered(Ui.Text($"在{Controller.Name}上点允许", "Text20")), Centered(Ui.Text("先看两边的数字是不是一样", "Text13Soft")),
            new CodeDigits(56) { Code = code, Margin = new Thickness(0, 16, 0, 0) }, stop);
        p.MaxWidth = 460;
        return p;
    }

    private StackPanel EndCard(string? reason)
    {
        var again = Ui.Button("PrimaryButton", "重新连接", () => Restart());
        var back = Ui.Button("PlainButton", _own ? "关闭" : "返回设备", RequestClose);
        bool busy = reason?.Contains("观看") == true && !Controller.IsWatching;
        var row = busy
            ? Ui.Row(8, back, Ui.Button("PrimaryButton", "只观看", () => { Controller.SetRole(SessionRole.Watch); Restart(); }))
            : Ui.Row(8, back, again);
        row.HorizontalAlignment = HorizontalAlignment.Center;
        row.Margin = new Thickness(0, 20, 0, 0);
        // A picture that has been on screen counts, even while the first sample and the saved still
        // are on their way: disconnecting right after the first frame is "连接已断开", not a failed dial.
        bool reached = _firstFrame || Controller.Stats != null || Controller.LastPicture != null;
        var p = Ui.Column(8, Centered(Ui.Text(reached ? "连接已断开" : $"连不上{Controller.Name}", "Text20")),
            Centered(Ui.Text(string.IsNullOrWhiteSpace(reason) ? "对方结束了连接。" : reason, "Text13Soft")), row);
        p.MaxWidth = 420;
        return p;
    }

    public void Restart() { _restarting = Controller.LastPicture != null || _firstFrame; Controller.RestartAsync(MonitorSize()).Watch("restart"); }

    internal void Redraw() => Refresh();
    public void RequestClose() => CloseRequested?.Invoke();
    /// <summary>Movements of a locked mouse that came through, for the tests.</summary>
    internal int RawMoves;
    internal bool StripShown => _strip.Visibility == Visibility.Visible;
    public void RequestPopOut() => PopOutRequested?.Invoke();

    /// <summary>Short message at the bottom of the picture, optionally with something to click.</summary>
    public void Say(string text, string? action = null, Action? run = null)
    {
        var t = Ui.Text(text, "Text13", TextWrapping.Wrap);
        t.MaxWidth = 480;
        t.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(t, AutomationLiveSetting.Polite);
        if (action == null) _hint.Child = t;
        else
        {
            var b = Ui.Button("GhostButton", action, () => { _hintTimer.Stop(); Moves.Exit(_hint, new Vector3(0, 4, 0)); run?.Invoke(); });
            b.Height = 28;
            b.Margin = new Thickness(0, -4, -8, -4);
            _hint.Child = Ui.Row(12, t, b);
        }
        Moves.Enter(_hint, new Vector3(0, 8, 0));
        FrameworkElementAutomationPeer.FromElement(t)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        _hintTimer.Stop();
        _hintTimer.Interval = TimeSpan.FromSeconds(action == null ? 4 : 7);
        _hintTimer.Start();
    }

    private void OnNotice(string text) => Say(text);
    private void OnClosed() { if (!Leaving) RequestClose(); }

    // ---------------------------------------------------------------- keyboard and pointer capture

    private void OnActive(bool on)
    {
        if (!on) StopCapture();
        else DispatcherQueue.TryEnqueue(() => { if (!_released && Host != null && _dock.OpenPanel == null) _surface.Focus(FocusState.Programmatic); UpdateCapture(); });
    }

    private void UpdateCapture()
    {
        if (_released) return;
        _systemKeys = _hub.Settings.CaptureSystemKeys && _chrome.FullScreen && !Controller.IsPhone;
        bool want = _surface.Target != null && !Leaving && _chrome.IsForeground && XamlRoot != null && ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), _surface);
        if (want == _capturing) return;
        if (!want) { StopCapture(); return; }
        _capturing = true;
        _hook ??= new KeyboardHook(OnKey);
        _surface.KeysFromHook = _hook.Installed;
        if (_pointer == PointerMode.Relative) Lock(true);
    }

    private void StopCapture()
    {
        if (_hook == null && !_capturing) return;
        _capturing = false;
        _hook?.Dispose();
        _hook = null;
        _surface.KeysFromHook = false;
        lock (_fired) _firedLoose = true;
        lock (_down) { _down.Clear(); _held.Clear(); _passed.Clear(); }
        _surface.ReleaseButtons();
        Controller.Session?.ReleaseAll();
        if (_pointer == PointerMode.Relative) Lock(false);
    }

    /// <summary>Runs on the hook thread. True keeps the key away from this computer.</summary>
    private bool OnKey(ushort vk, ushort scan, bool down)
    {
        return _capturing && HandleKey(vk, scan, down);
    }

    /// <summary>Whether keys may go to the other side at all. If not, Windows and other programs keep every one of them.</summary>
    private bool MayControl => !LookOnly && Controller.Session?.Caps.Input == true;

    /// <summary>Looking only, by choice or because someone else controls.</summary>
    private bool LookOnly => Controller.ViewOnly || Controller.IsWatching;

    internal bool HandleKey(ushort vk, ushort scan, bool down)
    {
        if (Controller.Session is not { } s) return false;
        if (StillFired(vk, down)) return true;
        if (down)
        {
            // The own shortcuts come first: what is swallowed here never reaches the hotkeys registered with Windows.
            string? hit = null;
            uint mods = ModsNow();
            foreach (var (action, _, _) in Shortcuts.All)
                if (_keys.TryGetValue(action, out var p) && p.Vk == vk && p.Mods == mods) { hit = action; break; }
            if (hit == null && Held(0x11) && Held(0x12) && Held(0x10)) hit = vk switch { 0x44 => "dock", 0x53 => "stats", _ => null };
            if (hit != null)
            {
                lock (_fired) (_firedKey, _firedLoose, _firedAction, _firedAt) = (vk, false, hit, Environment.TickCount64);
                s.ReleaseAll();
                // The other side lets go of everything; the modifiers are still held here.
                lock (_down)
                {
                    foreach (var (k, code) in _down) if (IsModifier(k)) _held[k] = code;
                    _down.Clear();
                }
                _hub.Ui(() => FireShortcut(hit));
                return true;
            }
        }
        if (!MayControl) return false;
        bool system = vk is 0x5B or 0x5C || vk is 0x09 or 0x1B or 0x73 && Held(0x12) || vk == 0x1B && Held(0x11);
        List<(ushort Key, ushort Scan)>? first = null;
        bool pass;
        if (down)
        {
            if (system && !_systemKeys) return false;
            lock (_down)
            {
                // Ctrl and Alt also go to Windows unless this side gives its combinations away: Alt+Tab needs to see them.
                if (!_systemKeys && vk is >= 0xA2 and <= 0xA5) _passed.Add(vk);
                pass = _passed.Contains(vk);
                if (_held.ContainsKey(vk)) return !pass;
                if (_held.Count > 0)
                {
                    first = _held.Select(p => (p.Key, p.Value)).ToList();
                    foreach (var (k, code) in first) _down[k] = code;
                    _held.Clear();
                }
                _down[vk] = scan;
            }
        }
        else lock (_down)
        {
            pass = _passed.Remove(vk);
            if (_held.Remove(vk)) return !pass;
            // A key that went down before the capture began belongs to this computer.
            if (!_down.Remove(vk)) return false;
        }
        if (first != null) foreach (var (k, code) in first) s.Key(k, code, true);
        s.Key(vk, scan, down);
        return !pass;
    }

    private static bool IsModifier(ushort vk) => vk is >= 0xA0 and <= 0xA5 or 0x5B or 0x5C;

    // The key whose press ran a shortcut, until it is let go. When the hook is taken away in between, the end is not
    // seen; then only presses that follow at the speed of the keyboard repeat count as the same one.
    private readonly object _fired = new();
    private ushort _firedKey;
    private bool _firedLoose;
    private string _firedAction = "";
    private long _firedAt;

    /// <summary>Whether this key event is the rest of a press that has run a shortcut: its repeats and its end.</summary>
    private bool StillFired(ushort vk, bool down)
    {
        lock (_fired)
        {
            if (_firedKey == 0 || vk != _firedKey) return false;
            long now = Environment.TickCount64;
            if (_firedLoose && (!down || now - _firedAt > 600)) { _firedKey = 0; return false; }
            if (down) _firedAt = now; else _firedKey = 0;
            return true;
        }
    }

    /// <summary>A combination that Windows reported. It may be the rest of a press that the hook has already dealt with.</summary>
    internal void OnHotkey(string action)
    {
        lock (_fired)
        {
            long now = Environment.TickCount64;
            bool rest = _firedKey != 0 && _firedLoose && action == _firedAction && now - _firedAt < 600;
            if (rest) { _firedAt = now; return; }
            // The hook may start because of this and must not take the repeats for a new press. No action is noted, so
            // that a second report by Windows still counts.
            if (_keys.TryGetValue(action, out var p)) (_firedKey, _firedLoose, _firedAction, _firedAt) = ((ushort)p.Vk, true, "", now);
            else _firedKey = 0;
        }
        FireShortcut(action);
    }

    // Swallowed keys never reach the system key state, so the own list counts as well.
    /// <summary>The shortcuts in force, parsed once and not for every key press.</summary>
    private volatile Dictionary<string, Shortcuts.Parsed> _keys = [];

    private void ReadShortcuts() => _keys = Shortcuts.Current(_hub.Store.Value.Shortcuts)
        .Select(p => (p.Key, Value: Shortcuts.Parse(p.Value))).Where(p => p.Value != null).ToDictionary(p => p.Key, p => p.Value!);

    private bool Held(int generic)
    {
        if ((Native.GetAsyncKeyState(generic) & 0x8000) != 0) return true;
        var (l, r) = generic switch { 0x10 => ((ushort)0xA0, (ushort)0xA1), 0x11 => ((ushort)0xA2, (ushort)0xA3), _ => ((ushort)0xA4, (ushort)0xA5) };
        lock (_down) return _down.ContainsKey(l) || _down.ContainsKey(r) || _held.ContainsKey(l) || _held.ContainsKey(r);
    }

    private bool Down(ushort v)
    {
        if ((Native.GetAsyncKeyState(v) & 0x8000) != 0) return true;
        lock (_down) return _down.ContainsKey(v) || _held.ContainsKey(v);
    }

    private uint ModsNow()
    {
        uint m = 0;
        if (Held(0x11)) m |= Shortcuts.ModCtrl;
        if (Held(0x12)) m |= Shortcuts.ModAlt;
        if (Held(0x10)) m |= Shortcuts.ModShift;
        if (Down(0x5B) || Down(0x5C)) m |= Shortcuts.ModWin;
        return m;
    }

    /// <summary>Runs one of the configurable session actions. Also the entry point for the global hotkeys.</summary>
    internal void FireShortcut(string action)
    {
        if (_released || Leaving) return;
        switch (action)
        {
            case "release": ReleaseAllLocal(); break;
            case "fullscreen": SetFullScreen(!_chrome.FullScreen); break;
            case "mute": Controller.SetMuted(!Controller.Muted); Say(Controller.Muted ? "已静音" : "已恢复声音"); break;
            case "small": SetSmall(!Small); break;
            case "end": RequestClose(); break;
            case "boss": ToggleBoss(); break;
            case "dock": _dock.Toggle(true); break;
            case "stats": ToggleStats(); break;
        }
    }

    private void ToggleBoss()
    {
        if (_bossed) { _chrome.BringForward(); _bossed = false; }
        // Another window or program owns the combination, so it could not bring this one back: leave it on the taskbar.
        else if (_hotkeys?.Has("boss") != true) Native.ShowWindow(_chrome.Hwnd, 6);
        else { _chrome.App.Hide(); _bossed = true; }
    }

    // ---------------------------------------------------------------- small window

    /// <summary>Always on top, free resizing, remembered place and an opacity that still lets clicks through.</summary>
    public bool Small { get; private set; }

    /// <summary>The place of the window outside of small mode, to remember when it closes.</summary>
    internal Placement NormalPlace => Small && _beforeSmall is { } b ? b : _chrome.Remember();
    public double SmallOpacity => Math.Clamp(_hub.Store.Value.SmallOpacity, 0.3, 1);

    public void SetSmall(bool on)
    {
        var st = _hub.Store.Value;
        if (on == Small) { ApplySmallOpacity(); return; }
        Small = on;
        if (on)
        {
            if (_chrome.FullScreen) SetFullScreen(false);
            _beforeSmall = _chrome.Remember();
            _topBeforeSmall = _chrome.OnTop;
            _chrome.Aspect = 0;
            _chrome.SetMinimum(320, 240);
            if (st.SmallPlacement is { } p) _chrome.Restore(p with { Maximized = false });
            else _chrome.SizeFromTopLeft(420, 304);
            _chrome.OnTop = true;
        }
        else
        {
            st.SmallPlacement = _chrome.Remember();
            _chrome.Aspect = _aspect;
            _chrome.SetMinimum(560, 400);
            _chrome.OnTop = _topBeforeSmall;
            if (_beforeSmall is { } b) _chrome.Restore(b);
            FitLater();
        }
        ApplySmallOpacity();
        _hub.Store.Touch();
        _dock.Refresh();
    }

    public void SetSmallOpacity(double v)
    {
        _hub.Store.Value.SmallOpacity = Math.Clamp(v, 0.3, 1);
        ApplySmallOpacity();
        _hub.Store.Touch();
    }

    private void ApplySmallOpacity() => _body.Opacity = Small ? SmallOpacity : 1;

    /// <summary>Called when the session closes so the next one starts at the normal size again.</summary>
    internal void EndSmall()
    {
        if (!Small) return;
        var st = _hub.Store.Value;
        st.SmallPlacement = _chrome.Remember();
        Small = false;
        _hub.Store.Touch();
        _body.Opacity = 1;
        _bossed = false;
    }

    private void ReleaseAllLocal()
    {
        if (_pointer == PointerMode.Relative) SetPointer(PointerMode.Absolute);
        else _dock.Toggle(true);
    }

    public void SetPointer(PointerMode mode)
    {
        if (mode == _pointer) return;
        if (mode == PointerMode.Relative && _surface.Target == null) return;
        if (mode == PointerMode.Absolute) Lock(false);
        _pointer = mode;
        _surface.Relative = mode == PointerMode.Relative;
        if (mode == PointerMode.Relative)
        {
            _dock.ClosePanel();
            _surface.Focus(FocusState.Programmatic);
            if (_capturing) Lock(true);
            Say($"鼠标已锁定在画面里。按 {ReleaseKeys} 释放");
        }
        else { _surface.DefaultCursor(); Say("鼠标已释放"); }
        Refresh();
    }

    private void Lock(bool on)
    {
        if (on)
        {
            _surface.HideCursor();
            var p = _surface.TransformToVisual(null).TransformPoint(new(_surface.ActualWidth / 2, _surface.ActualHeight / 2));
            double k = _chrome.Scale;
            var at = new Native.POINT { X = (int)(p.X * k), Y = (int)(p.Y * k) };
            Native.ClientToScreen(_chrome.Hwnd, ref at);
            Native.ClipCursor(new Native.RECT { Left = at.X, Top = at.Y, Right = at.X + 1, Bottom = at.Y + 1 });
            if (!_chrome.ListenRawMouse(true)) Log.Warn("raw mouse input is not available");
        }
        else
        {
            _chrome.ListenRawMouse(false);
            Native.UnclipCursor(0);
        }
    }

    private void OnRaw(int dx, int dy) { RawMoves++; if (_capturing && _pointer == PointerMode.Relative) Controller.Session?.PointerRelative(dx, dy); }

    // ---------------------------------------------------------------- window

    public void SetFullScreen(bool on, string? monitor = null)
    {
        string? id = Controller.Device?.Id;
        if (on && monitor == null && id != null) monitor = _hub.Store.Value.FullScreenOn.GetValueOrDefault(id);
        else if (on && monitor != null && id != null) { _hub.Store.Value.FullScreenOn[id] = monitor; _hub.Store.Touch(); }
        _dock.ClosePanel();
        _chrome.SetFullScreen(on, monitor);
    }

    private string FullScreenKeys => Shortcuts.Current(_hub.Store.Value.Shortcuts)["fullscreen"];

    private string ReleaseKeys => Shortcuts.Current(_hub.Store.Value.Shortcuts)["release"];

    private void OnFullScreen(bool on)
    {
        _stripRow.Height = new GridLength(on ? 0 : Strip);
        _strip.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        _hotkeys?.Check();
        _dock.Refresh();
        UpdateCapture();
        _surface.Focus(FocusState.Programmatic);
        if (on) Say(Controller.IsPhone ? $"按 {FullScreenKeys} 退出全屏" : $"按 {FullScreenKeys} 退出全屏，按 {ReleaseKeys} 释放键盘和鼠标");
        else FitLater();
    }

    public void ToggleStats() { _hub.Settings.ShowStats = !_hub.Settings.ShowStats; _hub.SaveSettings(); }

    public void FocusPicture() { if (!_released) _surface.Focus(FocusState.Programmatic); }

    public void TakeSnapshot() => _hub.Do("截图失败", async () =>
    {
        var presenter = Controller.Session?.Presenter;
        var png = presenter == null ? null : await Task.Run(presenter.Snapshot);
        if (png == null) { Say("现在没有可以截取的画面"); return; }
        // Tests redirect the folder so they never leave pictures in the user's library.
        string folder = Environment.GetEnvironmentVariable("LUMIO_SNAPSHOT_DIR") is { Length: > 0 } probe
            ? probe
            : _hub.Parts.Demo ? Path.Combine(Path.GetTempPath(), "LumioDemo", "shots") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Lumio");
        Directory.CreateDirectory(folder);
        string safe = string.Concat(Controller.Name.Split(Path.GetInvalidFileNameChars()));
        string file = Path.Combine(folder, $"{safe} {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
        await File.WriteAllBytesAsync(file, png);
        Say("截图已保存", "打开文件夹", () => _hub.Reveal(file));
    });

    /// <summary>Keeps the picture and the sound of this session as a video. Nothing is encoded again, so the session does not get slower.</summary>
    public void ToggleRecording()
    {
        if (Controller.Recorder != null) { Controller.StopRecordingAsync().Watch("stop recording"); return; }
        try
        {
            string folder = Environment.GetEnvironmentVariable("LUMIO_SNAPSHOT_DIR") is { Length: > 0 } probe
                ? probe
                : _hub.Parts.Demo ? Path.Combine(Path.GetTempPath(), "LumioDemo", "videos") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Lumio");
            Directory.CreateDirectory(folder);
            string safe = string.Concat(Controller.Name.Split(Path.GetInvalidFileNameChars()));
            if (_hub.Parts.Recorder?.Invoke(Path.Combine(folder, $"{safe} {DateTime.Now:yyyy-MM-dd HH.mm.ss}.mp4")) is not { } recorder) { Say("这个版本不能录像"); return; }
            Controller.StartRecording(recorder);
            Say(Controller.Muted ? "开始录像。现在是静音，录像里不会有声音" : "开始录像");
        }
        catch (Exception e) { Log.Error("recording", e); Say("不能开始录像：" + e.Message); }
    }

    internal RecordingPill Recording => _recording;
    internal AdviceCard Advice => _advice;

    private bool TakesFiles => Controller.Session is { Phase: SessionPhase.Streaming, Caps.Files: true } && Controller.Device != null;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems) || !TakesFiles) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "发送到" + Controller.Name;
        if (_drop.Visibility == Visibility.Collapsed) Moves.Enter(_drop, Vector3.Zero);
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        Moves.Exit(_drop, Vector3.Zero);
        if (Controller.Device is not { } d) return;
        var hold = e.GetDeferral();
        try { _hub.Send(d, (await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p != "").ToList()); }
        catch (Exception x) { Log.Error("drop", x); Say("读不到拖入的文件"); }
        finally { hold.Complete(); }
    }

    /// <summary>Lets go of the session without ending it.</summary>
    private void OnHintTick(object? sender, object e)
    {
        _hintTimer.Stop();
        Moves.Exit(_hint, new Vector3(0, 4, 0));
    }

    public void Release()
    {
        if (_released) return;
        StopCapture();
        _released = true;
        _hintTimer.Stop();
        _hintTimer.Tick -= OnHintTick;
        _cardTimer.Stop();
        _cardTimer.Tick -= OnCardTick;
        _dock.Release();
        _hotkeys?.Dispose();
        _hotkeys = null;
        _pads?.Dispose();
        if (_bound != null) { _bound.FirstFrame -= OnFirstFrame; _bound.VideoSizeChanged -= OnVideoSize; }
        _surface.Target = null;
        _surface.Show(null);
        _chrome.ActiveChanged -= OnActive;
        _chrome.RawMouse -= OnRaw;
        _chrome.FullScreenChanged -= OnFullScreen;
        Controller.Changed -= Refresh;
        Controller.StatsUpdated -= OnStats;
        Controller.SessionReplaced -= Bind;
        Controller.CursorChanged -= OnCursor;
        Controller.Notice -= OnNotice;
        Controller.Closed -= OnClosed;
        _hub.SettingsChanged -= OnSettings;
    }

    /// <summary>Takes the view out of its resting state for a new session. Keeping and reusing one view is what
    /// keeps the cost of opening and closing sessions flat: a removed WinUI view stays alive in the XAML host.</summary>
    internal void Reuse(SessionController next)
    {
        Controller = next;
        _released = false;
        _firstFrame = false;
        _restarting = false;
        _growing = _guessed = false;
        Leaving = false;
        _still.Source = null;
        _shownPicture = null;
        _aspect = 0;
        _wait = null;
        _card.Children.Clear();
        var veil = Moves.Visual(_veil);
        veil.StopAnimation("Opacity");
        veil.Opacity = 0;
        Small = false;
        _fitted = false; // the window went back to its own size after the last session
        _shape = default;
        _pointer = PointerMode.Absolute;
        _surface.Relative = false;
        _surface.DefaultCursor();
        _bound = null;
        _cardKey = "\0";
        _hintTimer.Tick -= OnHintTick;
        _hintTimer.Tick += OnHintTick;
        _cardTimer.Tick -= OnCardTick;
        _cardTimer.Tick += OnCardTick;
        _hint.Visibility = Visibility.Collapsed;
        _drop.Visibility = Visibility.Collapsed;
        if (_hub.Settings.ShowStats) Moves.Stand(_stats); else Moves.Gone(_stats);
        _stats.HasSample = false;
        _bossed = false;
        _advisor = new();
        _streamed = false;
        _advice.Show(null);
        _recording.Reset();
        _body.Opacity = 1;
        _dock.Reactivate();
        // Everything that Release has let go, or full screen, the window coming to the front and the mouse of a game go unnoticed.
        _chrome.ActiveChanged += OnActive;
        _chrome.RawMouse += OnRaw;
        _chrome.FullScreenChanged += OnFullScreen;
        _stripRow.Height = new GridLength(_chrome.FullScreen ? 0 : Strip);
        _strip.Visibility = _chrome.FullScreen ? Visibility.Collapsed : Visibility.Visible;
        Controller.Changed += Refresh;
        Controller.StatsUpdated += OnStats;
        Controller.SessionReplaced += Bind;
        Controller.CursorChanged += OnCursor;
        Controller.Notice += OnNotice;
        Controller.Closed += OnClosed;
        _hub.SettingsChanged += OnSettings;
        ReadShortcuts();
        _hotkeys = new SessionHotkeys(this);
        Bind();
    }
}

internal static class SessionWords
{
    public static VideoFormat? Format(this SessionController c) => c.Session?.Format;
    public static T As<T>(this DependencyObject o) where T : DependencyObject => (T)o;
    public static string DisplayName(this SessionController c)
    {
        var all = c.Session?.Displays;
        if (all == null || all.Count < 2) return "已连接";
        int i = all.ToList().FindIndex(d => d.Id == c.DisplayId);
        return i < 0 ? "已连接" : $"显示器 {i + 1}";
    }
}
