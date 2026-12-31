using System.Runtime.InteropServices;

namespace Lumio.Media;

/// <summary>Ctrl+Alt+P for whoever sits in front of the covered displays. A registered combination may belong to another program, and
/// then nobody here could get the picture back; this one sees the keys before any program does. Create and dispose it on a thread with a
/// message loop.</summary>
public sealed class PrivacyKey : IDisposable
{
    private const int KeyboardHook = 13;
    private readonly HookProc _procedure; // must live as long as the hook
    private readonly Action _pressed;
    private nint _hook;
    // Own notes: a session in full screen swallows Ctrl and Alt, and then Windows does not know that they are down.
    private bool _ctrl, _alt;

    public PrivacyKey(Action pressed)
    {
        _pressed = pressed;
        _procedure = OnKey;
        ToFront();
    }

    /// <summary>The hook that was set last is asked first. Another one, such as that of a session on this computer, may have come later, and
    /// Windows drops a hook that was once too slow; so this is repeated while the covers are up.</summary>
    public void ToFront()
    {
        var fresh = SetWindowsHookExW(KeyboardHook, _procedure, GetModuleHandleW(null), 0);
        if (fresh == 0) { MediaLog.Warn($"Privacy key: no hook, error {Marshal.GetLastWin32Error()}"); return; }
        if (_hook != 0) UnhookWindowsHookEx(_hook);
        _hook = fresh;
    }

    /// <summary>Notes a Ctrl or Alt key that is pressed or let go here.</summary>
    internal void Note(uint message, uint key, uint flags)
    {
        if ((flags & 0x12) != 0) return;
        bool down = message is 0x100 or 0x104;
        if (key is 0xA2 or 0xA3 or 0x11) _ctrl = down;
        else if (key is 0xA4 or 0xA5 or 0x12) _alt = down;
    }

    internal bool Ctrl => _ctrl || Down(0x11);
    internal bool Alt => _alt || Down(0x12);

    public bool Active => _hook != 0;
    /// <summary>Keys that came by, for the test.</summary>
    internal int Seen;

    /// <summary>Only a key that is really pressed here, never one that a viewer sends.</summary>
    public static bool Lifts(uint message, uint key, uint flags, bool ctrl, bool alt) =>
        message is 0x100 or 0x104 && key == 0x50 && (flags & 0x12) == 0 && ctrl && alt;

    private nint OnKey(int code, nuint message, nint data)
    {
        if (code == 0)
        {
            Seen++;
            var k = Marshal.PtrToStructure<Key>(data);
            Note((uint)message, k.VirtualKey, k.Flags);
            if (Lifts((uint)message, k.VirtualKey, k.Flags, Ctrl, Alt))
            {
                // Not here: taking the covers away ends this very thread.
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { _pressed(); }
                    catch (Exception ex) { MediaLog.Warn("Privacy key", ex); }
                });
                return 1;
            }
        }
        return CallNextHookEx(0, code, message, data);
    }

    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    public void Dispose()
    {
        if (_hook != 0) UnhookWindowsHookEx(_hook);
        _hook = 0;
    }

    private delegate nint HookProc(int code, nuint message, nint data);
    [StructLayout(LayoutKind.Sequential)] private struct Key { public uint VirtualKey, ScanCode, Flags, Time; public nuint Extra; }
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookExW(int kind, HookProc procedure, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nuint message, nint data);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
}
