using System.Numerics;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Theme;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Lumio.App.Controls;

/// <summary>Says in a corner of the picture what makes it stutter and offers to help. It takes no focus and covers little.</summary>
public sealed partial class AdviceCard : UserControl
{
    private readonly TextBlock _title = Ui.Text("", "Text13Strong"), _detail = Ui.Text("", "Text12Soft", TextWrapping.Wrap);
    private readonly Button _act, _later;
    private Advice? _shown;
    private bool _room = true;

    public AdviceCard(Action<AdviceAction> act, Action close)
    {
        IsTabStop = false;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(12);
        Width = 300;
        Visibility = Visibility.Collapsed;
        _act = Ui.Button("PlainButton", "", () => { if (_shown?.Action is { } a) act(a); });
        _act.Height = 32;
        _later = Ui.Button("GhostButton", "知道了", close, "收起这条提示");
        _later.Height = 32;
        AutomationProperties.SetLiveSetting(_title, AutomationLiveSetting.Polite);
        var buttons = Ui.Row(8, _act, _later);
        buttons.Margin = new Thickness(0, 4, 0, 0);
        Content = new Border { Style = Look.Style("Pill"), CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 14, 16, 12), Child = Ui.Column(6, _title, _detail, buttons) };
    }

    internal Advice? Shown => _shown;

    /// <summary>A small window has no room for advice.</summary>
    public void Fit(double width) { _room = width >= 560; if (!_room && _shown != null) Show(null); }

    public void Show(Advice? advice)
    {
        if (!_room) advice = null;
        if (advice == _shown) return;
        bool was = _shown != null;
        _shown = advice;
        if (advice == null) { Moves.Exit(this, new Vector3(8, 0, 0)); return; }
        _title.Text = advice.Title;
        _detail.Text = advice.Detail;
        _act.Visibility = advice.Action == null ? Visibility.Collapsed : Visibility.Visible;
        _later.Margin = new Thickness(advice.Action == null ? -12 : 0, 0, 0, 0); // alone, its words stand under the text
        if (advice.ActionLabel is { } label) { _act.Content = label; AutomationProperties.SetName(_act, label); }
        AutomationProperties.SetName(this, $"{advice.Title}。{advice.Detail}");
        if (!was) Moves.Enter(this, new Vector3(8, 0, 0));
    }
}
