using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lumio.App.Services;

/// <summary>What is known about the newest release.</summary>
public sealed record UpdateInfo(string Version, string Sha256, string Url, string? Notes = null, long Size = 0);

/// <summary>Asks GitHub for the newest release when the person wants to know, downloads it, verifies its SHA-256 and puts it in place of the
/// running version. Nothing here runs by itself.</summary>
public static class Updater
{
    public const string Releases = "https://api.github.com/repos/miku05231/lumio/releases/latest";

    private static readonly HttpClient Http = Client();
    private static HttpClient Client()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Lumio");
        return c;
    }

    /// <summary>Made by the installer. Without it the program runs from a folder that somebody unpacked.</summary>
    public static bool Installed => File.Exists(Path.Combine(AppContext.BaseDirectory, "Uninstall.exe"));

    /// <summary>Ends the app so that its files can be replaced. Set by the app; tests leave it empty.</summary>
    public static Action? Exit { get; set; }

    /// <summary>The newest release on GitHub, or null when it has no package for this kind of installation.</summary>
    public static async Task<UpdateInfo?> LatestAsync(CancellationToken ct = default) =>
        ParseRelease(await Http.GetStringAsync(Releases, ct), Installed ? "-win-x64-setup.exe" : "-win-x64.zip");

    internal static UpdateInfo? ParseRelease(string json, string ending)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (Text(root, "tag_name") is not { Length: > 0 } tag || !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        foreach (var a in assets.EnumerateArray())
        {
            if (Text(a, "name")?.EndsWith(ending, StringComparison.OrdinalIgnoreCase) != true || Text(a, "browser_download_url") is not { } url) continue;
            // Without a checksum, or from another place, it is not touched.
            if (Text(a, "digest") is not { } digest || !digest.StartsWith("sha256:") || digest.Length != 71) continue;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https" || u.Host != "github.com") continue;
            return new UpdateInfo(tag.TrimStart('v', 'V'), digest[7..].ToLowerInvariant(), url, Text(root, "body"), a.TryGetProperty("size", out var size) && size.TryGetInt64(out long n) ? n : 0);
        }
        return null;
    }

    public static string DownloadFolder
    {
        get
        {
            string? dir = Environment.GetEnvironmentVariable("LUMIO_UPDATE_DIR");
            if (!string.IsNullOrWhiteSpace(dir)) return Path.GetFullPath(dir);
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumio", "updates");
        }
    }

    public static async Task<UpdateInfo?> FetchAsync(string feed, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(feed)) return null;
        string json;
        Uri? baseUri = null;
        if (Uri.TryCreate(feed.Trim(), UriKind.Absolute, out var uri))
        {
            baseUri = uri;
            if (uri.IsFile) json = await File.ReadAllTextAsync(uri.LocalPath, ct);
            else if (uri.Scheme is "http" or "https") json = await Http.GetStringAsync(uri, ct);
            else throw new InvalidDataException("更新地址只支持 http、https 或本机文件。");
        }
        else
        {
            string path = Path.GetFullPath(feed.Trim());
            if (!File.Exists(path)) throw new FileNotFoundException("找不到更新源文件。", path);
            baseUri = new Uri(path);
            json = await File.ReadAllTextAsync(path, ct);
        }
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? version = Text(root, "version");
        string? sha = Text(root, "sha256") ?? Text(root, "sha256sum") ?? Text(root, "hash");
        string? url = Text(root, "url") ?? Text(root, "download") ?? Text(root, "downloadUrl");
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(url))
            throw new InvalidDataException("更新源缺少 version 或 url。");
        sha = (sha ?? "").Trim().ToLowerInvariant();
        if (sha.Length != 64 || sha.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException("更新源缺少正确的 SHA-256。");
        if (Uri.TryCreate(baseUri, url, out var resolved)) url = resolved.AbsoluteUri;
        return new UpdateInfo(version.Trim(), sha, url, Text(root, "notes") ?? Text(root, "notes"));
    }

    private static string? Text(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in root.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString();
        return null;
    }

    /// <summary>True when candidate is a newer dotted version than current (a leading v is ignored).</summary>
    public static bool IsNewer(string candidate, string current) => Compare(candidate, current) > 0;

    public static int Compare(string a, string b)
    {
        static int[] Parts(string s) => (s.Trim().TrimStart('v', 'V').Split('-', '+')[0].Split('.')).Select(x => int.TryParse(x, out int n) ? n : 0).ToArray();
        var x = Parts(a); var y = Parts(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int d = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (d != 0) return d;
        }
        return 0;
    }

    public static async Task<(string? Path, string? Error)> DownloadAsync(UpdateInfo info, string folder, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        string name = "Lumio-setup-" + string.Concat(info.Version.Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' ? c : '_')) + Path.GetExtension(new Uri(info.Url).LocalPath);
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == false && Path.GetExtension(name) == "") name += ".exe";
        string dest = Path.Combine(folder, name);
        // Downloaded before, but a recording was still running then.
        if (File.Exists(dest) && await MatchesAsync(dest, info, ct)) return (dest, null);
        foreach (var old in Directory.GetFiles(folder, "Lumio-setup-*")) try { File.Delete(old); } catch (IOException) { }
        if (Uri.TryCreate(info.Url, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile) File.Copy(uri.LocalPath, dest, true);
            else if (uri.Scheme is "http" or "https")
            {
                using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = File.Create(dest);
                long all = response.Content.Headers.ContentLength ?? info.Size, done = 0;
                var buffer = new byte[1 << 17];
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    // The time limit of the client ends with the headers; a transfer that stands still must end as well.
                    stall.CancelAfter(TimeSpan.FromSeconds(30));
                    int n = await source.ReadAsync(buffer, stall.Token);
                    if (n == 0) break;
                    await target.WriteAsync(buffer.AsMemory(0, n), ct);
                    done += n;
                    if (all > 0) progress?.Report(Math.Min(1, done / (double)all));
                }
            }
            else return (null, "不支持这个下载地址。");
        }
        else return (null, "下载地址格式不对。");
        if (!await MatchesAsync(dest, info, ct))
        {
            try { File.Delete(dest); } catch { }
            return (null, "下载的文件校验失败，没有安装。");
        }
        return (dest, null);
    }

    private static async Task<bool> MatchesAsync(string file, UpdateInfo info, CancellationToken ct)
    {
        await using var check = File.OpenRead(file);
        return string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(check, ct)), info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Puts a verified package in place. The app has to end for that and is opened again afterwards.</summary>
    public static void Install(string package)
    {
        if (Path.GetExtension(package).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            string target = AppContext.BaseDirectory.TrimEnd('\\'), staging = UpdateFinisher.Staging(target);
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            System.IO.Compression.ZipFile.ExtractToDirectory(package, staging);
            string fresh = Path.Combine(staging, "Lumio.exe");
            if (!File.Exists(fresh)) throw new InvalidDataException("安装包不完整。");
            var next = new ProcessStartInfo(fresh) { UseShellExecute = false, WorkingDirectory = staging };
            foreach (var x in new[] { "--finish-update", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), target }) next.ArgumentList.Add(x);
            // The new version opens with the same data folder.
            var given = Environment.GetCommandLineArgs();
            for (int i = 1; i < given.Length; i++)
            {
                // Not --minimized: the update was started from a window, which has to come back.
                if (given[i] is "--demo") next.ArgumentList.Add(given[i]);
                else if (given[i] == "--folder" && i + 1 < given.Length) { next.ArgumentList.Add(given[i]); next.ArgumentList.Add(given[++i]); }
            }
            Process.Start(next);
            try { File.Delete(package); } catch (IOException) { }
        }
        // The installer waits until Lumio has ended, keeps the choice about the desktop shortcut and opens the new version.
        else Process.Start(new ProcessStartInfo(package) { UseShellExecute = true, Arguments = "/S /UPDATE" });
        Exit?.Invoke();
    }

    /// <summary>Room for the package, its content and a copy of the old files. Null when there is enough.</summary>
    public static string? Space(UpdateInfo info)
    {
        try
        {
            string where = Installed ? DownloadFolder : AppContext.BaseDirectory;
            long need = Math.Max(info.Size, 160_000_000) * (Installed ? 4 : 7), free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(where))!).AvailableFreeSpace;
            return free >= need ? null : $"磁盘空间不够，更新需要约 {need / 1e9:0.0} GB，现在剩 {free / 1e9:0.0} GB。";
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }
}
