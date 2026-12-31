using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lumio.Core;
using Microsoft.Win32;

namespace Lumio.App.Services;

/// <summary>One running copy per user. A second start hands its arguments over and leaves.</summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipe;
    private readonly CancellationTokenSource _stop = new();
    private bool _disposed;
    public bool First { get; }
    public event Action<string[]>? Called;

    public SingleInstance(string key)
    {
        _pipe = $"{key}-{Environment.UserName}-{Process.GetCurrentProcess().SessionId}";
        _mutex = new Mutex(true, "Local\\" + _pipe, out bool first);
        First = first;
    }

    public void Listen() => Task.Run(ListenAsync).Watch("instance pipe");

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            await using var server = new NamedPipeServerStream(_pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await server.WaitForConnectionAsync(_stop.Token);
            try
            {
                using var reader = new StreamReader(server, Encoding.UTF8);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(2000);
                string text = await reader.ReadToEndAsync(limit.Token);
                if (JsonSerializer.Deserialize<string[]>(text) is { } args) Called?.Invoke(args);
            }
            catch (Exception e) when (e is IOException or JsonException or OperationCanceledException && !_stop.IsCancellationRequested) { Log.Error("instance message", e); }
        }
    }

    public bool Forward(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(1500);
            client.Write(JsonSerializer.SerializeToUtf8Bytes(args));
            return true;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { Log.Error("running copy did not answer", e); return false; }
    }

    public void Dispose()
    {
        // Given back early when the program ends slowly, and once more at the very end.
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        try { if (First) _mutex.ReleaseMutex(); }
        catch (ApplicationException) { /* from another thread than the one that made it: closing it is enough */ }
        _mutex.Dispose();
    }
}

public static class Startup
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Adds or removes the sign-in entry of the current user.</summary>
    public static void Apply(bool on, string path = Run, string name = "Lumio")
    {
        using var key = Registry.CurrentUser.CreateSubKey(path);
        if (on) key.SetValue(name, $"\"{Environment.ProcessPath}\" --minimized");
        else key.DeleteValue(name, false);
    }
}

public static class LocalNet
{
    /// <summary>The address other devices on the network can type in: the one of the adapter with a gateway.</summary>
    public static string? Address()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp))
                .Select(n => (Type: n.NetworkInterfaceType, Ip: n.GetIPProperties()))
                .Where(x => x.Ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && g.Address.ToString() != "0.0.0.0"))
                .OrderBy(x => x.Type == NetworkInterfaceType.Ethernet ? 0 : 1)
                .SelectMany(x => x.Ip.UnicastAddresses).FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString();
        }
        catch (NetworkInformationException e) { Log.Error("network address", e); return null; }
    }

    /// <summary>Checks "address", "address:port", "[v6]:port" or a host name. Null means fine, otherwise the reason.</summary>
    public static string? Problem(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return "请输入地址，例如 192.168.1.20";
        string host = text, port = "";
        if (text.StartsWith('['))
        {
            int end = text.IndexOf(']');
            if (end < 0) return "IPv6 地址缺少右方括号";
            host = text[1..end];
            if (end + 1 < text.Length) { if (text[end + 1] != ':') return "端口前需要冒号"; port = text[(end + 2)..]; if (port == "") return "冒号后面缺少端口"; }
            if (!System.Net.IPAddress.TryParse(host, out var six) || six.AddressFamily != AddressFamily.InterNetworkV6) return "这不是有效的 IPv6 地址";
        }
        else if (text.Count(c => c == ':') == 1)
        {
            int c = text.IndexOf(':');
            (host, port) = (text[..c], text[(c + 1)..]);
            if (port == "") return "冒号后面缺少端口";
        }
        if (port != "" && (!int.TryParse(port, out int p) || p is < 1 or > 65535)) return "端口应在 1 到 65535 之间";
        if (host == "") return "缺少地址";
        if (host.All(c => char.IsAsciiDigit(c) || c == '.'))
        {
            var parts = host.Split('.');
            if (parts.Length != 4 || parts.Any(x => !byte.TryParse(x, out _))) return "IP 地址应是四段 0 到 255 的数字";
            return null;
        }
        if (host.Contains(':')) return System.Net.IPAddress.TryParse(host, out _) ? null : "这不是有效的 IPv6 地址";
        return Uri.CheckHostName(host) == UriHostNameType.Dns ? null : "地址里有不能使用的字符";
    }

    /// <summary>True when the text looks like an address rather than a search word.</summary>
    public static bool LooksLikeAddress(string text)
    {
        text = text.Trim();
        return text.Count(c => c == '.') >= 2 && text.All(c => char.IsAsciiDigit(c) || c is '.' or ':') || text.StartsWith('[')
            || Regex.IsMatch(text, @"^[\w.-]+:\d+$");
    }
}

