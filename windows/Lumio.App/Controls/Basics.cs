using System.Numerics;
using Path = Microsoft.UI.Xaml.Shapes.Path;
using Lumio.App.Motion;
using Lumio.App.Theme;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Lumio.App.Controls;

/// <summary>Small builders that keep views built in code short.</summary>
public static class Ui
{
    public static TextBlock Text(string text, string style, TextWrapping wrap = TextWrapping.NoWrap) =>
        new() { Text = text, Style = Look.Style(style), TextWrapping = wrap };

    public static FontIcon Icon(string glyph, double size = 16) => new() { Glyph = glyph, FontSize = size, FontFamily = Look.Get<FontFamily>("LumioIcons") };

    public static Button Button(string style, object content, Action click, string? name = null, string? tip = null)
    {
        var b = new Button { Style = Look.Style(style), Content = content };
        b.Click += (_, _) => click();
        if (name != null) AutomationProperties.SetName(b, name);
        if (tip != null) ToolTipService.SetToolTip(b, tip);
        return b;
    }

    public static Button IconButton(string glyph, string name, Action click, double size = 16) =>
        Button("IconButton", Icon(glyph, size), click, name, name);

    public static StackPanel Row(double gap, params UIElement[] children) => Stack(Orientation.Horizontal, gap, children);
    public static StackPanel Column(double gap, params UIElement[] children) => Stack(Orientation.Vertical, gap, children);
    private static StackPanel Stack(Orientation o, double gap, UIElement[] children)
    {
        var p = new StackPanel { Orientation = o, Spacing = gap };
        foreach (var c in children) p.Children.Add(c);
        return p;
    }

    public static T At<T>(this T e, int column = 0, int row = 0, int columnSpan = 1, int rowSpan = 1) where T : FrameworkElement
    {
        Grid.SetColumn(e, column); Grid.SetRow(e, row);
        Grid.SetColumnSpan(e, columnSpan); Grid.SetRowSpan(e, rowSpan);
        return e;
    }

    public static string KindGlyph(Lumio.Core.DeviceKind k) => k switch
    {
        Lumio.Core.DeviceKind.Laptop => "\uE7F8",
        Lumio.Core.DeviceKind.Phone => "\uE8EA",
        Lumio.Core.DeviceKind.Tablet => "\uE70A",
        _ => "\uE977",
    };

    public static string KindName(Lumio.Core.DeviceKind k) => k switch
    {
        Lumio.Core.DeviceKind.Laptop => "笔记本",
        Lumio.Core.DeviceKind.Phone => "手机",
        Lumio.Core.DeviceKind.Tablet => "平板",
        _ => "电脑",
    };
}

/// <summary>The Lumio mark as vectors, so it is sharp at every scale factor.</summary>
public sealed partial class LumioMark : UserControl
{
    private const string Screen = "M5 30Q5 22 13 22L41 22Q49 22 49 30L49 49Q49 57 41 57L13 57Q5 57 5 49Z";
    private const string Sheet = "M20.54 12.72Q22.5 6 29.5 6L54 6Q61 6 59.04 12.72L52.46 35.28Q50.5 42 43.5 42L19 42Q12 42 13.96 35.28Z";
    private readonly Canvas _canvas;

    public LumioMark()
    {
        // The gap between sheet and screen is the background showing through.
        _canvas = (Canvas)XamlReader.Load($"""
            <Canvas xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Width="64" Height="64">
              <Path Data="{Screen}" Fill="#0A6F69" />
              <Path Data="{Sheet}" Stroke="#FF00FF" StrokeThickness="8" StrokeLineJoin="Round" />
              <Path Data="{Sheet}" Fill="#39C5BB" />
            </Canvas>
            """);
        Content = new Viewbox { Child = _canvas, Stretch = Stretch.Uniform };
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Gap = Look.Get<Brush>("BgBrush");
        Loaded += (_, _) => Gap = new SolidColorBrush(Look.Color("Bg", this));
        ActualThemeChanged += (_, _) => Gap = new SolidColorBrush(Look.Color("Bg", this));
    }

    public Brush Gap { set => ((Path)_canvas.Children[1]).Stroke = value; }
}

