using System.Numerics;
using Path = Microsoft.UI.Xaml.Shapes.Path;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Theme;
using Lumio.Core;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Microsoft.UI.Xaml.Shapes;

namespace Lumio.App.Controls;

/// <summary>A small lit screen in the true shape of the device, standing on its foot.</summary>
public sealed partial class DeviceScreen : Grid
{
    private const double Foot = 10;
    private readonly Border _sheet = new() { Style = Look.Style("ScreenSheet") };
    private readonly Border _picture = new() { CornerRadius = new CornerRadius(13) };
    private readonly Border _dim = new() { Style = Look.Style("ScreenDim") };
    private readonly Grid _idle = new();
    private readonly DeviceKind _kind;
    private double _aspect;
    private double _maxW = 240, _maxH = 148;

    public DeviceScreen(DeviceKind kind)
    {
        _kind = kind;
        _aspect = kind switch { DeviceKind.Phone => 9 / 19.5, DeviceKind.Tablet => 4 / 3.0, DeviceKind.Laptop => 16 / 10.0, _ => 16 / 9.0 };
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Bottom;
        _idle.Children.Add(new Path { Style = Look.Style("ScreenSheen"), Stretch = Stretch.Fill, Data = Sheen() });
        var glyph = Ui.Icon(Ui.KindGlyph(kind), kind == DeviceKind.Phone ? 22 : 28);
        glyph.Style = Look.Style("ScreenGlyph");
        glyph.FontSize = kind == DeviceKind.Phone ? 22 : 28;
        _idle.Children.Add(glyph);
        _idle.CornerRadius = new CornerRadius(13);
        _sheet.Child = new Grid { Children = { _idle, _picture, _dim } };
        Children.Add(_sheet);
        if (kind == DeviceKind.Pc)
        {
            var stand = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Height = Foot };
            stand.Children.Add(new Rectangle { Width = 30, Height = 7, Style = Look.Style("ScreenFoot") });
            stand.Children.Add(new Rectangle { Width = 62, Height = 3, RadiusX = 1.5, RadiusY = 1.5, Style = Look.Style("ScreenFoot") });
            Children.Add(stand.At(0, 1));
        }
        else if (kind == DeviceKind.Laptop)
        {
            _base = new Rectangle { Height = 5, RadiusX = 2.5, RadiusY = 2.5, Style = Look.Style("ScreenFoot"), Margin = new Thickness(0, 4, 0, 0) };
            Children.Add(_base.At(0, 1));
        }
        Moves.Visual(_dim).Opacity = 0;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Fit(_maxW, _maxH);
    }

    private readonly Rectangle? _base;

    private static Geometry Sheen()
    {
        // The same leaning edge as in the Lumio mark.
        var f = new PathFigure { StartPoint = new(0.46, 0), IsClosed = true };
        foreach (var p in new Windows.Foundation.Point[] { new(1, 0), new(1, 1), new(0.22, 1) }) f.Segments.Add(new LineSegment { Point = p });
        return new PathGeometry { Figures = { f } };
    }

    /// <summary>The rectangle that grows into the session.</summary>
    public FrameworkElement Sheet => _sheet;
    public ImageSource? Picture { get; private set; }

    /// <summary>Largest box for screen plus foot.</summary>
    public void Fit(double maxWidth, double maxHeight)
    {
        (_maxW, _maxH) = (maxWidth, maxHeight);
        double foot = _kind switch { DeviceKind.Pc => Foot, DeviceKind.Laptop => 8, _ => 0 };
        double side = _kind == DeviceKind.Laptop ? 12 : 0;
        double h = maxHeight - foot, w = h * _aspect;
        if (w > maxWidth - side) { w = maxWidth - side; h = w / _aspect; }
        _sheet.Width = Math.Round(w);
        _sheet.Height = Math.Round(h);
        if (_base != null) _base.Width = Math.Round(w) + side;
    }

    public void SetPicture(ImageSource? source, double aspect)
    {
        Picture = source;
        if (aspect > 0) { _aspect = Math.Clamp(aspect, 0.42, 2.4); Fit(_maxW, _maxH); }
        if (!_lit) Moves.Visual(_dim).Opacity = source == null ? 0 : 1;
        _picture.Background = source == null ? null : new ImageBrush { ImageSource = source, Stretch = Stretch.UniformToFill };
    }

    private WriteableBitmap? _decoded;
    private int _loadVersion;

    /// <summary>Loads the stored picture of a device; its size gives the shape of the screen.</summary>
    public void LoadFrom(ScreenStore store, string id) => _ = LoadFromAsync(store, id);

    private async Task LoadFromAsync(ScreenStore store, string id)
    {
        int version = ++_loadVersion;
        try
        {
            if (store.Find(id) is not { } file) { _decoded = null; SetPicture(null, 0); return; }
            var size = ScreenStore.SizeOf(file);
            if (size is not { } s) { _decoded = null; SetPicture(null, 0); return; }
            // Decode from memory, so the file can be replaced while it is shown.
            byte[] bytes = File.ReadAllBytes(file);
            using var stream = new MemoryStream(bytes).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            uint w = (uint)Math.Min(s.W, 960);
            uint h = (uint)Math.Max(1, Math.Round(s.H * (double)w / s.W));
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant },
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            byte[] data = pixels.DetachPixelData();
            if (version != _loadVersion) return;
            // A device that keeps producing the same size of picture writes into the same decoded surface.
            // Allocating a fresh bitmap on every close was what made private memory climb session by session.
            var target = _decoded;
            bool fresh = target == null || target.PixelWidth != (int)w || target.PixelHeight != (int)h;
            if (fresh) target = new WriteableBitmap((int)w, (int)h);
            using (var buffer = target!.PixelBuffer.AsStream())
            {
                await buffer.WriteAsync(data, 0, data.Length);
            }
            if (version != _loadVersion) return;
            if (fresh)
            {
                _decoded = target;
                SetPicture(target, s.W / (double)s.H);
            }
            else
            {
                target.Invalidate();
                if (!ReferenceEquals(Picture, target)) SetPicture(target, s.W / (double)s.H);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException)
        { Log.Error("device picture", e); if (version == _loadVersion) { _decoded = null; SetPicture(null, 0); } }
    }

    private bool _lit = true;

    public bool Lit
    {
        set
        {
            var v = Moves.Visual(_dim);
            // Without a picture there is nothing to dim; the sign of the device must stay readable.
            _lit = value;
            float dim = value || Picture == null ? 0 : 1;
            if (IsLoaded) Moves.Fade(v, dim); else v.Opacity = dim;
        }
    }
}