/// <summary>Finds and installs the optional virtual display driver that extended screens need.</summary>
public static class DisplayDriver
{
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "vdd");
    public static bool Bundled => File.Exists(Path.Combine(Folder, "MttVDD.inf")) && File.Exists(Path.Combine(Folder, "nefconw.exe"));

    public static VirtualDisplayState State()
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\DISPLAY");
            foreach (var name in root?.GetSubKeyNames() ?? [])
            {
                using var dev = root!.OpenSubKey(name);
                if (dev?.GetValue("HardwareID") is string[] ids && ids.Any(i => i.Contains("MttVDD", StringComparison.OrdinalIgnoreCase)) && dev.GetValue("Service") != null)
                    return VirtualDisplayState.Ready;
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { Log.Error("driver state", e); }
        return VirtualDisplayState.DriverMissing;
    }

    /// <summary>Runs the bundled installer after the UAC prompt. Null on success, otherwise the reason for the user.</summary>
    public static async Task<string?> InstallAsync()
    {
        if (!Bundled) return "安装目录里没有驱动文件，请重新安装流光";
        string script = """
            $ErrorActionPreference = 'Stop'
            $dir = '__DIR__'
            $guid = '4D36E968-E325-11CE-BFC1-08002BE10318'
            $nef = Join-Path $dir 'nefconw.exe'
            & $nef --remove-device-node --hardware-id 'Root\MttVDD' --class-guid $guid | Out-Null
            & $nef --create-device-node --class-name 'Display' --class-guid $guid --hardware-id 'Root\MttVDD' | Out-Null
            if ($LASTEXITCODE -ne 0) { exit 3 }
            & $nef --install-driver --inf-path (Join-Path $dir 'MttVDD.inf') | Out-Null
            if ($LASTEXITCODE -ne 0) { exit 4 }
            $home2 = 'C:\VirtualDisplayDriver'
            New-Item -ItemType Directory -Force -Path $home2 | Out-Null
            $settings = Join-Path $home2 'vdd_settings.xml'
            if (-not (Test-Path $settings)) { Copy-Item (Join-Path $dir 'vdd_settings.xml') $settings }
            exit 0
            """.Replace("__DIR__", Folder.Replace("'", "''"));
        try
        {
            // The script travels on the command line: no file that another program could swap before it runs elevated.
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            using var p = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -EncodedCommand {encoded}")
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            if (p == null) return "无法启动安装程序";
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await p.WaitForExitAsync(limit.Token);
            if (p.ExitCode != 0) return $"驱动没有装上（代码 {p.ExitCode}）";
            for (int i = 0; i < 20; i++)
            {
                if (State() == VirtualDisplayState.Ready) return null;
                await Task.Delay(500);
            }
            return "驱动已安装，但没有响应，请重启电脑后再试";
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return "已取消管理员授权"; }
        catch (OperationCanceledException) { return "安装超时，请重试"; }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { Log.Error("driver install", e); return "驱动没有装上：" + e.Message; }
    }
}

/// <summary>A report for bug hunting without names, addresses, ids or paths of the user.</summary>
public static class Diagnostics
{
    public static string Report(ILumioNode node, VirtualDisplayState driver)
    {
        var s = node.Settings;
        var b = new StringBuilder();
        b.AppendLine("Lumio diagnostics");
        b.AppendLine($"version    {Version}");
        b.AppendLine($"windows    {Environment.OSVersion.Version}, {(Environment.Is64BitProcess ? "x64" : "x86")}");
        b.AppendLine($"cpu        {Environment.ProcessorCount} threads");
        foreach (var gpu in Gpus()) b.AppendLine($"gpu        {gpu}");
        foreach (var m in Monitors.All()) b.AppendLine($"monitor    {m.Width}x{m.Height}{(m.Primary ? " primary" : "")}");
        b.AppendLine($"driver     {driver}");
        b.AppendLine($"host       {node.Host.Phase}, encoder {node.Host.EncoderName ?? "-"}, error {(node.Host.Error == null ? "-" : "yes")}");
        b.AppendLine($"devices    {node.Devices.Count} known, {node.Devices.Count(d => d.Online)} online");
        b.AppendLine($"settings   fps={s.Fps} bitrate={s.BitrateKbps} resolution={s.Resolution} codec={s.Codec} scale={s.Scale} control={s.AllowControl} clipboard={s.AllowClipboard} files={s.AllowFiles} power={s.AllowPower} audio={s.ShareAudio} keys={s.CaptureSystemKeys}");
        b.AppendLine();
        b.AppendLine("log");
        if (Log.FilePath is { } file && File.Exists(file))
        {
            using var f = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            var lines = f.ReadToEnd().Split('\n');
            var secrets = node.Devices.SelectMany(d => new[] { d.Name, d.Id, d.Fingerprint, d.Mac ?? "" }).Append(node.DeviceName).Append(node.DeviceId)
                .Append(Environment.MachineName).Append(Environment.UserName).Where(x => x.Length > 1).Distinct().OrderByDescending(x => x.Length).ToArray();
            foreach (var line in lines.TakeLast(400)) b.AppendLine(Scrub(line.TrimEnd('\r'), secrets));
        }
        return b.ToString();
    }

    public static string Version => System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";

    public static string Scrub(string line, IReadOnlyList<string> secrets)
    {
        foreach (var s in secrets) line = line.Replace(s, "[name]", StringComparison.OrdinalIgnoreCase);
        line = Regex.Replace(line, @"[A-Za-z]:\\[^""<>|\r\n]*", "[path]");
        line = Regex.Replace(line, @"\\\\[^""<>|\r\n]*", "[path]");
        line = Regex.Replace(line, @"\b\d{1,3}(\.\d{1,3}){3}\b", "[address]");
        line = Regex.Replace(line, @"\b([0-9a-fA-F]{1,4}:){2,7}(:?[0-9a-fA-F]{1,4})+\b", "[address]");
        line = Regex.Replace(line, @"\bLM-[0-9A-Z]{4}-[0-9A-Z]{4}\b", "[id]");
        return Regex.Replace(line, @"\b[0-9a-f]{32,}\b", "[key]", RegexOptions.IgnoreCase);
    }

    private static List<string> Gpus()
    {
        var list = new List<string>();
        using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
        foreach (var name in root?.GetSubKeyNames().Where(n => n.Length == 4) ?? [])
        {
            using var k = root!.OpenSubKey(name);
            if (k?.GetValue("DriverDesc") is string desc) list.Add($"{desc}, driver {k.GetValue("DriverVersion")}");
        }
        return list;
    }
}