/// <summary>On/off switch with a sprung knob. It is a ToggleButton for keyboard and screen readers.</summary>
public sealed partial class Switch : ToggleButton
{
    private UIElement? _on, _knob, _knobOn;

    /// <summary>Raised for changes made by a person, not by code.</summary>
    public event Action<bool>? Flipped;

    public Switch()
    {
        DefaultStyleKey = typeof(Switch);
        Style = Look.Get<Style>("LumioSwitch");
        Checked += (_, _) => Show(true);
        Unchecked += (_, _) => Show(true);
        Click += (_, _) => Flipped?.Invoke(IsChecked == true);
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _on = (UIElement)GetTemplateChild("On");
        _knob = (UIElement)GetTemplateChild("KnobHost");
        _knobOn = (UIElement)GetTemplateChild("KnobOn");
        Moves.Movable(_knob);
        Show(false);
    }

    private void Show(bool animate)
    {
        if (_knob == null || _on == null || _knobOn == null) return;
        bool on = IsChecked == true;
        var knob = Moves.Visual(_knob);
        var target = new Vector3(on ? 18 : 0, 0, 0);
        if (animate)
        {
            Moves.Settle(knob, "Translation", target);
            Moves.Fade(_on, on ? 1 : 0);
            Moves.Fade(_knobOn, on ? 1 : 0);
        }
        else
        {
            knob.Properties.InsertVector3("Translation", target);
            Moves.Visual(_on).Opacity = Moves.Visual(_knobOn).Opacity = on ? 1 : 0;
        }
    }
}

/// <summary>A rounded bar that slides to its new place and stretches on the way: the leading edge is quicker.</summary>
public sealed class SlideMark
{
    private readonly FrameworkElement _host;
    private readonly bool _vertical;
    private readonly string _token;
    private readonly CompositionPropertySet _edges;
    private readonly CompositionColorBrush _brush;
    private readonly ShapeVisual _shape;
    private bool _placed;
    private float _start;

    public SlideMark(FrameworkElement host, bool vertical, float radius, string token)
    {
        (_host, _vertical, _token) = (host, vertical, token);
        var c = Moves.Visual(host).Compositor;
        _edges = c.CreatePropertySet();
        _edges.InsertScalar("A", 0);
        _edges.InsertScalar("B", 0);
        _brush = c.CreateColorBrush(Look.Color(token, host));
        var g = c.CreateRoundedRectangleGeometry();
        g.CornerRadius = new Vector2(radius);
        var offset = c.CreateExpressionAnimation(vertical ? "Vector2(0, e.A)" : "Vector2(e.A, 0)");
        offset.SetReferenceParameter("e", _edges);
        g.StartAnimation("Offset", offset);
        var s = c.CreateSpriteShape(g);
        s.FillBrush = _brush;
        _shape = c.CreateShapeVisual();
        _shape.Shapes.Add(s);
        ElementCompositionPreview.SetElementChildVisual(host, _shape);

        void Fit()
        {
            _shape.Size = new Vector2((float)host.ActualWidth, (float)host.ActualHeight);
            var size = c.CreateExpressionAnimation(vertical ? "Vector2(w, Max(0, e.B - e.A))" : "Vector2(Max(0, e.B - e.A), w)");
            size.SetReferenceParameter("e", _edges);
            size.SetScalarParameter("w", (float)(vertical ? host.ActualWidth : host.ActualHeight));
            g.StartAnimation("Size", size);
        }
        Fit();
        host.SizeChanged += (_, _) => Fit();
        host.ActualThemeChanged += (_, _) => _brush.Color = Look.Color(_token, _host);
        host.Loaded += (_, _) => _brush.Color = Look.Color(_token, _host);
    }

    public void MoveTo(double start, double length, bool animate = true)
    {
        float a = (float)start, b = (float)(start + length);
        bool forward = a >= _start;
        _start = a;
        if (!animate || !_placed || Moves.Reduced)
        {
            _placed = true;
            _edges.InsertScalar("A", a);
            _edges.InsertScalar("B", b);
            return;
        }
        var quick = TimeSpan.FromMilliseconds(40);
        var slow = TimeSpan.FromMilliseconds(70);
        Moves.SpringTo(_edges, "A", a, 0.9f, forward ? slow : quick);
        Moves.SpringTo(_edges, "B", b, 0.9f, forward ? quick : slow);
    }
}

