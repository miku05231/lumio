using System.Diagnostics;
using Lumio.Core;

namespace Lumio.Tests;

/// <summary>A full-speed session on loopback with deterministic datagram loss: the load net.md asks for.</summary>
internal static class ThroughputTests
{
    // 100 Mbps of payload at 120 fps: 100_000_000 / 8 / 120 bytes per frame.
    const int FrameSize = 104_167;
    const int Fps = 120;
    const int BitrateKbps = 100_000;

    public static IEnumerable<TestCase> Cases => new[]
    {
        new TestCase("throughput", "throughput: 100 Mbps at 120 fps for 10 s with 3 percent datagram loss", Run, 60000),
    };

    static async Task Run(TestContext ctx)
    {
        long videoDatagrams = 0, dropped = 0;
        DatagramTap tap = (ReadOnlySpan<byte> d, SendDatagram next) =>
        {
            if (d.Length >= 8 && d[0] == (byte)MediaType.Video)
            {
                // Independent 3% chance for every datagram, including a retransmission of the same sequence.
                long n = Interlocked.Increment(ref videoDatagrams);
                uint mixed = unchecked((uint)n * 2654435761u);
                if (((mixed >> 16) & 0xFFFF) % 100 < 3) { Interlocked.Increment(ref dropped); return; }
            }
            next(d);
        };
        await using var host = new TestPeer("throughput-host", mediaTap: tap);
        await using var viewer = new TestPeer("throughput-viewer");
        host.Media.FrameSize = FrameSize;
        await host.StartAsync();
        await viewer.StartAsync();
        var request = new StreamRequest(StreamMode.Mirror, null, 1920, 1080, Fps, BitrateKbps, [VideoCodec.H264], false, 1400);
        await using var watch = await Flows.ConnectAsync(viewer, host, request, timeoutMs: 20000);
        var session = watch.Session;
        var presenter = viewer.Media.LastPresenter ?? throw new Exception("no presenter");
        Check.Equal(SessionPhase.Streaming, session.Phase, "streaming started");
        await Check.Until(() => presenter.Submitted >= 120, 10000, "warm-up: 120 frames delivered");
        Check.Equal(VideoCodec.H264, session.Format!.Codec, "codec");
        Check.Equal(Fps, session.Format!.Fps, "fps in the negotiated format");
        Check.Equal(BitrateKbps, session.Format!.BitrateKbps, "bitrate in the negotiated format");
        Check.Equal(1920, session.Format!.Width, "width");
        Check.Equal(1080, session.Format!.Height, "height");

        // Let FEC settle for a moment, then measure for ten wall-clock seconds.
        await Task.Delay(600);
        using var process = Process.GetCurrentProcess();
        TimeSpan cpuBefore = process.TotalProcessorTime;
        int firstSample = presenter.LatenciesMs().Length;
        long start = Stopwatch.GetTimestamp();
        await Task.Delay(TimeSpan.FromSeconds(10));
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        TimeSpan cpuUsed = process.TotalProcessorTime - cpuBefore;
        double[] latencies = presenter.LatenciesMs();
        int delivered = latencies.Length - firstSample;
        if (delivered < 0) delivered = 0;
        double[] window = latencies.AsSpan(firstSample, delivered).ToArray();
        Array.Sort(window);
        var sorted = window.ToList();
        double p50 = Percentiles.Of(sorted, 0.50);
        double p95 = Percentiles.Of(sorted, 0.95);
        double p99 = Percentiles.Of(sorted, 0.99);
        double max = window.Length == 0 ? 0 : window[^1];
        double fps = delivered / seconds;
        double payloadMbps = delivered * (double)FrameSize * 8 / seconds / 1_000_000.0;
        double cpuShare = cpuUsed.TotalSeconds / seconds * 100.0;
        long offered = Interlocked.Read(ref videoDatagrams);
        long lost = Interlocked.Read(ref dropped);
        double lossRatio = offered == 0 ? 0 : lost / (double)offered;
        var stats = watch.Stats();
        string lastStats = stats.Length == 0 ? "(none yet)"
            : $"loss {stats[^1].LossPercent:F2}%, recovered {stats[^1].Recovered}, total {stats[^1].TotalMs:F1} ms, host {stats[^1].HostMs:F2} ms, network {stats[^1].NetworkMs:F2} ms, decode {stats[^1].DecodeMs:F2} ms, render wait {stats[^1].RenderMs:F2} ms";
        ctx.Say($"10 s window: delivered {delivered} frames = {fps:F1} fps, payload {payloadMbps:F1} Mbps, wall {seconds:F2} s");
        ctx.Say($"CPU time {cpuUsed.TotalSeconds:F2} s ({cpuShare:F0}% of one core); added latency p50 {p50:F1} ms, p95 {p95:F1} ms, p99 {p99:F1} ms, max {max:F1} ms");
        ctx.Say($"video datagrams offered {offered}, dropped by the tap {lost} ({lossRatio * 100:F2}%); last stats: {lastStats}");
        ctx.Say($"host status: fps {host.Node.Host.Fps:F1}, sent {host.Node.Host.SentMbps:F1} Mbps, loss {host.Node.Host.LossPercent:F2}%, rtt {host.Node.Host.RttMs:F1} ms");

        Check.True(delivered >= 1100, $"throughput: expected about 1200 frames in 10 s at 120 fps, delivered {delivered}");
        Check.True(payloadMbps >= 90.0, $"throughput: expected about 100 Mbps of frame payload, delivered {payloadMbps:F1} Mbps");
        Check.Equal(0L, presenter.Corrupt, "corrupt frames");
        Check.Equal(0L, presenter.MissingReference, "frames delivered without their reference");
        Check.Equal(SessionPhase.Streaming, session.Phase, "session remains streaming throughout");
        Check.Equal(HostPhase.Active, host.Node.Host.Phase, "host remains active throughout");
        Check.True(lost > 0, "the tap really dropped video datagrams");
        Check.Near(0.03, lossRatio, 0.008, "datagram loss ratio near 3%");
        Check.True(p50 < 150.0 && p99 < 600.0, $"added latency stays interactive: p50 {p50:F1} ms, p99 {p99:F1} ms");
        Check.True(cpuShare < 400.0, $"CPU use stays moderate for one shared core count: {cpuShare:F0}%");
    }
}
