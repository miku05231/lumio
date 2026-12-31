using Lumio.Core;
using Lumio.Media;

namespace Lumio.Bench;

/// <summary>Only the viewer: pictures encoded beforehand arrive at an exact rate, with or without the jitter of a network, and are
/// decoded and shown in a small window. Tells whether the graphics card is too slow or the pictures are shown at the wrong moments.</summary>
internal static class PlayCommand
{
    private sealed record Result(bool Ok, List<string> Failures, object Report) : IChecked;

    /// <summary>The decision between low delay and even motion, with a clock of its own.</summary>
    private static List<string> Policy()
    {
        var wrong = new List<string>();
        void Check(bool ok, string what) { if (!ok) wrong.Add("policy: " + what); }
        // One picture each 8 ms; every so many of them skips one before it.
        double now = 0;
        double Run(ShowPolicy p, double seconds, int skipEach, double arrival = 8.3, double jitter = 2, double refresh = 8.33)
        {
            var even = 0.0;
            for (var i = 1; i <= seconds * 120; i++) { now += 1000 / 120.0; p.Shown(now, skipEach > 0 && !p.Even && i % skipEach == 0 ? 1 : 0, arrival, jitter, refresh); if (p.Even) even++; }
            return even / (seconds * 120);
        }

        var calm = new ShowPolicy();
        Check(Run(calm, 30, 0) == 0, "a calm stream is evened out");
        Check(Run(calm, 30, 150) == 0, "a skip each 1.2 s is taken for trouble");
        var rough = new ShowPolicy();
        Check(Run(rough, 120, 20) > 0.9, "a rough stream is hardly evened out");
        Check(Run(rough, 30, 0, jitter: 0.2) < 0.01, "it does not go back at once when the network is calm again");
        Run(rough, 1.5, 20);
        Check(rough.Even && Run(rough, 5, 0) is > 0.6 and < 0.8, "after a long calm time the first evening does not last 4 s");
        var start = new ShowPolicy();
        Check(Run(start, 0.9, 3) == 0 && Run(start, 20, 0) == 0, "skips at the start are taken for trouble");
        Check(Run(new ShowPolicy(), 20, 20, jitter: 0.3) == 0, "pictures that arrive evenly are evened out");
        Check(Run(new ShowPolicy(), 20, 20, 16.7) == 0, "a stream of 60 pictures is evened out");
        Check(Run(new ShowPolicy(), 20, 2, refresh: 16.7) == 0, "a stream faster than its display is evened out");
        Check(ShowPolicy.Pick(1, true) == 0 && ShowPolicy.Pick(2, true) == 0 && ShowPolicy.Pick(3, true) == 1 && ShowPolicy.Pick(3, false) == 2, "wrong picture");
        return wrong;
    }

    public static object Run(Options o)
    {
        if (o.Has("policy")) { var wrong = Policy(); return new Result(wrong.Count == 0, wrong, new { }); }
        var (width, height) = o.Size("size", 2560, 1440);
        var fps = o.Number("fps", 120);
        var seconds = o.Number("seconds", 8);
        var jitter = o.Number("jitter", 0);
        var codec = o.Codec;
        var display = DisplayCatalog.Read()[0].Info;
        var panel = o.Size("panel", width, height);
        var failures = new List<string>();

        var stream = new List<(byte[] Data, bool Key)>();
        VideoFormat format;
        using (var gpu = GpuDevice.ForViewer())
        {
            var spec = EncoderCatalog.For(gpu).First(s => s.Codec == codec);
            format = new VideoFormat(codec, width, height, 120, o.Int("bitrate", VideoSource.AutoBitrate(codec, width, height, 120)));
            var pictures = Enumerable.Range(0, 16).Select(i => TestPicture.Create(gpu, width, height, i * 7)).ToArray();
            using var encoder = new VideoEncoder(gpu, spec, format);
            using var converter = new PictureConverter(gpu, width, height);
            for (var i = 0; i < 120; i++)
            {
                var (luma, chroma) = encoder.NextTarget();
                using (gpu.Exclusive()) converter.Convert(pictures[i % 16], luma, chroma);
                encoder.Submit(i == 0, 0, (data, key, _) => stream.Add((data.ToArray(), key)));
            }

            foreach (var p in pictures) p.Dispose();
        }

