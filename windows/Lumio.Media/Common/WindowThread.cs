using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Lumio.Media;

/// <summary>A thread with a message loop and one window that is never shown by itself. Windows, hooks and raw input live here,
/// away from the UI thread.</summary>
internal sealed class WindowThread : IDisposable
{
    /// <summary>Handles a message; null passes it to DefWindowProc.</summary>
    public delegate nint? Handler(nint window, uint message, nuint wParam, nint lParam);

    private const uint WmApp = 0x8000, WmQuit = 0x12;
    private static readonly WndProc Procedure = OnMessage;
    private static readonly ConcurrentDictionary<nint, Handler> Handlers = new();
    private static readonly string ClassName = "LumioWindow" + Environment.ProcessId;
    private static ushort _class;
    [ThreadStatic] private static Handler? _creating;

    private readonly Thread _thread;
    private readonly ConcurrentQueue<Action> _work = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private uint _threadId;
    private Exception? _failure;

    public nint Window { get; private set; }

    /// <param name="messageOnly">A message-only window gets no broadcasts such as WM_DISPLAYCHANGE.</param>
    public WindowThread(string name, Handler handler, bool messageOnly, ThreadPriority priority = ThreadPriority.Normal)
    {
        _thread = new Thread(() => Run(handler, messageOnly)) { IsBackground = true, Name = name, Priority = priority };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait();
        if (_failure != null) throw _failure;
    }

    /// <summary>Runs the action on the window thread and waits for it.</summary>
    public void Invoke(Action action)
    {
        if (GetCurrentThreadId() == _threadId) { action(); return; }
        Exception? error = null;
        using var done = new ManualResetEventSlim(false);
        _work.Enqueue(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { done.Set(); }
        });
        if (!PostMessageW(Window, WmApp, 0, 0)) throw new ObjectDisposedException(nameof(WindowThread));
        while (!done.Wait(500))
            if (!_thread.IsAlive) throw new ObjectDisposedException(nameof(WindowThread));
        if (error != null) throw new InvalidOperationException(error.Message, error);
    }

    public static nint CreateWindow(uint exStyle, uint style, int x, int y, int width, int height, nint parent, Handler handler)
    {
        RegisterClass();
        _creating = handler;
        try
        {
            var w = CreateWindowExW(exStyle, ClassName, "Lumio", style, x, y, width, height, parent, 0, GetModuleHandleW(null), 0);
            if (w == 0) throw new Win32Exception();
            Handlers[w] = handler;
            return w;
        }
        finally { _creating = null; }
    }

    private void Run(Handler handler, bool messageOnly)
    {
        using var dpi = new DpiScope();
        try
        {
            _threadId = GetCurrentThreadId();
            Window = CreateWindow(0x08000080 /* no activate, tool window */, 0x80000000 /* popup */, 0, 0, 0, 0, messageOnly ? -3 : 0,
                (w, m, wp, lp) =>
                {
                    if (m != WmApp) return handler(w, m, wp, lp);
                    while (_work.TryDequeue(out var action)) action();
                    return 0;
                });
        }
        catch (Exception ex) { _failure = ex; }
        finally { _ready.Set(); }

        if (_failure != null) return;
        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(msg);
            DispatchMessageW(msg);
        }

        DestroyWindow(Window);
    }

    private static nint OnMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        try
        {
            if (Handlers.TryGetValue(window, out var handler) || (handler = _creating) != null)
            {
                var r = handler(window, message, wParam, lParam);
                if (message == 0x82) Handlers.TryRemove(window, out _); // WM_NCDESTROY
                if (r != null) return r.Value;
            }
        }
        catch (Exception ex) { MediaLog.Error($"Window message {message:X}", ex); }

        return DefWindowProcW(window, message, wParam, lParam);
    }

    private static void RegisterClass()
    {
        lock (Procedure)
        {
            if (_class != 0) return;
            var c = new WndClass
            {
                Size = (uint)Marshal.SizeOf<WndClass>(), Procedure = Marshal.GetFunctionPointerForDelegate(Procedure),
                Instance = GetModuleHandleW(null), ClassName = ClassName, Background = GetStockObject(4 /* black */),
                Cursor = LoadCursorW(0, 32512)
            };
            _class = RegisterClassExW(c);
            if (_class == 0) throw new Win32Exception();
        }
    }

    public void Dispose()
    {
        if (_thread.IsAlive)
        {
            PostThreadMessageW(_threadId, WmQuit, 0, 0);
            if (GetCurrentThreadId() != _threadId) _thread.Join(2000);
        }

        _ready.Dispose();
    }

    private delegate nint WndProc(nint window, uint message, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass
    {
        public uint Size, Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
        public nint IconSmall;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Window;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassExW(in WndClass c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetMessageW(out Msg msg, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(in Msg msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(in Msg msg);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostThreadMessageW(uint thread, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadCursorW(nint instance, nint name);
    [DllImport("gdi32.dll")] private static extern nint GetStockObject(int index);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
}
