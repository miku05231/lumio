using System.Diagnostics;
using System.Net;

namespace Lumio.App.Services;

/// <summary>Switches on full control of an Android phone: starts the helper inside the Lumio app of the phone over USB debugging.
/// The helper runs until the phone restarts and accepts input from the Lumio app of the phone only.</summary>
internal static class PhoneControl
{
    public sealed record Result(bool Ok, string Message);

    private const string Package = "app.lumio.cast";

    public static string? Adb()
    {
        foreach (var path in new[] { Environment.GetEnvironmentVariable("LUMIO_ADB"), Path.Combine(AppContext.BaseDirectory, "adb", "adb.exe") })
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
        return null;
    }

    /// <summary>Starts the helper on the phone with this address. A running one is replaced only when asked for.</summary>
    public static async Task<Result> EnableAsync(string? address, bool replace)
    {
        if (Adb() is not { } adb) return new(false, "缺少 adb 组件，请重新安装流光");
        try
        {
            var list = (await RunAsync(adb, "devices")).Split('\n').Select(l => l.Trim().Split('\t')).Where(p => p.Length == 2).ToList();
            var ready = list.Where(p => p[1] == "device").Select(p => p[0]).ToList();
            if (ready.Count == 0)
                return new(false, list.Any(p => p[1] == "unauthorized") ? "请在手机上允许这台电脑进行 USB 调试，然后再试一次" : "没有找到手机。请打开手机的 USB 调试，用数据线连上这台电脑");
            string? phone = null;
            var wanted = Host(address);
            foreach (var serial in ready)
            {
                var own = await RunAsync(adb, "-s", serial, "shell", "ip -o -4 addr show");
                if (wanted != null && own.Contains($" {wanted}/")) { phone = serial; break; }
            }
            if (wanted == null && ready.Count == 1) phone = ready[0];
            if (phone == null) return new(false, "数据线连着的不是正在看的这台手机");
            var answer = await RunAsync(adb, "-s", phone, "shell", (replace ? "" : Present) + Script);
            Log.Info("full control: " + answer.Trim().ReplaceLineEndings(" "));
            if (answer.Contains("LUMIO-THERE")) return new(true, "完整控制已开启");
            if (answer.Contains("LUMIO-RUNNING")) return new(true, "完整控制已开启");
            return new(false, answer.Contains("LUMIO-MISSING") ? "这台手机上没有安装流光" : "手机没有接受。请确认手机上的流光是最新版");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException or IOException)
        {
            Log.Error("full control", e);
            return new(false, "没能连上手机的 USB 调试");
        }
    }

    // One that was started from the installed version of the app is as good as a new one.
    private const string Present = "for p in $(pidof lumio_control); do tr '\\0' '\\n' </proc/$p/environ | grep -qx \"CLASSPATH=$(pm path " + Package + " | head -n 1 | cut -d: -f2)\" && echo LUMIO-THERE && exit; done; ";

    // The old helper goes first: after an update of the app it belongs to another version.
    private const string Script =
        "a=$(pm path " + Package + " | head -n 1 | cut -d: -f2); [ -z \"$a\" ] && echo LUMIO-MISSING && exit; " +
        "u=$(stat -c %u /data/data/" + Package + " 2>/dev/null); [ -z \"$u\" ] && u=$(cmd package list packages -U " + Package + " | grep 'package:" + Package + " ' | sed 's/.*uid://'); " +
        "for p in $(pidof lumio_control); do kill $p; done; " +
        "CLASSPATH=$a setsid app_process /system/bin --nice-name=lumio_control " + Package + ".shell.ShellMain $u >/data/local/tmp/lumio-control.log 2>&1 </dev/null & " +
        "sleep 1.5; pidof lumio_control >/dev/null && echo LUMIO-RUNNING $u; cat /data/local/tmp/lumio-control.log";

    private static string? Host(string? address)
    {
        if (string.IsNullOrEmpty(address)) return null;
        if (IPAddress.TryParse(address, out var ip)) return ip.ToString();
        return IPEndPoint.TryParse(address, out var end) ? end.Address.ToString() : null;
    }

    private static async Task<string> RunAsync(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in arguments) start.ArgumentList.Add(a);
        using var p = Process.Start(start) ?? throw new InvalidOperationException("adb did not start");
        // The server that the first call leaves behind may keep the pipes open, so what has arrived counts, not their end.
        var output = new System.Text.StringBuilder();
        var end = new TaskCompletionSource();
        p.OutputDataReceived += (_, e) => { if (e.Data == null) end.TrySetResult(); else lock (output) output.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await p.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { p.Kill(); throw new TimeoutException("adb did not answer"); }
        await Task.WhenAny(end.Task, Task.Delay(800));
        lock (output) return output.ToString();
    }
}
