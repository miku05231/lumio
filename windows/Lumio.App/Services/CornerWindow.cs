using Lumio.App.Motion;
using Lumio.App.Theme;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Lumio.App.Services;

/// <summary>Small borderless window in the lower right corner, above other windows, shown without taking the focus.</summary>
public sealed partial class CornerWindow : Window
{
    private readonly WindowChrome _chrome;
    private readonly Grid _root = new() { Style = Look.Style("CornerRoot") };
    private readonly int _w, _h;

    public CornerWindow(Hub hub, UIElement content, int width, int height, string title)
    {
        (_w, _h) = (width, height);
        Title = title;
        _root.Children.Add(content);
        _root.RequestedTheme = hub.Settings.Theme switch { "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        Content = _root;
        ExtendsContentIntoTitleBar = true;
        var p = OverlappedPresenter.CreateForContextMenu();
        p.IsAlwaysOnTop = true;
        p.IsResizable = p.IsMaximizable = p.IsMinimizable = false;
        p.SetBorderAndTitleBar(true, false);
        AppWindow.SetPresenter(p);
        AppWindow.IsShownInSwitchers = false;
        _chrome = new WindowChrome(this, 80, 40);
        _chrome.Round(true);
    }

    public void ShowQuietly()
    {
        Place();
        AppWindow.Show(false);
        Place();
        Moves.Enter(_root, new System.Numerics.Vector3(0, 16, 0));
    }

    private void Place()
    {
        var area = DisplayArea.Primary.WorkArea;
        double s = _chrome.Scale;
        int w = (int)(_w * s), h = (int)(_h * s), gap = (int)(16 * s);
        AppWindow.MoveAndResize(new(area.X + area.Width - w - gap, area.Y + area.Height - h - gap, w, h));
    }

    public WindowChrome Chrome => _chrome;
}
