using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Lumio.Media;

/// <summary>
/// While enabled and while the viewer window has the focus, every key goes to the callback and none to Windows, including
/// Win, Alt+Tab and Alt+F4. Ctrl+Alt+Shift with a letter stays here and is reported by <see cref="Shortcut"/>, so that there is
/// always a way out.
/// </summary>
public sealed class KeyboardCapture : IDisposable
{
    /// <param name="scanCode">Bit 15 marks an extended key, as in the wire protocol.</param>
    public delegate void KeyHandler(ushort virtualKey, ushort scanCode, bool down);

    private readonly nint _window;
    private readonly KeyHandler _onKey;
    private readonly HookProc _hookProc;
    private readonly FocusProc _focusProc;
    private readonly WindowThread _thread;
    private readonly Dictionary<uint, (ushort Vk, ushort Scan)> _held = [];
    private nint _hook, _focusHook;
    private volatile bool _enabled;
    private bool _ctrl, _alt, _shift;

    /// <summary>Ctrl+Alt+Shift+letter, with the virtual key of the letter. Raised on the hook thread.</summary>
    public event Action<ushort>? Shortcut;

    /// <param name="window">Top-level window of the session.</param>
    /// <param name="onKey">Called on the hook thread; it has to return quickly.</param>
    public KeyboardCapture(nint window, KeyHandler onKey)
    {
        (_window, _onKey, _hookProc, _focusProc) = (window, onKey, OnHook, OnFocus);
        _thread = new WindowThread("Lumio keyboard", (_, _, _, _) => null, messageOnly: true, ThreadPriority.Highest);
    }

    public bool Enabled
    {
        get => _enabled;
        set => _thread.Invoke(() =>
        {
            if (_enabled == value) return;
            if (value)
            {
                _hook = SetWindowsHookExW(13, _hookProc, GetModuleHandleW(null), 0);
                if (_hook == 0) throw new Win32Exception();
                _focusHook = SetWinEventHook(3, 3, 0, _focusProc, 0, 0, 0);
            }
            else
            {
                Unhook();
                LetGo();
            }

            _enabled = value;
        });
    }

    private void Unhook()
    {
        if (_hook != 0) UnhookWindowsHookEx(_hook);
        if (_focusHook != 0) UnhookWinEvent(_focusHook);
        _hook = _focusHook = 0;
    }

    private void OnFocus(nint hook, uint what, nint window, int objectId, int child, uint thread, uint time)
    {
        if (GetForegroundWindow() != _window) LetGo();
    }

    /// <summary>The remote side must not keep keys whose release happens outside of our window.</summary>
    private void LetGo()
    {
        foreach (var (vk, scan) in _held.Values) _onKey(vk, scan, false);
        _held.Clear();
        _ctrl = _alt = _shift = false;
    }

    private nint OnHook(int code, nuint message, in HookData data)
    {
        try
        {
            if (code == 0 && Handle(data)) return 1;
        }
        catch (Exception ex) { MediaLog.Error("Keyboard hook", ex); }

        return CallNextHookEx(_hook, code, message, data);
    }

    private bool Handle(in HookData data)
    {
        const uint extended = 1, injected = 0x10, up = 0x80;
        // Injected keys come from other programs, or from our own host side when a computer connects to itself.
        if ((data.Flags & injected) != 0 || GetForegroundWindow() != _window) return false;
        if ((data.ScanCode & 0x200) != 0) return true; // the Ctrl that Windows invents for AltGr
        var down = (data.Flags & up) == 0;
        var vk = (ushort)data.VirtualKey;
        var isExtended = (data.Flags & extended) != 0 && vk is not (0xA1 or 0x90); // right Shift and Num Lock are reported so without being it
        var id = data.ScanCode << 9 | (isExtended ? 0x100u : 0) | vk;

        switch (vk)
        {
            case 0xA0 or 0xA1: _shift = down; break;
            case 0xA2 or 0xA3: _ctrl = down; break;
            case 0xA4 or 0xA5: _alt = down; break;
        }

        if (down && _ctrl && _alt && _shift && vk is >= 0x41 and <= 0x5A)
        {
            LetGo();
            Shortcut?.Invoke(vk);
            return true;
        }

        var scan = (ushort)(data.ScanCode & 0xFF | (isExtended ? 0x8000u : 0));
        if (down) _held[id] = (vk, scan);
        else if (!_held.Remove(id)) return false; // pressed before we listened: Windows needs the release
        _onKey(vk, scan, down);
        return true;
    }

    public void Dispose()
    {
        try
        {
            _thread.Invoke(() =>
            {
                Unhook();
                LetGo();
                _enabled = false;
            });
        }
        catch (ObjectDisposedException) { return; }

        _thread.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct HookData { public uint VirtualKey, ScanCode, Flags, Time; public nint Extra; }
    private delegate nint HookProc(int code, nuint message, in HookData data);
    private delegate void FocusProc(nint hook, uint what, nint window, int objectId, int child, uint thread, uint time);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookExW(int type, HookProc proc, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nuint message, in HookData data);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint first, uint last, nint module, FocusProc proc, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
}