/// <summary>The light a screen throws on the surface behind it: its own picture, reduced to a few soft patches of
/// colour that change slowly. Costs a few microseconds per picture and nothing in between.</summary>
public sealed partial class ScreenLight : Grid
{
    private const int W = 20, H = 12;
    private readonly float[] _now = new float[W * H * 3], _next = new float[W * H * 3];
    private readonly byte[] _bytes = new byte[W * H * 4];
    private readonly Border _glow = new() { CornerRadius = new CornerRadius(12) };
    private WriteableBitmap? _bitmap;
    private bool _on = true, _first = true;

    public ScreenLight()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Children.Add(_glow);
        // Strongest at the screen, gone before it reaches the text.
        Children.Add(new Border { CornerRadius = new CornerRadius(12), Style = Look.Style("LightFall") });
        Moves.Visual(this).Opacity = 0;
    }

    public bool On { set { _on = value; Moves.Fade(this, value && !_first ? 1 : 0, TimeSpan.FromMilliseconds(420)); } }

    public void Take(byte[] bgra, int width, int height)
    {
        if (Look.HighContrast) return;
        Array.Clear(_next);
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int x0 = x * width / W, x1 = (x + 1) * width / W, y0 = y * height / H, y1 = (y + 1) * height / H, n = 0;
                float r = 0, g = 0, b = 0;
                for (int v = y0; v < y1; v += 3)
                    for (int u = x0; u < x1; u += 3) { int p = (v * width + u) * 4; b += bgra[p]; g += bgra[p + 1]; r += bgra[p + 2]; n++; }
                float grey = (r + g + b) / (3 * n), k = 1.35f;
                int o = (y * W + x) * 3;
                _next[o] = grey + (r / n - grey) * k; _next[o + 1] = grey + (g / n - grey) * k; _next[o + 2] = grey + (b / n - grey) * k;
            }
        Soften(); Soften();
        float take = _first || Moves.Reduced ? 1 : 0.45f;
        for (int i = 0; i < W * H; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                _now[i * 3 + c] += (_next[i * 3 + c] - _now[i * 3 + c]) * take;
                _bytes[i * 4 + 2 - c] = (byte)Math.Clamp(_now[i * 3 + c], 0, 255);
            }
            _bytes[i * 4 + 3] = 255;
        }
        if (_bitmap == null)
        {
            _bitmap = new WriteableBitmap(W, H);
            _glow.Background = new ImageBrush { ImageSource = _bitmap, Stretch = Stretch.Fill };
        }
        using (var s = _bitmap.PixelBuffer.AsStream()) s.Write(_bytes, 0, _bytes.Length);
        _bitmap.Invalidate();
        if (_first) { _first = false; On = _on; }
    }

    private void Soften()
    {
        var src = (float[])_next.Clone();
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                for (int c = 0; c < 3; c++)
                {
                    float sum = 0;
                    for (int v = -1; v <= 1; v++)
                        for (int u = -1; u <= 1; u++)
                            sum += src[(Math.Clamp(y + v, 0, H - 1) * W + Math.Clamp(x + u, 0, W - 1)) * 3 + c];
                    _next[(y * W + x) * 3 + c] = sum / 9;
                }
    }
}

