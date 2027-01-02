using System.Diagnostics;
using System.Reflection;
using System.Text;
using Lumio.App.Controls;
using Lumio.App.Demo;
using Lumio.App.Services;
using Lumio.App.Session;
using Lumio.App.Theme;
using Lumio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Lumio.App;

/// <summary>Programmatic checks behind --test. They run in this process's own detached window only.</summary>
internal sealed partial class Checks
{
    private readonly Hub _hub;
    private readonly MainWindow _main;
    private readonly Options _options;
    private readonly StringBuilder _report = new();
    private int _issues;

    public Checks(Hub hub, MainWindow main, Options options)
    {
        (_hub, _main, _options) = (hub, main, options);
    }

    private string State => _options.State ?? "devices";
    private string Theme => _options.Theme is "dark" ? "dark" : "light";

    public async Task<int> RunAsync(string what)
    {
        var modes = what.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool all = modes.Length == 0 || modes.Contains("all");
        var clock = Stopwatch.StartNew();
        Line($"test {what} state={State} theme={Theme} size={(_options.Size is { } s ? $"{s.W}x{s.H}" : "default")} version={Diagnostics.Version}");
        try
        {
            if (all || modes.Contains("palette")) Palette();
            if (all || modes.Contains("flow")) { await AdviceAsync(); await QuickAsync(); await FlowAsync(); }
            if (all || modes.Any(m => m == "perf" || m.StartsWith("perf-", StringComparison.Ordinal))) await PerfAsync();
            if (all || modes.Contains("audit")) await AuditAsync();
            if (modes.Contains("quick")) await QuickAsync();
            if (modes.Contains("memprobe")) await MemProbeAsync();
            if (modes.Contains("startup")) await StartupCheckAsync();
            if (modes.Contains("real") || modes.Any(m => m.StartsWith("real-", StringComparison.Ordinal))) await RealAsync(what);
            if (modes.Any(m => m.StartsWith("part-", StringComparison.Ordinal))) await PartsAsync(what);
        }
        catch (Exception e)
        {
            _issues++;
            Line("FAIL exception " + e);
            Log.Error("checks", e);
        }
        Line($"result {(_issues == 0 ? "PASS" : "FAIL")} issues={_issues} elapsed={clock.ElapsedMilliseconds} ms");
        WriteReport(what);
        return _issues == 0 ? 0 : 1;
    }

    private void Line(string text, bool fail = false)
    {
        if (fail) _issues++;
        _report.AppendLine(text);
        Log.Info((fail ? "check FAIL " : "check ") + text);
    }

    private void WriteReport(string what)
    {
        try
        {
            string folder = Directory.GetParent(_hub.Store.Folder)?.FullName ?? _hub.Store.Folder;
            string path = Environment.GetEnvironmentVariable("LUMIO_REPORT") is { Length: > 0 } wanted
                ? wanted
                : System.IO.Path.Combine(folder, $"checks-{State}-{Theme}-{what}.txt");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
            File.AppendAllText(path, _report.ToString());
            Log.Info("checks report " + path);
        }
        catch (Exception e) { Log.Error("checks report", e); }
    }

    // ------------------------------------------------------------------ colour helpers

    internal static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    internal static double Ratio(Color a, Color b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static Color Over(Color top, Color bottom)
    {
        double a = top.A / 255.0, inv = 1 - a;
        return Color.FromArgb(255,
            (byte)Math.Round(top.R * a + bottom.R * inv),
            (byte)Math.Round(top.G * a + bottom.G * inv),
            (byte)Math.Round(top.B * a + bottom.B * inv));
    }

    private static string Hex(Color c) => c.A == 255 ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    // ------------------------------------------------------------------ palette check

    /// <summary>Every text token against the surfaces it is used on in the three palettes.</summary>
    private void Palette()
    {
        int checkedPairs = 0, bad = 0;
        double worst = 99;
        string worstPair = "";
        // Only the two app themes are measured here. The HighContrast palette defers to the system colours,
        // whose pairing is chosen by the user's contrast theme rather than by this dictionary.
        foreach (string theme in new[] { "Light", "Default" })
        {
            var palette = PaletteOf(theme);
            if (palette == null) { Line($"palette {theme} missing", true); continue; }
            // foreground token, background tokens it may sit on
            var pairs = new (string Fg, string[] Bg)[]
            {
                ("Ink", new[] { "Bg", "Surface", "SurfaceHigh" }),
                ("InkSoft", new[] { "Bg", "Surface", "SurfaceHigh" }),
                ("TealText", new[] { "Bg", "Surface", "SurfaceHigh" }),
                ("CoralText", new[] { "Bg", "Surface", "SurfaceHigh" }),
                ("AmberText", new[] { "Bg", "Surface", "SurfaceHigh" }),
                ("TealText", new[] { "TealWash" }),
                ("CoralText", new[] { "CoralWash" }),
                ("AmberText", new[] { "AmberWash" }),
                ("OnTeal", new[] { "TealFill" }),
                ("OnCoral", new[] { "CoralFill" }),
                ("Ink", new[] { "Hover", "Track" }),
            };
            foreach (var (fg, bgs) in pairs)
            {
                if (!palette.TryGetValue(fg, out var f)) { Line($"palette {theme} no {fg}", true); continue; }
                foreach (string bg in bgs)
                {
                    if (!palette.TryGetValue(bg, out var b)) { Line($"palette {theme} no {bg}", true); continue; }
                    var solid = Color.FromArgb(255, f.R, f.G, f.B);
                    Color surface = b.A == 255 ? b : Over(b, palette["Bg"]);
                    double r = Ratio(solid, surface);
                    checkedPairs++;
                    if (r < worst) { worst = r; worstPair = $"{theme}:{fg} on {bg}"; }
                    if (r < 4.5)
                    {
                        bad++;
                        Line($"palette {theme}: {fg} {Hex(f)} on {bg} {Hex(b)} = {r:0.00}:1 (< 4.5)", true);
                    }
                }
            }
        }
        Line($"palette pairs={checkedPairs} bad={bad} worst={worst:0.00}:1 ({worstPair})");
    }

    private static Dictionary<string, Color>? PaletteOf(string theme)
    {
        try
        {
            foreach (var d in Application.Current.Resources.MergedDictionaries)
            {
                if (!d.ThemeDictionaries.TryGetValue(theme, out object? value) || value is not ResourceDictionary map) continue;
                var result = new Dictionary<string, Color>();
                foreach (var key in map.Keys)
                {
                    if (key is string k && k.EndsWith("Brush", StringComparison.Ordinal) && map[k] is SolidColorBrush sb)
                        result[k[..^5]] = sb.Color;
                }
                if (result.ContainsKey("Ink") && result.ContainsKey("Bg")) return result;
            }
        }
        catch (Exception e) { Log.Warn("palette: " + e.Message); }
        return null;
    }
}
