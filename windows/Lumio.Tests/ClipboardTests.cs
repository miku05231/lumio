using Lumio.Core;

namespace Lumio.Tests;

/// <summary>Clipboard content must reach the other computer and come back as an echo without going round again.</summary>
internal static class ClipboardTests
{
    static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static IEnumerable<TestCase> Cases => new[]
    {
        new TestCase("clipboard", "clipboard: text and pictures cross both ways once with echo bridges and never loop", TextAndPictures, 30000),
        new TestCase("clipboard", "clipboard: large pictures are chunked and a newer picture replaces one still being sent", LargeAndReplaced, 30000),
    };

    internal static byte[] MakePng(int size, int seed)
    {
        Check.True(size > 8, "a picture needs its signature and some pixels");
        var png = new byte[size];
        PngSignature.CopyTo(png, 0);
        new Rng((ulong)seed * 2654435761UL + 17UL).NextBytes(png.AsSpan(8));
        return png;
    }

    static async Task TextAndPictures(TestContext ctx)
    {
        await using var host = new TestPeer("clip-host");
        await using var viewer = new TestPeer("clip-viewer");
        // A real clipboard bridge reports the change it just made, so the core has to stop that echo itself.
        host.Clipboard.Echo = true;
        viewer.Clipboard.Echo = true;
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host);
        var presenter = viewer.Media.LastPresenter!;
        await Check.Until(() => presenter.Submitted >= 2, 5000, "video is flowing");
        Check.Equal(SessionPhase.Streaming, watch.Session.Phase, "session phase");

        var fromHost = new List<string>();
        var fromViewer = new List<string>();
        string[] hostTexts = ["host says hello", "第一行\r\n第二行", "three with ✓", "a repeated visit after another text"];
        string[] viewerTexts = ["viewer replies", "回复：收到", "crlf in\r\nviewer text", "back to a text sent before\r\n"];

        foreach (var t in hostTexts)
        {
            host.Clipboard.RaiseText(t);
            fromHost.Add(t);
            await Check.Until(() => viewer.Clipboard.Texts.Length == fromHost.Count && viewer.Clipboard.LastText == t, 3000, "host text arrives exactly once: " + t);
            Check.Equal(0, host.Clipboard.Texts.Length, "the sender does not receive its own text back while it is ahead");
        }
        foreach (var t in viewerTexts)
        {
            viewer.Clipboard.RaiseText(t);
            fromViewer.Add(t);
            await Check.Until(() => host.Clipboard.Texts.Length == fromViewer.Count && host.Clipboard.LastText == t, 3000, "viewer text arrives exactly once: " + t);
        }

        var hostPictures = new List<byte[]> { MakePng(40_000, 1), MakePng(171_000, 2) };
        foreach (var png in hostPictures)
        {
            host.Clipboard.RaiseImage(png);
            await Check.Until(() => viewer.Clipboard.Images.Length == hostPictures.IndexOf(png) + 1, 5000, "host picture arrives once, whole");
            Check.True(viewer.Clipboard.Images[^1].SequenceEqual(png), "host picture bytes are intact");
            Check.Equal(0, host.Clipboard.Images.Length, "the sender does not receive its own picture back");
            await Task.Delay(120); // the bridge's echo runs just after the bytes are stored
        }
        var viewerPictures = new List<byte[]> { MakePng(260_000, 3), MakePng(33_333, 4) };
        foreach (var png in viewerPictures)
        {
            viewer.Clipboard.RaiseImage(png);
            await Check.Until(() => host.Clipboard.Images.Length == viewerPictures.IndexOf(png) + 1, 5000, "viewer picture arrives once, whole");
            Check.True(host.Clipboard.Images[^1].SequenceEqual(png), "viewer picture bytes are intact");
            await Task.Delay(120);
        }

        // Nothing more may arrive after a quiet moment: every echo is stopped and nothing is repeated.
        await Task.Delay(400);
        Check.Equal(hostTexts.Length, viewer.Clipboard.Texts.Length, "viewer got each host text exactly once");
        Check.Equal(viewerTexts.Length, host.Clipboard.Texts.Length, "host got each viewer text exactly once");
        Check.True(viewer.Clipboard.Texts.SequenceEqual(fromHost), "viewer texts are exactly what the host copied, in order");
        Check.True(host.Clipboard.Texts.SequenceEqual(fromViewer), "host texts are exactly what the viewer copied, in order");
        Check.Equal(hostPictures.Count, viewer.Clipboard.Images.Length, "viewer got each host picture exactly once");
        Check.Equal(viewerPictures.Count, host.Clipboard.Images.Length, "host got each viewer picture exactly once");
        foreach (var (got, want) in viewer.Clipboard.Images.Zip(hostPictures)) Check.True(got.SequenceEqual(want), "host picture intact after quiet period");
        foreach (var (got, want) in host.Clipboard.Images.Zip(viewerPictures)) Check.True(got.SequenceEqual(want), "viewer picture intact after quiet period");
        Check.Equal(SessionPhase.Streaming, watch.Session.Phase, "the session stays up");
        Check.Equal(0L, presenter.MissingReference, "the control traffic did not disturb video references");
        ctx.Say($"texts host->viewer {hostTexts.Length}, viewer->host {viewerTexts.Length}; pictures host->viewer {hostPictures.Count} ({hostPictures.Sum(p => p.Length)} bytes), viewer->host {viewerPictures.Count} ({viewerPictures.Sum(p => p.Length)} bytes)");
    }

    static async Task LargeAndReplaced(TestContext ctx)
    {
        await using var host = new TestPeer("clip-big-host");
        await using var viewer = new TestPeer("clip-big-viewer");
        host.Clipboard.Echo = true;
        viewer.Clipboard.Echo = true;
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host);
        var presenter = viewer.Media.LastPresenter!;
        await Check.Until(() => presenter.Submitted >= 2, 5000, "video is flowing");

        var big = MakePng(2_000_000, 11);
        var small = MakePng(180_000, 12);
        host.Clipboard.RaiseImage(big);
        host.Clipboard.RaiseImage(small);
        await Check.Until(() => viewer.Clipboard.LastImage is { } last && last.SequenceEqual(small), 10000, "the newer picture is delivered whole even though the older one is still being sent");
        int count = viewer.Clipboard.Images.Length;
        await Task.Delay(600);
        Check.Equal(count, viewer.Clipboard.Images.Length, "nothing arrives repeatedly and echoes do not loop");
        foreach (var img in viewer.Clipboard.Images)
            Check.True(img.SequenceEqual(small) || img.SequenceEqual(big), "every delivered picture is one of the two originals, complete");
        Check.Equal(0, host.Clipboard.Images.Length, "the host never receives its own pictures back");

        // Now the other direction, so the echo filters on the receiving side are exercised with a large picture too.
        var reply = MakePng(700_000, 13);
        viewer.Clipboard.RaiseImage(reply);
        await Check.Until(() => host.Clipboard.LastImage is { } got && got.SequenceEqual(reply), 10000, "the viewer's large picture arrives whole at the host");
        int hostCount = host.Clipboard.Images.Length;
        await Task.Delay(600);
        Check.Equal(hostCount, host.Clipboard.Images.Length, "no picture loops back to the host");
        Check.Equal(count, viewer.Clipboard.Images.Length, "the viewer receives no copy of its own picture");
        Check.Equal(SessionPhase.Streaming, watch.Session.Phase, "the session stays up");
        ctx.Say($"delivered {count} picture(s) for the replaced pair, host received {hostCount} picture(s); new picture {small.Length} bytes, reply {reply.Length} bytes");
    }
}