/// <summary>A few exclusive choices in one track; the chosen one is a tile that slides.</summary>
public sealed partial class Segments : UserControl
{
    private readonly Grid _items = new() { Margin = new Thickness(4) };
    private readonly SlideMark _mark;
    private readonly List<string> _values = [];
    private string? _selected;
    private bool _quiet;

    public event Action<string>? Chosen;

    public Segments()
    {
        var host = new Border { Margin = new Thickness(4) };
        _mark = new SlideMark(host, false, 6, "TealFill");
        Content = new Border
        {
            CornerRadius = new CornerRadius(8),
            Child = new Grid { Children = { host, _items } },
            Style = Look.Style("SegmentTrack"),
        };
        Height = 36;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        _items.SizeChanged += (_, _) => Place(false);
        IsTabStop = false;
    }

    public string? Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            _quiet = true;
            foreach (var r in _items.Children.OfType<RadioButton>()) r.IsChecked = (string)r.Tag == value;
            _quiet = false;
            Place(true);
        }
    }

    public Segments Fill(string groupName, params (string Value, string Label)[] items)
    {
        AutomationProperties.SetName(this, groupName);
        _items.Children.Clear();
        _items.ColumnDefinitions.Clear();
        _values.Clear();
        string group = Guid.NewGuid().ToString("N");
        foreach (var (value, label) in items)
        {
            _items.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, HorizontalAlignment == HorizontalAlignment.Stretch ? GridUnitType.Star : GridUnitType.Auto) });
            var r = new RadioButton { Style = Look.Style("SegmentItem"), Content = label, Tag = value, GroupName = group };
            // Equal shares: the text is centred anyway, so long labels may use the whole tile.
            if (HorizontalAlignment == HorizontalAlignment.Stretch) r.Padding = new Thickness(2, 0, 2, 0);
            AutomationProperties.SetName(r, $"{groupName} {label}");
            r.Checked += (s, _) =>
            {
                if (_quiet) return;
                _selected = (string)((RadioButton)s).Tag;
                Place(true);
                Chosen?.Invoke(_selected);
            };
            _items.Children.Add(r.At(_values.Count));
            _values.Add(value);
        }
        return this;
    }

    private void Place(bool animate)
    {
        int i = _selected == null ? -1 : _values.IndexOf(_selected);
        if (i < 0 || _items.ActualWidth == 0) return;
        double x = 0;
        for (int k = 0; k < i; k++) x += _items.ColumnDefinitions[k].ActualWidth;
        _mark.MoveTo(x, _items.ColumnDefinitions[i].ActualWidth, animate);
    }
}

/// <summary>Text whose changed characters roll. Digits are tabular so nothing around them moves.</summary>
public sealed partial class RollingText : UserControl
{
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal };
    private readonly string _style;
    private string _text = "";

    public RollingText(string style)
    {
        _style = style;
        IsTabStop = false;
        Content = _row;
        AutomationProperties.SetAccessibilityView(_row, AccessibilityView.Raw);
    }

    public string Text
    {
        get => _text;
        set
        {
            if (value == _text) return;
            string old = _text;
            _text = value;
            AutomationProperties.SetName(this, value);
            // Characters are matched from the right, so 9 -> 10 only adds a column on the left.
            while (_row.Children.Count > value.Length) _row.Children.RemoveAt(0);
            while (_row.Children.Count < value.Length) _row.Children.Insert(0, new Grid());
            for (int i = 0; i < value.Length; i++)
            {
                int j = i - value.Length + old.Length;
                char now = value[i], was = j >= 0 ? old[j] : '\0';
                var cell = (Grid)_row.Children[i];
                if (now == was && cell.Children.Count > 0) continue;
                Change(cell, now, was);
            }
        }
    }

    private void Change(Grid cell, char now, char was)
    {
        // A normal space at the end of a text block has no width, so words would run together.
        var next = Ui.Text(now == ' ' ? "\u00A0" : now.ToString(), _style);
        next.TextTrimming = TextTrimming.None;
        cell.MinWidth = now == ' ' ? 4 : 0; // white space alone measures as nothing
        Typography.SetNumeralAlignment(next, FontNumeralAlignment.Tabular);
        while (cell.Children.Count > 1) cell.Children.RemoveAt(0);
        var old = cell.Children.Count == 1 ? (TextBlock)cell.Children[0] : null;
        cell.Children.Add(next);
        if (old == null || was == '\0' || !IsLoaded) { if (old != null) cell.Children.Remove(old); return; }
        float way = char.IsDigit(now) && char.IsDigit(was) && now < was ? -9 : 9;
        Moves.Enter(next, new Vector3(0, way, 0));
        old.HorizontalAlignment = HorizontalAlignment.Center;
        Moves.Exit(old, new Vector3(0, -way, 0), () => cell.Children.Remove(old));
    }
}

