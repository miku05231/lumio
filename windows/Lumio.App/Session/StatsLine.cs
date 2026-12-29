using System.Numerics;
using Lumio.App.Controls;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Theme;
using Lumio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Lumio.App.Session;

/// <summary>One line of numbers. A click opens the bar that shows where the latency comes from.</summary>
public sealed partial class StatsLine : UserControl
{
    private readonly RollingText _fps = new("Text12"), _rate = new("Text12"), _delay = new("Text12"), _loss = new("Text12");
    private readonly TextBlock _format = Ui.Text("", "Text12Soft"), _detail = Ui.Text("", "Text12Soft", TextWrapping.Wrap);
    private readonly LatencyBar _bar = new();
    private readonly Border _more;

    public StatsLine()
    {
        IsTabStop = false;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(12);
        _more = new Border { Style = Look.Style("Pill"), Padding = new Thickness(16, 12, 16, 12), Width = 400, Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed, Child = Ui.Column(12, _bar, _detail) };
        static StackPanel Part(string name, RollingText value) => Ui.Row(4, Ui.Text(name, "Text12Soft"), value);
        var line = Ui.Row(16, Part("帧率", _fps), Part("码率", _rate), Part("延迟", _delay), Part("丢包", _loss), _format);
        var b = Ui.Button("StatsButton", line, Toggle, "性能信息，点开看延迟组成");
        Content = Ui.Column(0, _more, b);
        var loss = (UIElement)line.Children[3];
        _fps.Text = _rate.Text = _delay.Text = _loss.Text = "-";
        _fit = width =>
        {
            _format.Visibility = width < 560 ? Visibility.Collapsed : Visibility.Visible;
            loss.Visibility = width < 420 ? Visibility.Collapsed : Visibility.Visible;
            _more.Width = Math.Clamp(width - 24, 240, 400);
            _detail.Visibility = width < 420 ? Visibility.Collapsed : Visibility.Visible;
        };
    }

    private readonly Action<double> _fit;

    /// <summary>Leaves out the less important values when the window is small.</summary>
    public void Fit(double width) => _fit(width);

    public void Toggle()
    {
        if (_more.Visibility == Visibility.Collapsed) Moves.Enter(_more, new Vector3(0, 10, 0));
        else Moves.Exit(_more, new Vector3(0, 8, 0));
    }

    /// <summary>True once a real sample has been painted; shots and checks wait for it instead of a fixed sleep.</summary>
    public bool HasSample { get; internal set; }

    public void Show(SessionStats s)
    {
        HasSample = true;
        _fps.Text = $"{s.Fps:0}";
        _rate.Text = $"{s.Mbps:0.0} Mbps";
        _delay.Text = $"{s.TotalMs:0.0} ms";
        _loss.Text = $"{s.LossPercent:0.0}%";
        _format.Text = $"{Units.Codec(s.Format.Codec)}  {s.Format.Width}×{s.Format.Height}";
        _detail.Text = $"往返 {s.RttMs:0.0} ms   补回 {s.Recovered} 个包   解码器 {s.DecoderName}";
        _bar.Show(s.HostMs, s.NetworkMs, s.DecodeMs, s.RenderMs);
        AutomationProperties.SetName((Button)((StackPanel)Content).Children[1], $"帧率 {s.Fps:0}，码率 {s.Mbps:0.0} Mbps，延迟 {s.TotalMs:0.0} 毫秒，丢包 {s.LossPercent:0.0}%。点开看延迟组成");
    }
}
