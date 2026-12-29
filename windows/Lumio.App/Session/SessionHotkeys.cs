using Lumio.App.Services;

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

    public SessionHotkeys(SessionView view)
    {
        _view = view;
        _hwnd = view.Chrome.Hwnd;
        Apply();
    }

    private void Apply()
    {
        if (!_subscribed) { _view.Chrome.Hotkey += OnHotkey; _subscribed = true; }
        Release();
        var map = Shortcuts.Current(_view.Hub.Store.Value.Shortcuts);
        int id = 0x4100;
        foreach (var action in Global)
        {
            int mine = id++;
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

    /// <summary>Whether Windows gave this combination to this window.</summary>
    public bool Has(string action) => _ids.ContainsValue(action);

    /// <summary>Re-reads the saved shortcuts, e.g. after the settings page changed one.</summary>
    public void Refresh() => Apply();

    public void Dispose()
    {
        if (_subscribed) { _view.Chrome.Hotkey -= OnHotkey; _subscribed = false; }
        Release();
    }
}
