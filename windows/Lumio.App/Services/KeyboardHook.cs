using System.Runtime.InteropServices;

namespace Lumio.App.Services;

/// <summary>Low-level keyboard hook on its own thread, installed only while a session wants the keyboard.
/// The handler returns true to keep the key away from Windows.</summary>
public sealed class KeyboardHook : IDisposable
{
    public delegate bool Handler(ushort vk, ushort scan, bool down);

    private readonly Handler _handler;
    private readonly Native.HookProc _proc;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private uint _threadId;

    /// <summary>False when Windows refused the hook; keys then arrive through the window.</summary>
    public bool Installed { get; private set; }

    public KeyboardHook(Handler handler)
    {
        _handler = handler;
        _proc = OnKey;
        _thread = new Thread(Run) { IsBackground = true, Name = "Lumio keyboard", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        _ready.Wait();
    }

    private void Run()
    {
        _threadId = Native.GetCurrentThreadId();
        nint hook = Native.SetWindowsHookEx(13, _proc, Native.GetModuleHandle(null), 0);
        if (hook == 0) Log.Warn($"keyboard hook failed, error {Marshal.GetLastWin32Error()}");
        Installed = hook != 0;
        _ready.Set();
        while (Native.GetMessage(out _, 0, 0, 0) > 0) { }
        if (hook != 0) Native.UnhookWindowsHookEx(hook);
    }

    private nint OnKey(int code, nint w, nint l)
    {
        if (code == 0)
        {
            var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(l);
            bool down = w is 0x100 or 0x104;
            // Bit 15 of the scan code marks extended keys, as in PROTOCOL.md 4.5.
            ushort scan = (ushort)((k.Scan & 0x7FFF) | ((k.Flags & 1) != 0 ? 0x8000u : 0));
            if (k.Vk is > 0 and < 0xFF && _handler((ushort)k.Vk, scan, down)) return 1;
        }
        return Native.CallNextHookEx(0, code, w, l);
    }

    public void Dispose()
    {
        Native.PostThreadMessage(_threadId, 0x12, 0, 0);
        if (Thread.CurrentThread != _thread) _thread.Join(500);
        _ready.Dispose();
    }
}
