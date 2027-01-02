using System.Diagnostics;
using System.Runtime.InteropServices;
using Lumio.App.Services;
using Lumio.Core;

namespace Lumio.App;

internal sealed partial class Checks
{
    [DllImport("ntdll.dll")] private static extern int NtSuspendProcess(nint process);
    [DllImport("ntdll.dll")] private static extern int NtResumeProcess(nint process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);

    private static void CollectAll()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private async Task<bool> RealShowAsync(string mode)
    {
        // A test never offers control of this computer, even if the preset file forgot to turn it off.
        _hub.Settings.AllowControl = false;
        _hub.Settings.HostAtStart = false;
        _hub.SaveSettings();
        await _hub.Node.StartAsync();
        await PerfShowAsync();
        Line($"real {mode}: connected target {_options.Connect ?? "127.0.0.1"} demo={_hub.Parts.Demo}");
        return true;
    }

    private async Task<Lumio.App.Session.SessionView?> OpenRealAsync(string target)
    {
        _main.Connect(target, StreamMode.Mirror, null);
        var view = _main.Session;
        if (view == null) { Line("real: no session view was created", true); return null; }
        view.KeepSize = true;
        bool streaming = await Eventually(() => view.Controller.Phase == SessionPhase.Streaming, 9000);
        bool frame = streaming && await Eventually(() => view.Surface.Visibility == Microsoft.UI.Xaml.Visibility.Visible, 6000);
        if (!streaming || !frame) Line($"real: session did not show a picture phase={view.Controller.Phase} reason={view.Controller.EndReason} streaming={streaming} frame={frame}", true);
        return streaming && frame ? view : null;
    }

    private async Task<bool> CloseRealAsync(Lumio.App.Session.SessionView view)
    {
        view.RequestClose();
        bool gone = await Eventually(() => _main.Session == null, 7000);
        if (gone) await Task.WhenAny(_main.Closing, Task.Delay(7000));
        return gone && _main.Closing.IsCompleted;
    }

    private async Task RealMemoryAsync()
    {
        string target = _options.Connect ?? "127.0.0.1";
        await RealShowAsync("memory");
        await Task.Delay(500);
        using var proc = Process.GetCurrentProcess();
        CollectAll();
        await Task.Delay(400);
        Metric("real memory baseline", proc);
        int cycles = int.TryParse(Environment.GetEnvironmentVariable("LUMIO_REAL_CYCLES"), out int wanted) ? wanted : 30;
        int done = 0;
        for (int i = 1; i <= cycles; i++)
        {
            var clock = Stopwatch.StartNew();
            var view = await OpenRealAsync(target);
            if (view == null) { Line($"real memory cycle {i}: failed to start", true); break; }
            await Task.Delay(400);
            long openMs = clock.ElapsedMilliseconds;
            bool closed = await CloseRealAsync(view);
            if (!closed) { Line($"real memory cycle {i}: close did not settle (sessionGone={_main.Session == null})", true); break; }
            done++;
            await Task.Delay(350);
            CollectAll();
            await Task.Delay(250);
            Metric($"real memory cycle {i:00} openedMs={openMs} closedMs={clock.ElapsedMilliseconds} phase={view.Controller.Phase}", proc);
        }
        Ok(done == cycles, $"real core opened and closed {done}/{cycles} sessions");
        CollectAll();
        await Task.Delay(700);
        Metric("real memory end", proc);
    }

    private Task StartupCheckAsync()
    {
        string name = "Lumio-Test-" + Environment.ProcessId;
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
        if (key?.GetValue(name) != null) { Line("startup: a stale test value existed and is left alone", true); return Task.CompletedTask; }
        try
        {
            Startup.Apply(true, name: name);
            using (var read = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
            {
                string? value = read?.GetValue(name) as string;
                Ok(value != null && value.Contains("--minimized") && value.TrimStart('"').StartsWith(Environment.ProcessPath ?? "?", StringComparison.OrdinalIgnoreCase), $"startup test value '{name}' written: {value}");
            }
            Startup.Apply(false, name: name);
            using (var read = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
            {
                Ok(read?.GetValue(name) == null, $"startup test value '{name}' removed");
            }
        }
        catch (Exception e)
        {
            Line($"startup test failed: {e.Message}", true);
            try { Startup.Apply(false, name: name); } catch (Exception undo) { Line("startup test cleanup failed: " + undo.Message, true); }
        }
        return Task.CompletedTask;
    }

    private async Task RealAsync(string what)
    {
        var modes = what.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (modes.Contains("real-memory")) await RealMemoryAsync();
        if (modes.Contains("real-quick")) await RealQuickAsync();
        if (modes.Contains("real")) await RealSessionsAsync();
#if REAL_CORE
        if (modes.Contains("real-mutehost")) await RealMuteHostAsync();
#endif
        CollectAll();
    }
}
