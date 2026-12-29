using System.Collections.Concurrent;
using Lumio.Core;
using Lumio.Media;

namespace Lumio.Bench;

/// <summary>The whole way: desktop, encoder, decoder, composition swap chain in a small window.</summary>
internal static class PipelineCommand
{
    private sealed record Result(bool Ok, List<string> Failures, object Report) : IChecked;

    public static object Run(Options o)
    {
        var seconds = o.Number("seconds", 10);
        var (width, height) = o.Size("size", 2560, 1440);
        var fps = o.Int("fps", 60);
        var codec = o.Codec;
        var display = DisplayCatalog.Read()[0].Info;
        var panel = o.Size("panel", width, height);
        var failures = new List<string>();

        Samples pickUp = new(), convert = new(), encode = new(), host = new(), queue = new(), decode = new(), wait = new(), total = new(), spacing = new();
        var captured = new ConcurrentDictionary<long, long>();
        long bytes = 0, encoded = 0, keys = 0, repeats = 0, presented = 0;
        var measuring = false;
        long lastPresent = 0;
        int videoWidth = 0, needKey = 0, formatChanges = 0;

        using var moving = new MovingWindow(display.Left + display.Width - 500, display.Top + 60);
        using var presenter = new VideoPresenter(!o.Has("software-decoder"), o.Int("decode-delay", 0));
        using var window = new CompositionWindow(presenter.SwapChain, display.Left + display.Width - 500, display.Top + 380, 480, 270);
        // Artificial processor load for the decoder-reset runs: busy threads of this bench only.
        var loaders = new Thread[Math.Max(0, o.Int("load", 0))];
        var loadStop = new ManualResetEvent(false);
        for (var i = 0; i < loaders.Length; i++)
        {
            loaders[i] = new Thread(() => { while (!loadStop.WaitOne(0)) Thread.SpinWait(40000); }) { IsBackground = true, Name = "bench load" };
            loaders[i].Start();
        }
        presenter.Resize(panel.Width, panel.Height, 1, 1);
        var openAt = Clock.Now;
        using var source = new VideoSource(display, new VideoFormat(codec, width, height, fps, o.Int("bitrate", 0)),
            new EncoderTuning(o.Int("preset", 1)), o.Has("encoder") ? o.Text("encoder", "") : null);
        var openMs = Clock.Ms(Clock.Now - openAt);
        double firstFrameMs = 0;
        presenter.FirstFrame += () => firstFrameMs = Clock.Ms(Clock.Now - openAt);
        presenter.VideoSizeChanged += (w, _) => videoWidth = w;
        presenter.NeedKeyFrame += () => { needKey++; source.RequestKeyFrame(); };
        source.FormatChanged += f => { formatChanges++; presenter.Configure(f); };
        source.Faulted += ex => failures.Add("source: " + ex.Message);
        source.Timing += t =>
        {
            if (!measuring) return;
            if (t.Repeat) { Interlocked.Increment(ref repeats); return; }
            pickUp.AddTicks(t.Taken - t.Present);
            convert.AddTicks(t.Rendered - t.Taken);
            encode.AddTicks(t.Encoded - t.Rendered);
        };
        source.Encoded += (in EncodedVideo f) =>
        {
            var now = Clock.Now;
            if (measuring)
            {
                Interlocked.Add(ref bytes, f.Data.Length);
                Interlocked.Increment(ref encoded);
                if (f.KeyFrame) Interlocked.Increment(ref keys);
                host.AddTicks(now - f.CaptureTicks);
            }

            captured[now] = f.CaptureTicks;
            presenter.Submit(f.Data, f.KeyFrame, now);
        };
        presenter.Timing += t =>
        {
            if (!captured.TryRemove(t.Received, out var capturedAt) || !measuring) return;
            Interlocked.Increment(ref presented);
            queue.AddTicks(t.DecodeStart - t.Received);
            decode.AddTicks(t.Decoded - t.DecodeStart);
            wait.AddTicks(t.Presented - t.Decoded);
            total.AddTicks(t.Presented - capturedAt);
            if (lastPresent != 0) spacing.AddTicks(t.Presented - lastPresent);
            lastPresent = t.Presented;
        };
        presenter.Configure(source.Format);
        source.Start();

