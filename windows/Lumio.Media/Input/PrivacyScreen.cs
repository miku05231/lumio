using System.Runtime.InteropServices;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>Covers the physical displays with black windows that are left out of every capture, so only the viewer sees the desktop.</summary>
public sealed class PrivacyScreen : IPrivacyScreen
{
    private const uint ExcludeFromCapture = 0x11;
    private readonly object _gate = new();
    private readonly List<nint> _covers = [];
    private WindowThread? _thread;
    private Timer? _onTop;
    private bool _on;
    private PrivacyKey? _key;

    /// <summary>Runs when somebody here presses Ctrl+Alt+P. Without it the covers simply go away.</summary>
    public Action? Leave { get; set; }

    public bool On
    {
        get { lock (_gate) return _on; }
        set
        {
            lock (_gate)
            {
                if (_on == value) return;
                if (value) Show();
                else Hide();
                _on = value;
            }
        }
    }

    private void Show()
    {
        _thread = new WindowThread("Lumio privacy", (_, message, _, _) =>
        {
            if (message == 0x7E) _onTop?.Change(300, 1000); // displays changed: cover again soon
            return null;
        }, messageOnly: false);
        AppDomain.CurrentDomain.ProcessExit += OnExit;
        try
        {
            _thread.Invoke(() =>
            {
                _key = new PrivacyKey(() => { if (Leave is { } leave) leave(); else On = false; });
                Cover();
            });
            // Other topmost windows such as the task bar may move above. Uncovered displays are covered again here too.
            _onTop = new Timer(_ => KeepUp(), null, 1000, 1000);
        }
        catch
        {
            Hide();
            throw;
        }
    }

    private void Cover()
    {
        foreach (var w in _covers) DestroyWindow(w);
        _covers.Clear();
        foreach (var d in DisplayCatalog.Read().Where(e => !e.Info.Virtual))
        {
            var i = d.Info;
            // Topmost, no activation, not in the task switcher, and transparent for clicks: remote input must reach the apps below.
            const uint ex = 0x8 | 0x80 | 0x08000000 | 0x80000 | 0x20;
            var w = WindowThread.CreateWindow(ex, 0x80000000, i.Left, i.Top, i.Width, i.Height, 0, (_, message, _, _) => message == 0x84 ? -1 : null);
            _covers.Add(w);
            SetLayeredWindowAttributes(w, 0, 255, 2);
            // Before it becomes visible: a cover that would show up in the capture is worse than none.
            if (!SetWindowDisplayAffinity(w, ExcludeFromCapture))
                throw new NotSupportedException("这个 Windows 版本不支持隐私屏");
            SetWindowPos(w, -1, i.Left, i.Top, i.Width, i.Height, 0x10 | 0x40 /* no activate, show */);
        }
    }

    private void KeepUp()
    {
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (!_on || _thread == null) return;
            _thread.Invoke(() =>
            {
                _key?.ToFront();
                var wanted = DisplayCatalog.Read().Where(e => !e.Info.Virtual).ToList();
                var fits = wanted.Count == _covers.Count;
                for (var i = 0; fits && i < wanted.Count; i++)
                    fits = GetWindowRect(_covers[i], out var r) && (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)
                        == (wanted[i].Info.Left, wanted[i].Info.Top, wanted[i].Info.Width, wanted[i].Info.Height);
                if (!fits) Cover();
                else foreach (var w in _covers) SetWindowPos(w, -1, 0, 0, 0, 0, 0x1 | 0x2 | 0x10);
            });
        }
        catch (Exception ex) { MediaLog.Warn("Privacy screen", ex); }
        finally { Monitor.Exit(_gate); }
    }

    private void Hide()
    {
        AppDomain.CurrentDomain.ProcessExit -= OnExit;
        _onTop?.Dispose();
        _onTop = null;
        var thread = _thread;
        _thread = null;
        if (thread == null) return;
        try
        {
            thread.Invoke(() =>
            {
                foreach (var w in _covers) DestroyWindow(w);
                _covers.Clear();
                _key?.Dispose();
                _key = null;
            });
        }
        finally { thread.Dispose(); } // ending the thread destroys whatever is left
    }

    private void OnExit(object? sender, EventArgs e) => On = false;

    public void Dispose() => On = false;

    [StructLayout(LayoutKind.Sequential)] private struct Area { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Area area);
}