/// <summary>Coral dot of a live session. It breathes only while it is on screen.</summary>
public sealed partial class LiveDot : Grid
{
    private readonly Ellipse _halo = new() { Width = 8, Height = 8 };

    public LiveDot()
    {
        Width = Height = 8;
        VerticalAlignment = VerticalAlignment.Center;
        _halo.Style = Look.Style("CoralDot");
        Children.Add(_halo);
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Loaded += (_, _) => Breathe();
        Unloaded += (_, _) => Moves.Visual(_halo).StopAnimation("Opacity");
    }

    private void Breathe()
    {
        var v = Moves.Visual(_halo);
        v.StopAnimation("Opacity");
        v.Opacity = 1;
        if (Moves.Reduced) return;
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(0, 1);
        a.InsertKeyFrame(0.5f, 0.35f);
        a.InsertKeyFrame(1, 1);
        a.Duration = TimeSpan.FromSeconds(2.4);
        a.IterationBehavior = AnimationIterationBehavior.Forever;
        v.StartAnimation("Opacity", a);
    }
}

/// <summary>Radar rings with one sweeping wedge. Turns only while Active and loaded.</summary>
public sealed partial class Radar : Grid
{
    private readonly Canvas _wedges = new();
    private readonly double _size;
    private bool _active;

    public Radar(double size, int rings)
    {
        _size = size;
        Width = Height = size;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        for (int i = 1; i <= rings; i++)
            Children.Add(new Ellipse
            {
                Width = size * i / rings, Height = size * i / rings, StrokeThickness = 1,
                Style = Look.Style("RadarRing"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });
        const int n = 24;
        double r = size / 2;
        for (int i = 0; i < n; i++)
        {
            double a = -i * 3.2 * Math.PI / 180, b = a - 3.4 * Math.PI / 180;
            var f = new PathFigure { StartPoint = new(r, r), IsClosed = true };
            f.Segments.Add(new LineSegment { Point = new(r + r * Math.Cos(a), r + r * Math.Sin(a)) });
            f.Segments.Add(new LineSegment { Point = new(r + r * Math.Cos(b), r + r * Math.Sin(b)) });
            _wedges.Children.Add(new Path { Data = new PathGeometry { Figures = { f } }, Style = Look.Style("RadarWedge"), Opacity = 0.34 * Math.Pow(1 - i / (double)n, 1.6) });
        }
        Children.Add(_wedges);
        Children.Add(new Ellipse { Width = Math.Max(4, size / 22), Height = Math.Max(4, size / 22), Style = Look.Style("RadarWedge"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        Loaded += (_, _) => Update();
        Unloaded += (_, _) => Moves.Visual(_wedges).StopAnimation("RotationAngleInDegrees");
    }

    public bool Active { get => _active; set { _active = value; Update(); } }

    private void Update()
    {
        var v = Moves.Visual(_wedges);
        v.CenterPoint = new Vector3((float)_size / 2, (float)_size / 2, 0);
        _wedges.Visibility = _active ? Visibility.Visible : Visibility.Collapsed;
        v.StopAnimation("RotationAngleInDegrees");
        if (!_active || !IsLoaded || Moves.Reduced) return;
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(0, 0);
        a.InsertKeyFrame(1, 360, v.Compositor.CreateLinearEasingFunction());
        a.Duration = TimeSpan.FromSeconds(2.8);
        a.IterationBehavior = AnimationIterationBehavior.Forever;
        v.StartAnimation("RotationAngleInDegrees", a);
    }
}
