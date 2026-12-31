using Lumio.App.Services;
using Lumio.Core;

namespace Lumio.App.Session;

/// <summary>Registers the configurable global combos on the session window while the view is in use.</summary>
internal sealed class SessionHotkeys : IDisposable
{
    private static readonly string[] Global = ["fullscreen", "mute", "small", "end", "boss"];
    private readonly SessionView _view;
    private readonly nint _hwnd;
    private readonly Dictionary<int, string> _ids = [];
    private readonly List<string> _held = [];
    private bool _subscribed;
    private (bool Over, bool Full, bool Hidden) _for;

    public SessionHotkeys(SessionView view)
    {
        _view = view;
        _hwnd = view.Chrome.Hwnd;
        Apply();
    }

    private void Apply()
    {
        if (!_subscribed) { _view.Chrome.Hotkey += OnHotkey; _view.Chrome.App.Changed += OnWindow; _subscribed = true; }
        Release();
        _for = Now;
        var map = Shortcuts.Current(_view.Hub.Store.Value.Shortcuts);
        int id = 0x4100;
        foreach (var action in Global)
        {
            int mine = id++;
            // After the end nothing is left to control: only the way out of full screen, and back for a hidden window.
            if (_for.Over && !(action == "fullscreen" && _for.Full) && !(action == "boss" && _for.Hidden)) continue;
            if (Shortcuts.Parse(map.GetValueOrDefault(action)) is not { } p) continue;
            if (Native.RegisterHotKey(_hwnd, mine, p.Mods | Shortcuts.NoRepeat, p.Vk))
            {
                _ids[mine] = action;
                _held.Add(p.Text);
                Shortcuts.Own.Add(p.Text);
            }
            else
            {
                Log.Info($"hotkey {p.Text} for {action} is in use by another program");
            }
        }
    }

    private void Release()
    {
        foreach (int id in _ids.Keys) Native.UnregisterHotKey(_hwnd, id);
        _ids.Clear();
        foreach (var text in _held) Shortcuts.Own.Remove(text);
        _held.Clear();
    }

    private void OnHotkey(int id)
    {
        if (_ids.TryGetValue(id, out var action)) _view.OnHotkey(action);
    }

    private (bool, bool, bool) Now => _view.Controller.Phase == SessionPhase.Ended ? (true, _view.Chrome.FullScreen, !_view.Chrome.App.IsVisible) : default;

    /// <summary>After the end of a session the combinations belong to other programs again.</summary>
    public void Check() { if (_for != Now) Apply(); }

    private void OnWindow(Microsoft.UI.Windowing.AppWindow window, Microsoft.UI.Windowing.AppWindowChangedEventArgs e) { if (e.DidVisibilityChange) Check(); }

    /// <summary>Whether Windows gave this combination to this window.</summary>
    public bool Has(string action) => _ids.ContainsValue(action);

    /// <summary>Re-reads the saved shortcuts, e.g. after the settings page changed one.</summary>
    public void Refresh() => Apply();

    public void Dispose()
    {
        if (_subscribed) { _view.Chrome.Hotkey -= OnHotkey; _view.Chrome.App.Changed -= OnWindow; _subscribed = false; }
        Release();
    }
}
