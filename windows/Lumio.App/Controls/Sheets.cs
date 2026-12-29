using System.Numerics;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Theme;
using Lumio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Lumio.App.Controls;

public static class Depth
{
    /// <summary>The single soft shadow of things that float.</summary>
    public static T Lift<T>(this T e) where T : UIElement
    {
        e.Shadow = new ThemeShadow();
        e.Translation = new Vector3(0, 0, 32);
        return e;
    }
}

/// <summary>Six digits in two groups. Large, tabular, readable from across a desk.</summary>
public sealed partial class CodeDigits : UserControl
{
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly double _size;
    private string _code = "";

    public CodeDigits(double size) { _size = size; Content = _row; IsTabStop = false; }

    public string Code
    {
        set
        {
            if (value == _code) return;
            _code = value;
            _row.Children.Clear();
            AutomationProperties.SetName(this, "配对码 " + string.Join(" ", value.ToCharArray()));
            for (int i = 0; i < value.Length; i++)
            {
                var t = new TextBlock { Text = value[i].ToString(), Style = Look.Style("CodeDigit"), FontSize = _size, LineHeight = _size * 1.25 };
                AutomationProperties.SetAccessibilityView(t, AccessibilityView.Raw);
                var cell = new Border { Width = _size * 0.72, Child = t, Margin = new Thickness(i == 3 ? Math.Round(_size * 0.4 / 4) * 4 : 0, 0, 0, 0) };
                _row.Children.Add(cell);
                Moves.Stagger(cell, i);
            }
        }
    }
}

/// <summary>Host side of pairing: the device, the six digits, allow or refuse.</summary>
public sealed partial class PairingSheet : UserControl
{
    private readonly PairingRequest _request;
    private readonly Border _card;
    private readonly Button _allow;
    private bool _gone;
    public event Action? Gone;

    public PairingSheet(PairingRequest request, Hub hub)
    {
        _request = request;
        IsTabStop = false;
        var icon = new Border { Style = Look.Style("KindTile"), Child = Ui.Icon(Ui.KindGlyph(request.Kind), 20) };
        var head = new Grid { ColumnSpacing = 12 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(icon);
        head.Children.Add(Ui.Column(0, Ui.Text(request.DeviceName, "Text15Strong"), Ui.Text($"{Ui.KindName(request.Kind)}  {request.Address}", "Text13Soft")).At(1));
        var digits = new CodeDigits(38) { Code = request.Code, Margin = new Thickness(0, 20, 0, 16) };
        _allow = Ui.Button("PrimaryButton", "允许", () => Answer(true), "允许 " + request.DeviceName + " 连接");
        var refuse = Ui.Button("PlainButton", "拒绝", () => Answer(false), "拒绝 " + request.DeviceName);
        _allow.HorizontalAlignment = refuse.HorizontalAlignment = HorizontalAlignment.Stretch;
        var buttons = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 20, 0, 0) };
        buttons.ColumnDefinitions.Add(new ColumnDefinition());
        buttons.ColumnDefinitions.Add(new ColumnDefinition());
        buttons.Children.Add(refuse);
        buttons.Children.Add(_allow.At(1));
        _card = new Border
        {
            Style = Look.Style("Floating"), Width = 332, Padding = new Thickness(20),
            Child = Ui.Column(0, head, digits, Ui.Text("两边的数字一样，才点允许。以后这台设备连接时不再询问。", "Text13Soft", TextWrapping.Wrap), buttons),
        };
        Content = _card.Lift();
        AutomationProperties.SetName(this, $"{request.DeviceName} 想连接这台电脑");
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Assertive);
        // The node completes the answer itself when the other side gives up.
        request.Answer.Task.ContinueWith(_ => hub.Ui(Dismiss), TaskScheduler.Default);
    }

    public void Open()
    {
        Moves.Enter(this, new Vector3(0, 36, 0));
        Loaded += (_, _) => _allow.Focus(FocusState.Programmatic);
    }

    /// <summary>Drops frame and shadow when the sheet is the whole content of its own window.</summary>
    public void FillWindow() { _card.Width = double.NaN; _card.BorderThickness = new Thickness(0); _card.Shadow = null; _card.CornerRadius = new CornerRadius(0); }

    private void Answer(bool ok) { _request.Answer.TrySetResult(ok); Dismiss(); }

    public void Dismiss()
    {
        if (_gone) return;
        _gone = true;
        _request.Answer.TrySetResult(false);
        Moves.Exit(this, new Vector3(0, 20, 0), () => Gone?.Invoke());
    }
}