/// <summary>Where the milliseconds go: one bar, four parts in order, each named with its value.</summary>
public sealed partial class LatencyBar : UserControl
{
    private static readonly string[] Names = ["采集编码", "网络", "解码", "显示"];
    // One hue from dark to light, because the parts are steps of one path.
    private static readonly Windows.UI.Color[] Tones = [C(0x15, 0x7F, 0x78), C(0x2A, 0xA6, 0x9D), C(0x6E, 0xD3, 0xCA), C(0xC2, 0xEE, 0xE9)];
    private static Windows.UI.Color C(byte r, byte g, byte b) => Windows.UI.Color.FromArgb(255, r, g, b);
    private readonly Border _host = new() { Height = 10 };
    private readonly CompositionRoundedRectangleGeometry[] _parts = new CompositionRoundedRectangleGeometry[4];
    private readonly RollingText[] _values = new RollingText[4];
    private double[] _ms = new double[4];

    public LatencyBar()
    {
        IsTabStop = false;
        var c = Moves.Visual(_host).Compositor;
        var shape = c.CreateShapeVisual();
        for (int i = 0; i < 4; i++)
        {
            _parts[i] = c.CreateRoundedRectangleGeometry();
            _parts[i].CornerRadius = new Vector2(3);
            var s = c.CreateSpriteShape(_parts[i]);
            s.FillBrush = c.CreateColorBrush(Tones[i]);
            shape.Shapes.Add(s);
        }
        ElementCompositionPreview.SetElementChildVisual(_host, shape);
        _host.SizeChanged += (_, _) => { shape.Size = new((float)_host.ActualWidth, 10); Place(false); };

        var legend = new Grid { ColumnSpacing = 16, Margin = new Thickness(0, 12, 0, 0) };
        for (int i = 0; i < 4; i++)
        {
            legend.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var name = Ui.Row(4, new Rectangle { Width = 8, Height = 8, RadiusX = 2, RadiusY = 2, Fill = new SolidColorBrush(Tones[i]), VerticalAlignment = VerticalAlignment.Center }, Ui.Text(Names[i], "Text12Soft"));
            _values[i] = new RollingText("Text13Strong");
            legend.Children.Add(Ui.Column(4, name, _values[i]).At(i));
        }
        Content = Ui.Column(0, _host, legend);
    }

