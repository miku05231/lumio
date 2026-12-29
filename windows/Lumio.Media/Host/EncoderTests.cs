using System.Runtime.InteropServices;
using System.Text.Json;
using Vortice.DXGI;

namespace Lumio.Media;

/// <summary>Finds out which encoders work without risking the app: while an encoder is opened or
/// closed, the AMD driver patches Direct3D 11 for the whole process. When the user interface creates its own device in that
/// moment, a call goes to address 0 and the app is gone (9 % of the starts on a Radeon 780M). So a second process does it, once per graphics driver, and the
/// result is kept in a file.</summary>
public static class EncoderTests
{
    /// <summary>Folder for the result. Null: test inside this process, as the console tools do.</summary>
    public static string? Folder { get; set; }

    /// <summary>Starts the test process with an output file, the encoders that need no more test and the graphics card; returns its
    /// exit code, <see cref="Hung"/> when it had to be ended,
    /// <see cref="Stuck"/> when even that failed, or null when it could not be started.</summary>
    public static Func<string, string, string, int?>? Runner { get; set; }

    public const int Hung = -2, Stuck = -3;

    private static readonly object Gate = new();

    internal static List<EncoderSpec>? Known(GpuDevice gpu)
    {
        if (Folder is not { } folder || Runner is not { } run) return null;
        lock (Gate) return Find(gpu, folder, run);
    }

    private static List<EncoderSpec>? Find(GpuDevice gpu, string folder, Func<string, string, string, int?> run)
    {
        var specs = EncoderSpec.For(gpu.Vendor).ToList();
        var file = Path.Combine(folder, "encoders.json");
        var key = Key(gpu);
        var stored = Read(file);
        if (stored.TryGetValue(key, out var names)) return Report(gpu, specs, names);

        var good = new List<string>();
        var no = new List<string>();
        var crashed = new List<string>();
        var crashes = new Dictionary<string, int>();
        var report = Path.Combine(folder, $"encoder-test-{Environment.ProcessId}.txt");
        bool finished = false, started = false;
        var idle = 0;
        try
        {
            // Every encoder may fail twice, and a few rounds may end between two tests.
            for (var round = 0; round < 2 * specs.Count + 3 && !finished; round++)
            {
                File.WriteAllText(report, "");
                var code = run(report, string.Join(',', good.Concat(no.Concat(crashed).Select(b => "-" + b))), gpu.AdapterLuid.ToString());
                if (code == null) { MediaLog.Warn("The encoder test process could not be started"); break; }
                started = true;
                // It still holds the report, and another one would get stuck as well.
                if (code == Stuck) { MediaLog.Warn("The encoder test process is stuck in the driver"); break; }
                string? open = null;
                foreach (var line in File.ReadAllLines(report))
                {
                    var (word, name) = line.Split(' ', 2) is [var w, var n] ? (w, n) : (line, "");
                    if (word == "try") open = name;
                    else if (word == "ok") { good.Add(name); open = null; }
                    else if (word == "no") { no.Add(name); open = null; }
                    else if (word == "end") finished = true;
                }

                if (finished) break;
                MediaLog.Warn($"Encoder test process ended with {code:X8} at {open ?? "no test"}");
                if (open == null && (code == Hung || ++idle >= 3)) break;
                // Twice at the same encoder: do not use it. Otherwise it was chance, and the rest is tested again.
                if (open != null && (crashes[open] = crashes.GetValueOrDefault(open) + 1) >= 2) crashed.Add(open);
            }

            if (finished && Lasting(specs, good, no))
            {
                // Results of other builds are of no use any more, those of other graphics cards are.
                foreach (var old in stored.Keys.Where(k => !k.EndsWith(Build)).ToList()) stored.Remove(old);
                stored[key] = [.. good];
                File.WriteAllText(file, JsonSerializer.Serialize(stored));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MediaLog.Warn("encoder test", ex); }

        try { File.Delete(report); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MediaLog.Debug("the report of the encoder test stays: " + ex.Message); }

        if (finished || good.Count > 0) return Report(gpu, specs, good);
        // Without a second process only the AMD driver is a danger to this one.
        if (!started && gpu.Vendor != GpuDevice.Amd) return null;
        return Report(gpu, specs, specs.Where(s => s.Path == EncoderPath.Software).Select(s => s.Name));
    }

    /// <summary>Whether a result may be kept. Without any encoder, or with a slower one in place of the graphics card's own that said no,
    /// the reason may be gone the next time: a game that needs the card, missing files.</summary>
    internal static bool Lasting(List<EncoderSpec> specs, List<string> good, List<string> no) =>
        good.Count > 0 && !specs.Any(s => no.Contains(s.Name) && !Spare(s) && specs.Any(o => o.Codec == s.Codec && Spare(o) && good.Contains(o.Name)));

    private static bool Spare(EncoderSpec s) => s.Path == EncoderPath.Software || s.Name.EndsWith("_mf");

    private static Dictionary<string, string[]> Read(string file)
    {
        try { if (File.Exists(file)) return JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(file)) ?? []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { MediaLog.Warn("stored encoder test", ex); }
        return [];
    }

    /// <summary>Body of the test process. Every step is on disk before it is taken.</summary>
    public static int RunHere(string report, string known, string luid)
    {
        SetErrorMode(0x8007); // no dialog when a driver fails
        using var writer = new StreamWriter(new FileStream(report, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        var names = known.Split(',', StringSplitOptions.RemoveEmptyEntries);
        using var gpu = long.TryParse(luid, out var id) ? GpuDevice.ForAdapter(id) : null;
        if (gpu == null) return 2;
        EncoderCatalog.Walk(gpu, [.. names.Where(n => n[0] != '-')], [.. names.Where(n => n[0] == '-').Select(n => n[1..])],
            spec => writer.WriteLine("try " + spec.Name), (spec, works) => writer.WriteLine((works ? "ok " : "no ") + spec.Name));
        writer.WriteLine("end");
        return 0;
    }

    private static List<EncoderSpec> Report(GpuDevice gpu, List<EncoderSpec> specs, IEnumerable<string> names)
    {
        var found = specs.Where(s => names.Contains(s.Name)).ToList();
        MediaLog.Info($"Encoders on {gpu.AdapterName}: {string.Join(", ", found.Select(w => w.Label))}");
        return found;
    }

    private static string Build => typeof(EncoderTests).Assembly.ManifestModule.ModuleVersionId.ToString();

    private static string Key(GpuDevice gpu)
    {
        using var device = gpu.Device.QueryInterface<IDXGIDevice>();
        using var adapter = device.GetAdapter();
        long driver = adapter.CheckInterfaceSupport<IDXGIDevice>(out var version) ? version : 0;
        return $"{gpu.AdapterName}|{driver:X}|{Build}";
    }

    [DllImport("kernel32.dll")] private static extern uint SetErrorMode(uint mode);
}
