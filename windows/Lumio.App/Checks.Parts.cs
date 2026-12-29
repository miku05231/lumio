using System.Diagnostics;
using Lumio.App.Demo;
using Lumio.Core;

namespace Lumio.App;

internal sealed partial class Checks
{
    /// <summary>Round-three memory work: run one part of a demo session on its own, many times.</summary>
    private async Task PartsAsync(string what)
    {
        var modes = what.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        await _hub.Node.StartAsync();
        await PerfShowAsync();
        await Task.Delay(400);
        using var proc = Process.GetCurrentProcess();
        CollectAll();
        await Task.Delay(400);
        if (modes.Contains("part-presenter") || modes.Contains("part-presenter-snap"))
        {
            bool snap = modes.Contains("part-presenter-snap");
            Metric($"parts presenter-{(snap ? "with-snapshot" : "no-snapshot")} baseline", proc);
            for (int i = 1; i <= 30; i++)
            {
                var d = new DemoPresenter(0);
                d.Configure(new VideoFormat(VideoCodec.Hevc, 1920, 1080, 60, 28000));
                d.Resize(1280, 720, 1, 1);
                d.Play(true);
                await Task.Delay(420);
                int bytes = snap ? d.Snapshot()?.Length ?? 0 : 0;
                d.Dispose();
                await Task.Delay(220);
                CollectAll();
                await Task.Delay(120);
                Metric($"parts presenter-{(snap ? "with-snapshot" : "no-snapshot")} {i:00} png={bytes}", proc);
            }
        }
        if (modes.Contains("part-scene"))
        {
            Metric("parts scene baseline", proc);
            for (int i = 1; i <= 30; i++)
            {
                using (var scene = new SynthScene(0)) { _ = scene.Still(1920, 1080, i * 0.2f); }
                await Task.Delay(120);
                CollectAll();
                await Task.Delay(80);
                Metric($"parts scene {i:00}", proc);
            }
        }
    }
}