        using var presenter = new VideoPresenter(!o.Has("software-decoder"), o.Int("decode-delay", 0)) { ForceShow = o.Text("show", "auto") switch { "newest" => 1, "even" => 2, _ => 0 } };
        using var window = new CompositionWindow(presenter.SwapChain, display.Left + display.Width - 500, display.Top + 60, 480, 270);
        presenter.Resize(panel.Width, panel.Height, 1, 1);
        presenter.Configure(format);
        Samples decode = new(), show = new(), whole = new(), spacing = new(), visible = new();
        int shown = 0, resets = 0, late = 0, evened = 0;
        long last = 0;
        var measuring = false;
        presenter.NeedKeyFrame += () => resets++;
        presenter.Timing += t =>
        {
            if (!measuring) return;
            shown++;
            decode.AddTicks(t.Decoded - t.Received);
            show.AddTicks(t.Presented - t.Decoded);
            whole.AddTicks(t.Presented - t.Received);
            visible.AddTicks(NextRefresh(t.Presented) - t.Received);
            if (presenter.Evening) evened++;
            if (last != 0)
            {
                spacing.AddTicks(t.Presented - last);
                if (Clock.Ms(t.Presented - last) > 1500 / Math.Min(fps, display.Hz)) late++;
            }

            last = t.Presented;
        };

        using var waiter = new PreciseWaiter();
        var random = new Random(7);
        var begin = Clock.Now + Clock.FromMs(50);
        var warm = Math.Max(1.5, 3 / fps);
        long measuredFrom = 0, droppedBefore = 0;
        var fed = 0;
        for (var i = 0; ; i++)
        {
            var at = i / fps;
            if (at > warm + seconds) break;
            if (!measuring && at >= warm) { measuring = true; measuredFrom = Clock.Now; droppedBefore = presenter.Stats.Dropped; }
            waiter.Sleep(begin + (long)((at * 1000 + random.NextDouble() * jitter) * Clock.Frequency / 1000));
            var (data, key) = stream[i % stream.Count];
            presenter.Submit(data, key, Clock.Now);
            if (measuring) fed++;
        }

        measuring = false;
        var span = Clock.Ms(Clock.Now - measuredFrom) / 1000;
        var stats = presenter.Stats;
        var expected = Math.Min(fps, display.Hz);
        if (shown / span < expected * 0.97) failures.Add($"only {shown / span:0.0} of {expected:0.0} pictures per second were shown");
        if (resets > 0) failures.Add($"{resets} decoder resets");
        return new Result(failures.Count == 0, failures, new
        {
            display = $"{display.Width}x{display.Height}@{display.Hz}", format, stats.DecoderName, jitterMs = jitter,
            fed = Math.Round(fed / span, 1), shown = Math.Round(shown / span, 1), dropped = stats.Dropped - droppedBefore, late, evenedPercent = shown == 0 ? 0 : Math.Round(evened * 100.0 / shown),
            ms = new { decode = decode.Report(), show = show.Report(), arrivalToShown = whole.Report(), arrivalToRefresh = visible.Report(), spacing = spacing.Report() }
        });
    }

    /// <summary>The refresh at which a picture presented now can appear: the first one that leaves the compositor 2 ms.</summary>
    private static unsafe long NextRefresh(long presented)
    {
        var info = stackalloc byte[292];
        *(uint*)info = 292;
        if (DwmGetCompositionTimingInfo(0, info) != 0) return presented;
        long period = *(long*)(info + 12), refresh = *(long*)(info + 28);
        if (period <= 0) return presented;
        var ready = presented + Clock.FromMs(2);
        var n = (long)Math.Ceiling((ready - refresh) / (double)period);
        return refresh + n * period;
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] private static extern unsafe int DwmGetCompositionTimingInfo(nint window, byte* info);
}
