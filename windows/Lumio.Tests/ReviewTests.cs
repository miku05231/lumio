using System.Reflection;
using Lumio.Core;

namespace Lumio.Tests;

/// <summary>Regression tests for defects found while reviewing the Core sources after the main suite was green.</summary>
public static class ReviewTests
{
    public static IEnumerable<TestCase> Cases => new[]
    {
        new TestCase("review", "review: relative input accumulates in 64 bits and saturates instead of wrapping", RelativeInputSaturates, 20000),
        new TestCase("review", "review: a throwing decoder is never the first picture and the session ends with a clear reason", ThrowingDecoderIsNotAPicture, 20000),
        new TestCase("review", "review: a blocked presenter keeps the frame queue bounded and recovers with a key frame", BlockedPresenterStaysBounded, 25000),
    };

    /// <summary>
    /// Two huge relative moves used to wrap the int accumulator and turn a rightward movement into a leftward one.
    /// The sender must saturate every chunk and keep the remainder in a wider accumulator.
    /// </summary>
    static Task RelativeInputSaturates(TestContext ctx)
    {
        var keys = new MediaKeys(new byte[16], new byte[4], 0x1234);
        using var sealer = new DatagramSealer(keys, MediaType.Input, MediaDir.ViewerToHost);
        using var opener = new DatagramOpener(keys, MediaDir.ViewerToHost);
        var sent = new List<byte[]>();
        var sender = new InputSender(sealer, (d, n) => { lock (sent) sent.Add(d.AsSpan(0, n).ToArray()); }, () => { });

        sender.PointerRelative(int.MaxValue, 0);
        Thread.Sleep(5);
        sender.PointerRelative(int.MaxValue, 0);
        long now = Clock.Now;
        for (int i = 0; i < 8; i++) sender.Tick(now + Clock.FromMs(50 * (i + 1)));

        var relative = new List<int>();
        lock (sent)
        {
            Check.True(sent.Count >= 2, $"two flushes were sent (got {sent.Count})");
            foreach (var datagram in sent)
            {
                var copy = datagram.ToArray();
                Check.True(opener.TryOpen(copy, out var type, out _, out var payload, out _), "a sent input datagram opens");
                Check.Equal(MediaType.Input, type);
                ReadOnlySpan<byte> rest = payload;
                while (InputEvent.TryRead(ref rest, out var e))
                    if (e.Kind == InputKind.PointerRelative) relative.Add(e.A);
            }
        }
        Check.True(relative.Count >= 2, $"at least two relative events were sent (got {relative.Count})");
        Check.True(relative.All(a => a == short.MaxValue), $"every chunk is the positive limit, got [{string.Join(", ", relative)}]");
        ctx.Say($"{sent.Count} datagrams, {relative.Count} relative events, all at +{short.MaxValue}");
        return Task.CompletedTask;
    }

    static async Task ThrowingDecoderIsNotAPicture(TestContext ctx)
    {
        // The viewer is the side that gives up when no first picture arrives, so its timings matter here.
        await using var viewer = new TestPeer("throw-viewer", timings: new Timings { FirstPicture = TimeSpan.FromSeconds(1.5) });
        await using var host = new TestPeer("throw-host");
        await viewer.StartAsync();
        await host.StartAsync();
        var session = viewer.Node.Connect(host.Endpoint, Flows.Request());
        var pres = (FakePresenter)session.Presenter;
        pres.SubmitFailuresRemaining = 1_000_000;
        await using var watch = new WatchedSession(session);
        var request = await host.WaitPairingAsync();
        request.Answer.TrySetResult(true);
        await Check.Until(() => session.Phase == SessionPhase.Ended, 12000, "the viewer gives up when the first picture never appears");
        await watch.DisposeAsync();
        Check.Equal(SessionPhase.Ended, session.Phase);
        Check.True(!watch.Phases().Contains(SessionPhase.Streaming), "a decoder that refuses every frame never counts as streaming: " + watch.DescribePhases());
        Check.Equal(0L, pres.FirstFrameCount, "no frame reached the screen");
        Check.True(pres.FailedSubmits > 0, "the decoder refused frames");
        Check.True(session.EndReason is { } reason && reason.Contains("画面"), $"the reason names the picture (got '{session.EndReason}')");
        ctx.Say($"phases {watch.DescribePhases()}, refused frames {pres.FailedSubmits}, reason: {session.EndReason}");
    }

    static int ReadyCount(IViewerSession session)
    {
        var mediaField = session.GetType().GetField("_media", BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new Exception("no _media field");
        var media = mediaField.GetValue(session);
        if (media == null) return -1;
        var readyField = media.GetType().GetField("_ready", BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new Exception("no _ready field");
        var ready = readyField.GetValue(media) ?? throw new Exception("no ready queue");
        lock (ready) return ((System.Collections.ICollection)ready).Count;
    }

    static async Task BlockedPresenterStaysBounded(TestContext ctx)
    {
        await using var viewer = new TestPeer("blocked-viewer");
        await using var host = new TestPeer("blocked-host");
        await viewer.StartAsync();
        await host.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 30));
        var pres = viewer.Media.LastPresenter;
        Check.True(pres.Submitted >= 1, "the session streams before the presenter stalls");

        pres.SubmitDelayMs = 250;
        int maxReady = 0, samples = 0;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (Check.Ms(Clock.Now - started) < 2400)
        {
            int ready = ReadyCount(watch.Session);
            if (ready >= 0) samples++;
            if (ready > maxReady) maxReady = ready;
            await Task.Delay(12);
        }
        ctx.Say($"blocked presenter: {samples} samples, highest waiting frames {maxReady}, submitted {pres.Submitted}, refusals {pres.FailedSubmits}");
        Check.True(samples > 10, "the waiting queue was observed");
        Check.True(maxReady <= 24, "at most 24 reassembled frames wait for the presenter (saw " + maxReady + ")");
        Check.Equal(SessionPhase.Streaming, watch.Session.Phase);

        double worstWait = pres.LatenciesMs().DefaultIfEmpty(0).Max();
        pres.SubmitDelayMs = 0;
        long before = pres.Submitted;
        await Check.Until(() => pres.Submitted >= before + 5, 8000, "the presenter receives pictures again after it recovers");
        Check.Equal(0L, pres.Corrupt, "the decoder never saw a damaged frame");
        Check.Equal(0L, pres.MissingReference, "the decoder was restarted on a key frame, never handed a gap");
        Check.Equal(SessionPhase.Streaming, watch.Session.Phase);
        var frames = pres.FrameIndices();
        Check.True(frames.Length >= 10, "frames kept flowing after the recovery");
        ctx.Say($"recovered: submitted {pres.Submitted}, frames {string.Join(",", frames.TakeLast(12))}, worst latency while blocked {worstWait:F0} ms");
    }
}
