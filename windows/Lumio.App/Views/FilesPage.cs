using System.Collections.Specialized;
using System.Numerics;
using Lumio.App.Controls;
using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Theme;
using Lumio.Core;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Lumio.App.Views;

public sealed partial class FilesPage : UserControl, IPage
{
    private readonly Hub _hub;
    private readonly MainWindow _window;
    private readonly WrapRow _targets = new();
    private readonly TextBlock _targetHint = Ui.Text("", "Text13Soft", TextWrapping.Wrap);
    private readonly Group _running = new("正在传输"), _finished = new("记录");
    private readonly StackPanel _empty;
    private readonly Button _clear;

    public FilesPage(Hub hub, MainWindow window)
    {
        (_hub, _window) = (hub, window);
        IsTabStop = false;
        var head = new Grid { MinHeight = 40, ColumnSpacing = 8 };
        for (int i = 0; i < 3; i++) head.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 0 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var title = Ui.Text("文件", "Text28");
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        _clear = Ui.Button("GhostButton", "清除记录", hub.ClearFinished);
        head.Children.Add(title);
        head.Children.Add(_clear.At(1));
        head.Children.Add(Ui.Button("PlainButton", "打开接收文件夹", () => hub.Reveal(null)).At(2));

        var send = new Border
        {
            Style = Look.Style("Panel"), Padding = new Thickness(20), Margin = new Thickness(0, 20, 0, 0),
            Child = Ui.Column(4, Ui.Text("发送给", "Text15Strong"), _targetHint, _targets),
        };
        _targets.Margin = new Thickness(0, 12, 0, 0);
        _empty = Ui.Column(4, Ui.Text("还没有传过文件", "Text15Strong"), _folderHint);
        _empty.Margin = new Thickness(0, 28, 0, 0);

        Content = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled,
            Content = new StackPanel { Padding = new Thickness(28, 12, 36, 36), Children = { head, send, _empty, _running, _finished } },
        };
        hub.Transfers.CollectionChanged += OnTransfers;
        hub.DevicesChanged += ShowTargets;
        ShowTargets();
        Rebuild();
    }

    public void Shown() { ShowTargets(); _finished.Retell(); }

    private readonly TextBlock _folderHint = Ui.Text("", "Text13Soft", TextWrapping.Wrap);

    private void ShowTargets()
    {
        _folderHint.Text = $"收到的文件放在 {_hub.DownloadFolder}，可以在设置里换地方。";
        var ready = _hub.Node.Devices.Where(d => d is { Online: true, Trusted: true }).ToList();
        // Devices report again and again; the tiles change only when one of them does.
        var wanted = ready.Select(d => (d.Id, d.Name, d.Kind)).ToList();
        if (!wanted.SequenceEqual(_tiles))
        {
            _tiles = wanted;
            _targets.Children.Clear();
            foreach (var d in ready) _targets.Children.Add(new TargetTile(_hub, _window, d.Id, d.Name, d.Kind));
        }
        _targetHint.Text = ready.Count == 0 ? "现在没有可以接收的设备。对方要在线，并且和这台电脑配对过。" : "把文件拖到一台设备上，或点一下设备来挑选文件。";
        _targets.Visibility = ready.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private List<(string Id, string Name, DeviceKind Kind)> _tiles = [];

    private void OnTransfers(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild();

    private void Rebuild()
    {
        _running.Show(_hub, _hub.Transfers.Where(t => t.Live).ToList(), Rebuild);
        _finished.Show(_hub, _hub.Transfers.Where(t => !t.Live).ToList(), Rebuild);
        _empty.Visibility = _hub.Transfers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _clear.Visibility = _hub.Transfers.Any(t => !t.Live) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A heading and its rows. Rows stay as long as their transfer stays in the group, so that a file that is done moves
    /// nothing but itself, and no button is replaced under the pointer.</summary>
    private sealed partial class Group : StackPanel
    {
        private readonly StackPanel _box = new();
        private readonly List<(Transfer Of, TransferRow Row, StackPanel Cell)> _rows = [];
        private bool _filled;

        public Group(string name)
        {
            var title = Ui.Text(name, "Text20");
            title.Margin = new Thickness(0, 28, 0, 8);
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
            Children.Add(title);
            Children.Add(new Border { Style = Look.Style("Panel"), Child = _box });
            Visibility = Visibility.Collapsed;
        }

        public void Show(Hub hub, IReadOnlyList<Transfer> items, Action regroup)
        {
            for (int i = _rows.Count - 1; i >= 0; i--) if (!items.Contains(_rows[i].Of)) Remove(i);
            for (int i = 0; i < items.Count; i++)
            {
                if (i < _rows.Count && _rows[i].Of == items[i]) { _rows[i].Row.Retell(); continue; }
                int at = _rows.FindIndex(r => r.Of == items[i]);
                if (at >= 0) Remove(at); // another order, which the hub never makes by itself
                // A row belongs to one place for its whole life: WinUI refuses to take a live one into another parent.
                var row = new TransferRow(hub, items[i]);
                row.Regroup += regroup;
                var cell = new StackPanel { Children = { new Border { Style = Look.Style("Hairline"), Margin = new Thickness(68, 0, 20, 0) }, row } };
                _rows.Insert(i, (items[i], row, cell));
                _box.Children.Insert(i, cell);
                if (_filled && at < 0) Moves.Enter(row, new Vector3(0, 6, 0));
            }
            for (int i = 0; i < _rows.Count; i++) _rows[i].Cell.Children[0].Visibility = i == 0 ? Visibility.Collapsed : Visibility.Visible;
            Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            _filled = true;
        }

        public void Retell() { foreach (var r in _rows.ToList()) r.Row.Retell(); }

        private void Remove(int i)
        {
            _rows[i].Row.Detach();
            _box.Children.Remove(_rows[i].Cell);
            _rows.RemoveAt(i);
        }
    }
}

/// <summary>Left to right, next line when full.</summary>
public sealed partial class WrapRow : Panel
{
    private const double Gap = 8;
    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size a) => Layout(a.Width, false);
    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size f) { Layout(f.Width, true); return f; }
    private Windows.Foundation.Size Layout(double width, bool arrange)
    {
        double x = 0, y = 0, row = 0, max = 0;
        foreach (var c in Children)
        {
            if (!arrange) c.Measure(new(width, double.PositiveInfinity));
            var s = c.DesiredSize;
            if (x > 0 && x + s.Width > width) { x = 0; y += row + Gap; row = 0; }
            if (arrange) c.Arrange(new(x, y, s.Width, s.Height));
            x += s.Width + Gap;
            max = Math.Max(max, x - Gap);
            row = Math.Max(row, s.Height);
        }
        return new(max, y + row);
    }
}

