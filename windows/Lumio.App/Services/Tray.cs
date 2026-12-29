using System.Runtime.InteropServices;

namespace Lumio.App.Services;

public sealed record TrayItem(string Text, Action? Run, bool Checked = false, bool Default = false);

/// <summary>Notification area icon with a native menu that is built when it opens.</summary>
public sealed class Tray : IDisposable
{
    private const int CallbackMessage = 0x8001;
    private static readonly Dictionary<nint, Tray> All = [];
    private static readonly Native.WndProc Proc = OnMessage;
    private static ushort _class;

    private readonly nint _hwnd, _icon;
    private readonly uint _taskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
    private readonly Action _open;
    private readonly Func<IReadOnlyList<TrayItem?>> _menu;
    private string _tip = "流光";

    public Tray(Action open, Func<IReadOnlyList<TrayItem?>> menu)
    {
        (_open, _menu) = (open, menu);
        nint module = Native.GetModuleHandle(null);
        if (_class == 0)
            _class = Native.RegisterClass(new Native.WNDCLASS { WndProc = Marshal.GetFunctionPointerForDelegate(Proc), Instance = module, ClassName = "LumioTray" });
        // A hidden top-level window, not a message-only one: only those hear "TaskbarCreated".
        _hwnd = Native.CreateWindowEx(0x80, "LumioTray", "Lumio", 0x80000000, 0, 0, 0, 0, 0, 0, module, 0);
        if (_hwnd == 0) { Log.Warn($"tray window failed, error {Marshal.GetLastWin32Error()}"); return; }
        All[_hwnd] = this;
        int size = Native.GetSystemMetrics(49);
        _icon = Native.LoadImage(0, Path.Combine(AppContext.BaseDirectory, "Assets", "lumio.ico"), 1, size, size, 0x10);
        Add();
    }

    private Native.NOTIFYICONDATA Data(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<Native.NOTIFYICONDATA>(), Hwnd = _hwnd, Id = 1, Flags = flags, CallbackMessage = CallbackMessage,
        Icon = _icon, Tip = _tip.Length > 127 ? _tip[..127] : _tip, Info = "", InfoTitle = "",
    };

    private void Add()
    {
        var d = Data(7);
        if (!Native.Shell_NotifyIcon(0, ref d)) Log.Warn("tray icon was not added");
    }

    public string Tip
    {
        set { if (value == _tip) return; _tip = value; var d = Data(4); Native.Shell_NotifyIcon(1, ref d); }
    }

    public void Balloon(string title, string text)
    {
        var d = Data(0x10);
        d.InfoTitle = title.Length > 63 ? title[..63] : title;
        d.Info = text.Length > 255 ? text[..255] : text;
        d.InfoFlags = 4; // own icon
        d.BalloonIcon = _icon;
        Native.Shell_NotifyIcon(1, ref d);
    }

    /// <summary>Asks Windows to draw classic menus in the app's theme. Undocumented but stable since 1903.</summary>
    public static void UseDarkMenus(bool dark)
    {
        try { Native.SetPreferredAppMode(dark ? 2 : 3); Native.FlushMenuThemes(); }
        catch (EntryPointNotFoundException) { Log.Info("dark menus are not available on this Windows"); }
    }

    private void ShowMenu()
    {
        var items = _menu();
        nint menu = Native.CreatePopupMenu();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not { } it) Native.AppendMenu(menu, 0x800, 0, null);
            else Native.AppendMenu(menu, (it.Run == null ? 1u : 0) | (it.Checked ? 8u : 0), (nuint)(i + 1), it.Text);
        }
        Native.GetCursorPos(out var p);
        Native.SetForegroundWindow(_hwnd);
        int chosen = Native.TrackPopupMenu(menu, 0x102, p.X, p.Y, 0, _hwnd, 0);
        Native.PostMessage(_hwnd, 0, 0, 0);
        Native.DestroyMenu(menu);
        if (chosen > 0) items[chosen - 1]?.Run?.Invoke();
    }

    private static nint OnMessage(nint hwnd, uint msg, nint w, nint l)
    {
        if (All.TryGetValue(hwnd, out var me))
        {
            if (msg == CallbackMessage)
            {
                int e = (int)l & 0xFFFF;
                if (e == 0x202) me._open();
                else if (e is 0x205 or 0x7B) me.ShowMenu();
                return 0;
            }
            if (msg == me._taskbarCreated) me.Add();
        }
        return Native.DefWindowProc(hwnd, msg, w, l);
    }

    public void Dispose()
    {
        if (_hwnd == 0) return;
        var d = Data(0);
        Native.Shell_NotifyIcon(2, ref d);
        All.Remove(_hwnd);
        Native.DestroyWindow(_hwnd);
        if (_icon != 0) Native.DestroyIcon(_icon);
    }
}
