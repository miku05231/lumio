using Lumio.App.Motion;
using Lumio.App.Services;
using Lumio.App.Theme;
using Lumio.Core;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Lumio.App.Session;

/// <summary>A session in a window of its own. Its place is remembered for each device.</summary>
public sealed partial class SessionWindow : Window
{
    private static readonly List<SessionWindow> Open_ = [];
    private readonly Hub _hub;
    private readonly SessionView _view;
    private bool _closing;

    public WindowChrome Chrome { get; }
    public SessionController Controller => _view.Controller;

    private SessionWindow(Hub hub, SessionController controller, MainWindow main, ImageSource? picture)
    {
        _hub = hub;
        Title = controller.Name;
        Chrome = new WindowChrome(this, 560, 400);
        _view = new SessionView(hub, controller, Chrome, true);
        Content = _view;
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        var bar = AppWindow.TitleBar;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = Look.Color("Ink", ElementTheme.Dark);
        bar.ButtonInactiveForegroundColor = Look.Color("InkFaint", ElementTheme.Dark);
        bar.ButtonHoverBackgroundColor = Look.Color("Hover", ElementTheme.Dark);
        bar.ButtonPressedBackgroundColor = Look.Color("Press", ElementTheme.Dark);
        _view.Attach(this);
        _view.CloseRequested += End;
        _view.Loaded += (_, _) => _view.Grow(null, picture, null);
        AppWindow.Closing += (_, e) => { if (_closing) return; e.Cancel = true; End(); };

        string? id = controller.Device?.Id;
        if (id != null && Chrome.Restore(hub.Store.Value.Sessions.GetValueOrDefault(id))) _view.KeepSize = true;
        else
        {
            var p = main.AppWindow.Position;
            AppWindow.Move(new(p.X + 40, p.Y + 40));
            Chrome.SizeTo(1120, 680);
        }
    }

    /// <summary>The view of the session window in front, or of any session window when the main window is not to be seen.</summary>
    internal static SessionView? Nearest(bool mainInView) => (Open_.FirstOrDefault(w => !w._closing && w.Chrome.IsForeground) ?? (mainInView ? null : Open_.LastOrDefault(w => !w._closing && w.AppWindow.IsVisible && !w.Chrome.Minimized)))?._view;

    public static SessionWindow? Find(SessionController c) => Open_.FirstOrDefault(w => w.Controller == c);

    public static SessionWindow Open(Hub hub, SessionController controller, MainWindow main, ImageSource? picture, bool fullScreen)
    {
        var w = new SessionWindow(hub, controller, main, picture);
        Open_.Add(w);
        w.Activate();
        if (fullScreen) w._view.SetFullScreen(true);
        if (controller.Session == null) Moves.AfterFrame(() => controller.BeginAsync(w._view.MonitorSize()).Watch("connect"));
        return w;
    }

    private async void End()
    {
        if (_closing) return;
        _closing = true;
        if (Controller.Device?.Id is { } id)
        {
            _hub.Store.Value.Sessions[id] = _view.NormalPlace;
            _hub.Store.Touch();
        }
        _view.EndSmall();
        _view.Leaving = true;
        var closing = Controller.CloseAsync();
        AppWindow.Hide(); // gone with the click; the session ends behind it
        _view.Release();
        Open_.Remove(this);
        Close();
        await closing;
    }
}