/// <summary>A device as a place to drop files on.</summary>
public sealed partial class TargetTile : UserControl
{
    public TargetTile(Hub hub, MainWindow window, string id, string called, DeviceKind kind)
    {
        IsTabStop = false;
        var icon = Ui.Icon(Ui.KindGlyph(kind), 18);
        var name = Ui.Text(called, "Text13Strong");
        name.VerticalAlignment = VerticalAlignment.Center;
        name.MaxWidth = 200;
        var b = Ui.Button("TileButton", Ui.Row(8, icon, name), () => hub.Do("打不开文件选择", async () =>
        {
            var files = await Pick.FilesAsync(window.Chrome.Hwnd);
            if (files.Count > 0) Send(files);
        }), "选择文件发送给 " + called);
        b.Padding = new Thickness(16, 0, 16, 0);
        b.AllowDrop = true;
        b.DragOver += (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "发送到" + called;
            b.Style = Look.Style("TileButtonOn");
        };
        b.DragLeave += (_, _) => b.Style = Look.Style("TileButton");
        b.Drop += async (_, e) =>
        {
            b.Style = Look.Style("TileButton");
            var hold = e.GetDeferral();
            try { Send((await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p != "").ToList()); }
            catch (Exception x) { Log.Error("drop", x); hub.Say("读不到拖入的文件", NoticeKind.Warning); }
            finally { hold.Complete(); }
        };
        Content = b;

        // The device may have got another address since the tile was made.
        void Send(IReadOnlyList<string> files)
        {
            if (hub.Device(id) is { } d) hub.Send(d, files); else hub.Say($"{called}不在线", NoticeKind.Warning);
        }
    }
}

/// <summary>Thin progress line whose fill is moved by the compositor.</summary>
public sealed partial class ProgressLine : UserControl
{
    private readonly Border _fill = new() { Style = Look.Style("ProgressFill"), HorizontalAlignment = HorizontalAlignment.Stretch };
    private double _part;