        Thread.Sleep(1500);
        measuring = true;
        var cpu = new CpuMeter();
        int gen0 = GC.CollectionCount(0), capturedBefore = source.CapturedPictures, drawnBefore = moving?.Frames ?? 0;
        var dropped = presenter.Stats.Dropped;
        var begin = Clock.Now;
        object? script = null;
        if (o.Has("script")) script = Script(source, presenter, seconds, () => Interlocked.Read(ref encoded), () => Interlocked.Read(ref bytes), () => Interlocked.Read(ref keys));
        else Thread.Sleep((int)(seconds * 1000));
        var span = Clock.Ms(Clock.Now - begin) / 1000;
        measuring = false;
        var percent = cpu.Percent;
        var stats = presenter.Stats;
        var expected = Math.Min(fps, display.Hz);
        var got = presented / span;
        if (script == null && got < expected * 0.95) failures.Add($"only {got:0.0} of {expected} pictures per second were shown");
        if (videoWidth != source.Format.Width) failures.Add($"decoded width {videoWidth}");
        if (needKey > 0) failures.Add($"{needKey} decoder resets");
        var snapshot = presenter.Snapshot();
        if (snapshot is not { Length: > 1000 }) failures.Add("no snapshot");
        if (o.Has("save") && snapshot != null) File.WriteAllBytes(o.Text("save", "snapshot.png"), snapshot);
        loadStop.Set();
        foreach (var t in loaders) t.Join();
        loadStop.Dispose();
        return new Result(failures.Count == 0, failures, new
        {
            display = $"{display.Width}x{display.Height}@{display.Hz}", source.Format, source.EncoderName, source.ZeroCopy, stats.DecoderName, panel = $"{panel.Width}x{panel.Height}",
            openMs = Math.Round(openMs, 1), firstPictureMs = Math.Round(firstFrameMs, 1),
            fps = new
            {
                windowDrawn = Math.Round(((moving?.Frames ?? 0) - drawnBefore) / span, 1), desktopCaptured = Math.Round((source.CapturedPictures - capturedBefore) / span, 1),
                encoded = Math.Round(encoded / span, 1), presented = Math.Round(got, 1), reported = Math.Round(stats.Fps, 1)
            },
            mbps = Math.Round(bytes * 8 / span / 1e6, 2), keys, repeats, dropped = stats.Dropped - dropped, formatChanges,
            ms = new
            {
                captureToPickUp = pickUp.Report(), convertSubmit = convert.Report(), encode = encode.Report(), hostTotal = host.Report(),
                decodeQueue = queue.Report(), decode = decode.Report(), presentWait = wait.Report(), endToEnd = total.Report(), presentSpacing = spacing.Report()
            },
            cpuPercent = percent, allocatedKbPerSecond = cpu.AllocatedKbPerSecond, gen0 = GC.CollectionCount(0) - gen0,
            reportedDecodeMs = Math.Round(stats.DecodeMs, 2), reportedWaitMs = Math.Round(stats.RenderWaitMs, 2), script
        });
    }

    /// <summary>Changes everything that may change during a session and looks at the effect.</summary>
    private static object Script(VideoSource source, VideoPresenter presenter, double seconds, Func<long> frames, Func<long> bytes, Func<long> keys)
    {
        var results = new List<object>();
        void Measure(string what, Action change)
        {
            change();
            Thread.Sleep(300);
            var (f, b, k, t) = (frames(), bytes(), keys(), Clock.Now);
            Thread.Sleep((int)(seconds * 1000 / 8));
            var s = Clock.Ms(Clock.Now - t) / 1000;
            results.Add(new { what, encodedFps = Math.Round((frames() - f) / s, 1), mbps = Math.Round((bytes() - b) * 8 / s / 1e6, 2), keyFrames = keys() - k, presentedFps = Math.Round(presenter.Stats.Fps, 1) });
        }

