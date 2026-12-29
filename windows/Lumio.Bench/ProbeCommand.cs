using Lumio.Media;

namespace Lumio.Bench;

/// <summary>What the app does with the answers of the encoder test process. The process itself is played by a function.</summary>
internal static class ProbeCommand
{
    private sealed record Result(bool Ok, List<string> Failures, Dictionary<string, string> Report) : IChecked;

    public static object Run(Options o)
    {
        var failures = new List<string>();
        var report = new Dictionary<string, string>();
        using var gpu = GpuDevice.ForViewer();
        var all = EncoderSpec.For(gpu.Vendor).Select(s => s.Name).ToList();
        string own = all[0], second = all[1];
        var folder = Directory.CreateTempSubdirectory("lumio-probe-").FullName;
        var file = Path.Combine(folder, "encoders.json");
        try
        {
            // Plays the test process: how each encoder behaves; everything unnamed says no.
            string Case(string name, Dictionary<string, string> behaviour, bool stored, Func<List<string>?, int, bool> right, int? fail = 0, bool keep = false)
            {
                if (!keep) File.Delete(file);
                var runs = 0;
                EncoderTests.Folder = folder;
                EncoderTests.Runner = (path, known, card) =>
                {
                    runs++;
                    if (fail == null) return null;
                    if (card != gpu.AdapterLuid.ToString()) failures.Add(name + ": wrong graphics card");
                    if (behaviour.ContainsKey("")) return 1;
                    var done = known.Split(',').Select(k => k.TrimStart('-')).ToHashSet();
                    foreach (var e in all.Where(e => !done.Contains(e)))
                    {
                        File.AppendAllText(path, $"try {e}\n");
                        switch (behaviour.GetValueOrDefault(e, "no"))
                        {
                            case "crash": return unchecked((int)0xC0000409);
                            case "hang": return EncoderTests.Hung;
                            case "stuck": return EncoderTests.Stuck;
                            case "ok": File.AppendAllText(path, $"ok {e}\n"); break;
                            default: File.AppendAllText(path, $"no {e}\n"); break;
                        }
                    }
                    File.AppendAllText(path, "end\n");
                    return 0;
                };
                var found = EncoderTests.Known(gpu)?.Select(s => s.Name).ToList();
                var line = $"{(found == null ? "in this process" : string.Join(",", found))}, runs {runs}, stored {File.Exists(file)}";
                report[name] = line;
                if (!right(found, runs) || File.Exists(file) != stored) failures.Add($"{name}: {line}");
                return line;
            }

            Case("all fine", new() { [own] = "ok", [second] = "ok" }, true, (f, r) => f!.SequenceEqual([own, second]) && r == 1);
            Case("stored result is used", [], true, (f, r) => f!.SequenceEqual([own, second]) && r == 0, keep: true);
            Case("one encoder crashes always", new() { [own] = "crash", [second] = "ok" }, true, (f, r) => f!.SequenceEqual([second]) && r == 3);
            Case("one encoder hangs", new() { [own] = "hang", [second] = "ok" }, true, (f, r) => f!.SequenceEqual([second]) && r == 3);
            Case("process is stuck in the driver", new() { [own] = "stuck" }, false, (f, r) => r == 1 && f!.All(n => n.StartsWith("lib")));
            Case("process dies before the first test", new() { [""] = "crash" }, false, (f, r) => r == 3 && f!.All(n => n.StartsWith("lib")));
            Case("everything but x264 crashes", all.Where(a => a != "libx264" && a != "libopenh264").ToDictionary(a => a, _ => "crash").Append(new("libx264", "ok")).ToDictionary(), true, (f, _) => f!.SequenceEqual(["libx264"]));
            Case("everything crashes", all.ToDictionary(a => a, _ => "crash"), false, (f, _) => f is { Count: 0 });
            Case("card busy, slower one instead", new() { [second] = "no", ["h264_mf"] = "ok" }, false, (f, _) => f!.SequenceEqual(["h264_mf"]));
            Case("nothing works, for example missing files", [], false, (f, _) => f is { Count: 0 });
            Case("process cannot start", [], false, (f, r) => r == 1 && (gpu.Vendor == GpuDevice.Amd ? f!.All(n => n.StartsWith("lib")) : f == null), fail: null);
        }
        finally
        {
            EncoderTests.Folder = null;
            EncoderTests.Runner = null;
            Directory.Delete(folder, true);
        }

        return new Result(failures.Count == 0, failures, report);
    }
}