/// <summary>One line at the bottom of the window. The newest message wins.</summary>
public sealed partial class NoticeBar : UserControl
{
    private readonly TextBlock _text = Ui.Text("", "Text13", TextWrapping.Wrap);
    private readonly FontIcon _icon = Ui.Icon("\uE946", 16);
    private readonly Button _action = new() { Style = Look.Style("GhostButton"), Height = 30, Visibility = Visibility.Collapsed };
    private readonly DispatcherTimer _timer = new();
    private Action? _run;

    public NoticeBar()
    {
        IsTabStop = false;
        Visibility = Visibility.Collapsed;
        _text.MaxLines = 3;
        _text.VerticalAlignment = VerticalAlignment.Center;
        var row = new Grid { ColumnSpacing = 8, MinHeight = 30 };
        for (int i = 0; i < 3; i++) row.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        row.Children.Add(_icon);
        row.Children.Add(_text.At(1));
        row.Children.Add(_action.At(2));
        Content = new Border { Style = Look.Style("Floating"), Padding = new Thickness(16, 8, 10, 8), MaxWidth = 520, Child = row }.Lift();
        AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Polite);
        _action.Click += (_, _) => { Hide(); _run?.Invoke(); };
        _timer.Tick += (_, _) => Hide();
        PointerEntered += (_, _) => _timer.Stop();
        PointerExited += (_, _) => _timer.Start();
    }

    public void Show(Notice n)
    {
        _text.Text = n.Text;
        _icon.Glyph = n.Kind == NoticeKind.Warning ? "\uE7BA" : "\uE946";
        _icon.Style = Look.Style(n.Kind == NoticeKind.Warning ? "WarnIcon" : "InfoIcon");
        _run = n.Run;
        _action.Content = n.Action;
        _action.Visibility = n.Action == null ? Visibility.Collapsed : Visibility.Visible;
        Moves.Enter(this, new Vector3(0, 20, 0));
        FrameworkElementAutomationPeer.FromElement(_text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        _timer.Stop();
        _timer.Interval = TimeSpan.FromSeconds(n.Action != null || n.Text.Length > 24 ? 6.5 : 3.6);
        _timer.Start();
    }

    private void Hide() { _timer.Stop(); Moves.Exit(this, new Vector3(0, 10, 0)); }
}

/// <summary>Stays in the corner while someone uses this computer and the main window is not in view.</summary>
public sealed partial class LiveBadge : UserControl
{
    private readonly TextBlock _name = Ui.Text("", "Text13Strong");
    public LiveBadge(Action stop, Action putAway)
    {
        IsTabStop = false;
        var b = Ui.Button("GhostStopButton", "断开", stop, "断开远程控制");
        b.Height = 32;
        var dot = new LiveDot { Margin = new Thickness(4, 0, 0, 0) };
        var text = Ui.Column(0, _name, Ui.Text("正在使用这台电脑", "Text12Soft"));
        text.VerticalAlignment = VerticalAlignment.Center;
        var away = Ui.IconButton("\uE711", "收起提示", putAway, 12);
        away.Width = away.Height = 32;
        var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 0, 8, 0) };
        for (int i = 0; i < 4; i++) row.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        row.Children.Add(dot);
        row.Children.Add(text.At(1));
        row.Children.Add(b.At(2));
        away.Margin = new Thickness(-8, 0, 0, 0);
        row.Children.Add(away.At(3));
        Content = row;
    }
    public string Viewer { set { _name.Text = value; AutomationProperties.SetName(this, value + " 正在使用这台电脑"); } }
}