    public ProgressLine()
    {
        IsTabStop = false;
        Height = 4;
        Content = new Border { Style = Look.Style("ProgressTrack"), Child = _fill };
        SizeChanged += (_, _) => Place(false);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    public double Part { set { _part = value; Place(true); } }

    private void Place(bool animate)
    {
        var v = Moves.Visual(_fill);
        var clip = v.Clip as InsetClip ?? v.Compositor.CreateInsetClip();
        if (v.Clip == null) { clip.RightInset = (float)ActualWidth; v.Clip = clip; }
        float right = (float)(ActualWidth * (1 - _part));
        if (animate) Moves.Settle(clip, "RightInset", right); else { clip.StopAnimation("RightInset"); clip.RightInset = right; }
    }
}

public sealed partial class TransferRow : UserControl
{
    private readonly Hub _hub;
    private readonly Transfer _t;
    private readonly TextBlock _note = Ui.Text("", "Text13Soft");
    private readonly RollingText _percent = new("Text13Strong") { VerticalAlignment = VerticalAlignment.Center };
    private readonly ProgressLine _bar = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly StackPanel _buttons = Ui.Row(4);
    private TransferState _shown = (TransferState)(-1);
    private int _group = -1;
    public event Action? Regroup;

    public TransferRow(Hub hub, Transfer t)
    {
        (_hub, _t) = (hub, t);
        IsTabStop = false;
        var icon = new Border { Style = Look.Style("KindTile"), Width = 36, Height = 36, Child = Ui.Icon(t.Incoming ? "\uE896" : "\uE898", 16), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        var name = Ui.Text(t.Name, "Text15");
        ToolTipService.SetToolTip(name, t.Name);
        var middle = Ui.Column(0, name, _note, _bar);
        middle.VerticalAlignment = VerticalAlignment.Center;
        _buttons.VerticalAlignment = VerticalAlignment.Center;
        var g = new Grid { ColumnSpacing = 12, Padding = new Thickness(20, 12, 12, 12), MinHeight = 68 };
        for (int i = 0; i < 4; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        g.Children.Add(icon);
        g.Children.Add(middle.At(1));
        g.Children.Add(_percent.At(2));
        g.Children.Add(_buttons.At(3));
        Content = g;
        t.Changed += Show;
        Show();
    }

    public void Detach() => _t.Changed -= Show;

    /// <summary>"Just now" does not stay true for a row that stays.</summary>
    public void Retell() => Show();

    private void Show()
    {
        bool live = _t.Live;
        string way = _t.Incoming ? $"来自{_t.Device}" : $"发给{_t.Device}";
        _note.Style = Look.Style(_t.State == TransferState.Failed ? "Text13Amber" : "Text13Soft");
        _note.Text = _t.State switch
        {
            TransferState.Waiting => $"{way}  排队中",
            TransferState.Running => $"{way}  {Units.Size(_t.Done)} / {Units.Size(_t.Size)}" + (_t.BytesPerSecond > 0 ? $"  {Units.Size((long)_t.BytesPerSecond)}/s  {Units.Left((_t.Size - _t.Done) / _t.BytesPerSecond)}" : ""),
            TransferState.Done => $"{way}  {Units.Size(_t.Size)}  {Units.Ago(_t.At)}",
            TransferState.Canceled => $"{way}  已取消",
            _ => $"{way}  {_t.Error ?? "没有完成"}",
        };
        _bar.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        _percent.Visibility = _t.State == TransferState.Running ? Visibility.Visible : Visibility.Collapsed;
        _percent.Text = $"{_t.Part * 100:0}%";
        _bar.Part = _t.Part;
        AutomationProperties.SetName(this, $"{_t.Name}，{_note.Text}{(live ? $"，{_t.Part * 100:0}%" : "")}");
        int group = live ? 0 : 1;
        if (_shown != _t.State) { _shown = _t.State; Buttons(); }
        if (_group != group && _group >= 0) { _group = group; Regroup?.Invoke(); }
        _group = group;
    }

    private void Buttons()
    {
        _buttons.Children.Clear();
        if (_t.Live && !_t.Incoming) _buttons.Children.Add(Ui.IconButton("\uE711", "取消发送 " + _t.Name, () => _hub.CancelTransfer(_t), 14));
        if (_t.State is TransferState.Failed or TransferState.Canceled && !_t.Incoming) _buttons.Children.Add(Ui.Button("GhostButton", "重试", () => _hub.Retry(_t), "重新发送 " + _t.Name));
        if (_t.State == TransferState.Done && _t.Path != null) _buttons.Children.Add(Ui.IconButton("\uE8B7", "打开所在文件夹", () => _hub.Reveal(_t.Path)));
    }
}
