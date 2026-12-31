using System.Numerics;
using Lumio.App.Motion;
using Lumio.App.Theme;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Lumio.App.Controls;

/// <summary>Says over the picture that it is being recorded, for how long, and ends it.</summary>
public sealed partial class RecordingPill : UserControl
{
    private readonly TextBlock _time = Ui.Text("0:00", "Text13Strong");
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Func<(TimeSpan Length, long Bytes)?> _state;
    private bool _on;

    public RecordingPill(Func<(TimeSpan Length, long Bytes)?> state, Action stop)
    {
        _state = state;
        IsTabStop = false;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(12);
        Visibility = Visibility.Collapsed;
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_time, FontNumeralAlignment.Tabular);
        _time.VerticalAlignment = VerticalAlignment.Center;
        var b = Ui.Button("GhostStopButton", "停止", stop, "停止录像");
        b.Height = 28;
        b.Margin = new Thickness(0, -4, -8, -4);
        var label = Ui.Text("录像", "Text13Soft");
        label.VerticalAlignment = VerticalAlignment.Center;
        Content = new Border { Style = Look.Style("Pill"), Padding = new Thickness(14, 9, 14, 9), Child = Ui.Row(8, new LiveDot(), label, _time, b) };
        _tick.Tick += (_, _) => Show();
        Unloaded += (_, _) => _tick.Stop();
    }

    internal string Time => _time.Text;

    /// <summary>Appears, counts and goes away with the recording.</summary>
    public void Refresh()
    {
        bool on = _state() != null;
        if (on == _on) return;
        _on = on;
        if (on) { Show(); _tick.Start(); Moves.Enter(this, new Vector3(0, -8, 0)); }
        else { _tick.Stop(); Moves.Exit(this, new Vector3(0, -8, 0)); }
    }

    /// <summary>The view is used for another session.</summary>
    public void Reset()
    {
        _on = false;
        _tick.Stop();
        Visibility = Visibility.Collapsed;
    }

    private void Show()
    {
        if (_state() is not { } s) return;
        _time.Text = s.Length.TotalHours >= 1 ? s.Length.ToString(@"h\:mm\:ss") : s.Length.ToString(@"m\:ss");
        ToolTipService.SetToolTip(this, $"已录 {s.Bytes / 1e6:0} MB，不含这台电脑上的其他内容");
        AutomationProperties.SetName(this, "正在录像 " + _time.Text);
    }
}