    public void Show(double host, double network, double decode, double render)
    {
        _ms = [host, network, decode, render];
        for (int i = 0; i < 4; i++) _values[i].Text = $"{_ms[i]:0.0} ms";
        AutomationProperties.SetName(this, "延迟组成：" + string.Join("，", Names.Select((n, i) => $"{n} {_ms[i]:0.0} 毫秒")));
        Place(true);
    }

    private void Place(bool animate)
    {
        double total = _ms.Sum(), w = _host.ActualWidth - 6;
        if (total <= 0 || w <= 0) return;
        double x = 0;
        for (int i = 0; i < 4; i++)
        {
            double p = Math.Max(4, w * _ms[i] / total);
            var (o, s) = (new Vector2((float)x, 0), new Vector2((float)p, 10));
            if (animate && _parts[i].Size.X > 0 && !Moves.Reduced) { Spring(_parts[i], "Offset", o); Spring(_parts[i], "Size", s); }
            else { _parts[i].Offset = o; _parts[i].Size = s; }
            x += p + 2;
        }
    }

    private static void Spring(CompositionObject g, string property, Vector2 to)
    {
        var a = g.Compositor.CreateSpringVector2Animation();
        a.FinalValue = to; a.DampingRatio = Moves.SettleDamping; a.Period = Moves.SettlePeriod;
        g.StartAnimation(property, a);
    }
}

/// <summary>The remote screens as a small map; each one is a button.</summary>
public sealed partial class DisplayMap : UserControl
{
    private readonly Canvas _canvas = new();
    public event Action<string>? Chosen;

    public DisplayMap() { Content = _canvas; IsTabStop = false; HorizontalAlignment = HorizontalAlignment.Center; }

    public void Show(IReadOnlyList<DisplayInfo> displays, string? current, double maxW, double maxH)
    {
        _canvas.Children.Clear();
        if (displays.Count == 0) return;
        // Positions are not sent over the wire; without them the screens stand side by side in the order of the host.
        bool placed = displays.Any(d => d.Left != 0 || d.Top != 0) || displays.Count == 1;
        var rects = new List<(DisplayInfo D, double X, double Y)>();
        double at = 0, tall = displays.Max(d => d.Height);
        foreach (var d in displays)
        {
            rects.Add(placed ? (d, d.Left, d.Top) : (d, at, tall - d.Height));
            at += d.Width * 1.03;
        }
        double x0 = rects.Min(r => r.X), y0 = rects.Min(r => r.Y), x1 = rects.Max(r => r.X + r.D.Width), y1 = rects.Max(r => r.Y + r.D.Height);
        double k = Math.Min(maxW / (x1 - x0), maxH / (y1 - y0));
        _canvas.Width = (x1 - x0) * k;
        _canvas.Height = (y1 - y0) * k;
        int n = 1;
        foreach (var (d, x, y) in rects)
        {
            bool on = d.Id == current;
            var label = Ui.Text(n.ToString(), "Text15Strong");
            var b = Ui.Button(on ? "MapScreenOn" : "MapScreen", label, () => Chosen?.Invoke(d.Id), $"显示器 {n}，{d.Name}，{d.Width} × {d.Height}{(on ? "，正在显示" : "")}", d.Name);
            if (on) label.Foreground = b.Foreground;
            b.Width = Math.Max(28, d.Width * k);
            b.Height = Math.Max(28, d.Height * k);
            Canvas.SetLeft(b, (x - x0) * k);
            Canvas.SetTop(b, (y - y0) * k);
            _canvas.Children.Add(b);
            n++;
        }
    }
}