        var kbps = source.Format.BitrateKbps;
        Measure("start", () => { });
        Measure("fps 30", () => source.SetFps(30));
        Measure("fps 120", () => source.SetFps(120));
        Measure("half bitrate", () => source.SetBitrate(kbps / 2));
        Measure("bitrate back", () => source.SetBitrate(kbps));
        Measure("resize panel", () => presenter.Resize(1111, 777, 1.5f, 1.5f));
        Measure("fill", () => presenter.Scale = ScaleMode.Fill);
        var shapes = 0;
        source.CursorChanged += c => { if (c.Png is { Length: > 0 }) shapes++; };
        Measure("pointer separate", () => source.SetCursorInPicture(false));
        source.SetCursorInPicture(true);
        results.Add(new { what = "pointer shapes reported", count = shapes });
        return results;
    }
}

/// <summary>Opens and closes everything again and again and watches handles and memory.</summary>
internal static class LeakCommand
{
    private sealed record Result(bool Ok, List<string> Failures, object Report) : IChecked;

    public static object Run(Options o)
    {
        var rounds = o.Int("rounds", 20);
        var display = DisplayCatalog.Read()[0].Info;
        using var moving = new MovingWindow(display.Left + display.Width - 500, display.Top + 60);
        var log = new List<object>();
        (int Handles, double GpuMb, double PrivateMb) baseline = default, last = default;
        var frames = 0;
        var startMs = new Samples();
        var stopMs = new Samples();
        for (var i = 0; i < rounds; i++)
        {
            var t = Clock.Now;
            using (var presenter = new VideoPresenter())
            {
                using var source = new VideoSource(display, new VideoFormat(i % 2 == 0 ? VideoCodec.Hevc : VideoCodec.H264, 1920, 1080, 60, 0));
                source.Encoded += (in EncodedVideo f) => { presenter.Submit(f.Data, f.KeyFrame, Clock.Now); Interlocked.Increment(ref frames); };
                presenter.Configure(source.Format);
                source.Start();
                startMs.AddTicks(Clock.Now - t);
                Thread.Sleep(350);
                t = Clock.Now;
            }

            using (var audio = new AudioSource())
            using (var sink = new AudioSink { Muted = true })
            {
                audio.Start();
                Thread.Sleep(60);
            }

            stopMs.AddTicks(Clock.Now - t);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            last = (p.HandleCount, GpuMemory.UsedMb(), p.PrivateMemorySize64 / 1048576.0);
            if (i == Math.Min(5, rounds / 2)) baseline = last; // drivers keep caches after the first rounds
            log.Add(new { round = i + 1, handles = last.Handles, gpuMb = Math.Round(last.GpuMb, 1), privateMb = Math.Round(last.PrivateMb, 1) });
        }

        var failures = new List<string>();
        var span = rounds - 1 - Math.Min(5, rounds / 2);
        if (last.Handles - baseline.Handles > span * 1.5 + 10) failures.Add($"handles grow: {baseline.Handles} to {last.Handles}");
        if (last.GpuMb - baseline.GpuMb > 24) failures.Add($"GPU memory grows: {baseline.GpuMb:0} to {last.GpuMb:0} MB");
        if (last.PrivateMb - baseline.PrivateMb > span * 3 + 20) failures.Add($"memory grows: {baseline.PrivateMb:0} to {last.PrivateMb:0} MB");
        if (frames < rounds * 5) failures.Add($"only {frames} frames in {rounds} rounds");
        return new Result(failures.Count == 0, failures, new { rounds, frames, startMs = startMs.Report(), stopMs = stopMs.Report(), log });
    }
}

internal static class GpuMemory
{
    /// <summary>Video memory that this process uses now.</summary>
    public static double UsedMb()
    {
        using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<Vortice.DXGI.IDXGIFactory1>();
        double sum = 0;
        for (uint i = 0; factory.EnumAdapters1(i, out var a).Success; i++)
        {
            using (a)
            using (var a3 = a.QueryInterfaceOrNull<Vortice.DXGI.IDXGIAdapter3>())
                if (a3 != null) sum += a3.QueryVideoMemoryInfo(0, Vortice.DXGI.MemorySegmentGroup.Local).CurrentUsage / 1048576.0;
        }

        return sum;
    }
}
