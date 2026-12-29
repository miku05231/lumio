using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lumio.App.Services;

/// <summary>What an update feed says about the newest release.</summary>
public sealed record UpdateInfo(string Version, string Sha256, string Url, string? Notes = null);

/// <summary>Checks a JSON feed, downloads the installer and verifies its SHA-256 before running it with /S.</summary>
public static class Updater
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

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

    public static async Task<(string? Path, string? Error)> DownloadAsync(UpdateInfo info, string folder, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        string name = "Lumio-setup-" + string.Concat(info.Version.Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' ? c : '_')) + Path.GetExtension(new Uri(info.Url).LocalPath);
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == false && Path.GetExtension(name) == "") name += ".exe";
        string dest = Path.Combine(folder, name);
        if (Uri.TryCreate(info.Url, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile) File.Copy(uri.LocalPath, dest, true);
            else if (uri.Scheme is "http" or "https")
            {
                using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = File.Create(dest);
                await source.CopyToAsync(target, ct);
            }
            else return (null, "不支持这个下载地址。");
        }
        else return (null, "下载地址格式不对。");
        string actual;
        await using (var check = File.OpenRead(dest)) actual = Convert.ToHexString(await SHA256.HashDataAsync(check, ct)).ToLowerInvariant();
        if (!string.Equals(actual, info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(dest); } catch { }
            return (null, "下载的文件校验失败，没有安装。");
        }
        return (dest, null);
    }

    /// <summary>Runs a verified installer with the silent switch. The caller decides where the file came from.</summary>
    public static void Install(string installer)
    {
        var start = new ProcessStartInfo(installer) { UseShellExecute = true, Arguments = "/S" };
        Process.Start(start);
    }
}
