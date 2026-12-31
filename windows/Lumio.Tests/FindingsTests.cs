using System.Diagnostics;
using System.Runtime.InteropServices;
using Lumio.Core;

namespace Lumio.Tests;

/// <summary>The three findings of the real-app round: a live format, the lock-on-end capability, and handles per session.</summary>
public static class FindingsTests
{
    public static IEnumerable<TestCase> Cases => new[]
    {
        Test("findings: host status and the format told to viewers follow set fps and bitrate before the encoder reports them", FormatFollows),
        Test("findings: lock-on-end is only offered while the host allows power actions and the cap changes during a session", LockOnEndFollowsPower),
        Test("findings: thirty consecutive loopback sessions do not raise the process handle count", HandlesStayFlat, 120000),
    };

    static TestCase Test(string name, Func<TestContext, Task> run, int timeoutMs = 30000) => new("findings", name, run, timeoutMs);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessHandleCount(IntPtr process, out uint count);

    static int Handles()
    {
        if (!GetProcessHandleCount(GetCurrentProcess(), out uint n)) throw new InvalidOperationException("GetProcessHandleCount failed");
        return (int)n;
    }

    /// <summary>The extended capabilities the last welcome, started or config message brought; the public Caps record is fixed by the contract.</summary>
    static WireCaps ViewerCaps(IViewerSession session)
    {
        var field = typeof(ViewerSession).GetField("_caps", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ViewerSession._caps not found");
        return (WireCaps)field.GetValue(session)!;
    }

    // ------------------------------------------------------------------------------------------- finding 1: live format

    public static async Task FormatFollows(TestContext ctx)
    {
        await using var host = new TestPeer("format-host");
        await using var viewer = new TestPeer("format-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 30));
        var session = watch.Session;
        var source = host.Media.LastSource ?? throw new InvalidOperationException("host source missing");
        var presenter = viewer.Media.LastPresenter ?? throw new InvalidOperationException("viewer presenter missing");
        await Check.Until(() => presenter.Submitted >= 3, 6000, "the first pictures arrive");
        Check.Equal(30, host.Node.Host.Format?.Fps ?? -1, "the host status starts at the requested fps");
        Check.Equal(30, session.Format?.Fps ?? -1, "the viewer is told the requested fps");

        // From here on the fake behaves like the real encoder: SetFps and SetBitrate only record the wish for the encoder
        // thread, and its own Format keeps saying 30 fps until the encoder has caught up.
        source.DeferNegotiation = true;

        session.SetFps(60);
        await Check.Until(() => host.Node.Host.Format?.Fps == 60, 3000, "the host status follows set fps");
        await Check.Until(() => session.Format?.Fps == 60, 3000, "the viewer is told the new fps");
        Check.Equal(30, source.Format.Fps, "the encoder has not caught up yet");
        Check.True(source.FpsValues.Contains(60), "the encoder was asked for 60 fps");
        long before = presenter.Submitted;
        await Task.Delay(300);
        Check.True(presenter.Submitted > before, "pictures keep arriving after the frame rate changed");

        source.AdoptDeferred();
        await Task.Delay(150);
        Check.Equal(60, source.Format.Fps, "the encoder has caught up with the fps");
        Check.Equal(60, host.Node.Host.Format?.Fps ?? -1, "the host status stays at the new fps");
        Check.Equal(60, session.Format?.Fps ?? -1, "the viewer keeps the new fps");

        session.SetBitrate(4000);
        await Check.Until(() => host.Node.Host.Format?.BitrateKbps == 4000, 3000, "the host status follows set bitrate");
        await Check.Until(() => session.Format is { BitrateKbps: 4000, Fps: 60 }, 3000, "the viewer is told the new bitrate with the new fps");
        // The bitrate is what goes over the network: the protection is part of it, so the encoder gets a little less.
        int opened = RateController.EncoderFor(5000, RateController.InitialFecPercent, false);
        Check.Equal(opened, source.Format.BitrateKbps, "the encoder has not taken the bitrate yet");
        int asked = source.Bitrates.Last();
        Check.True(asked is >= 4000 * 100 / 140 and <= 4000 * 100 / 105, $"the encoder was asked for its share of 4000 kbps ({asked})");
        source.AdoptDeferred();
        await Task.Delay(150);
        Check.True(source.Format.BitrateKbps is >= 4000 * 100 / 140 and <= 4000 * 100 / 105, $"the encoder has caught up with the bitrate ({source.Format.BitrateKbps})");
        Check.Equal(4000, host.Node.Host.Format?.BitrateKbps ?? -1, "the host status keeps the bitrate");
        Check.Equal(4000, session.Format?.BitrateKbps ?? -1, "the viewer keeps the bitrate");

        session.SetFps(45);
        await Check.Until(() => host.Node.Host.Format?.Fps == 45, 3000, "the host status follows another set fps");
        await Check.Until(() => session.Format?.Fps == 45, 3000, "the viewer is told 45 fps");
        Check.Equal(4000, host.Node.Host.Format?.BitrateKbps ?? -1, "a manual bitrate is kept when only the fps changes");
        Check.Equal(4000, session.Format?.BitrateKbps ?? -1, "the viewer keeps the manual bitrate");
        Check.Equal(60, source.Format.Fps, "the encoder still reports the previous fps");
        source.AdoptDeferred();
        await Task.Delay(150);
        Check.Equal(45, host.Node.Host.Format?.Fps ?? -1, "the host status keeps the fps after the encoder catches up");
        Check.Equal(45, session.Format?.Fps ?? -1, "the viewer keeps the fps after the encoder catches up");
    }

    // ------------------------------------------------------------------------------------------- finding 2: lock-on-end cap

    public static async Task LockOnEndFollowsPower(TestContext ctx)
    {
        await using var host = new TestPeer("power-host");
        host.Node.Settings.AllowPower = false;
        host.Node.SaveSettings();
        await host.StartAsync();
        await using var viewer = new TestPeer("power-viewer");
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 30));
        var session = watch.Session;

        Check.False(ViewerCaps(session).Power, "the host does not allow power actions");
        Check.False(ViewerCaps(session).LockOnEnd, "lock-on-end is not offered while power actions are not allowed");

        host.Node.Settings.AllowPower = true;
        host.Node.SaveSettings();
        await Check.Until(() => ViewerCaps(session) is { Power: true, LockOnEnd: true }, 3000, "the cap follows the setting turned on during the session");

        await using var watcher = new TestPeer("power-watcher");
        await watcher.StartAsync();
        var watching = watcher.Node.Connect(host.Endpoint, Flows.Request(fps: 30), ViewerRole.Watch);
        await using var wwatch = await Flows.StartSessionAsync(watching, host);
        Check.True(ViewerCaps(watching) is { Power: true, LockOnEnd: true, Input: false }, "a watcher joining while power is allowed gets the cap and no input");
        Check.Equal(ViewerCaps(session).LockOnEnd, ViewerCaps(watching).LockOnEnd, "both viewers get the same lock-on-end cap");

        host.Node.Settings.AllowPower = false;
        host.Node.SaveSettings();
        await Check.Until(() => ViewerCaps(session) is { Power: false, LockOnEnd: false } && ViewerCaps(watching) is { Power: false, LockOnEnd: false },
            3000, "both viewers lose the cap when the setting is turned off during the session");

        host.Node.Settings.AllowPower = true;
        host.Node.SaveSettings();
        await Check.Until(() => ViewerCaps(session).LockOnEnd && ViewerCaps(watching).LockOnEnd, 3000, "the cap comes back when the setting is turned on again");

        await wwatch.DisposeAsync();
        await Task.Delay(150);
        Check.True(ViewerCaps(session).LockOnEnd, "the controller keeps the cap after the watcher left");
    }

    // ------------------------------------------------------------------------------------------- finding 3: handles per session

    public static async Task HandlesStayFlat(TestContext ctx)
    {
        await using var host = new TestPeer("handles-host");
        await using var viewer = new TestPeer("handles-viewer");
        await host.StartAsync();
        await viewer.StartAsync();

        async Task One(bool pair = false)
        {
            var session = viewer.Node.Connect(host.Endpoint, Flows.Request(fps: 30));
            await using var watch = new WatchedSession(session);
            if (pair)
            {
                var request = await host.WaitPairingAsync(8000);
                request.Answer.TrySetResult(true);
            }
            await Check.Until(() => session.Phase == SessionPhase.Streaming, 13000, $"viewer streaming (phase {session.Phase}, reason {session.EndReason})");
            var presenter = viewer.Media.LastPresenter ?? throw new InvalidOperationException("no presenter");
            long before = presenter.Submitted;
            await Check.Until(() => presenter.Submitted >= before + 3, 8000, "frames reach the presenter");
            await watch.DisposeAsync();
            await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening && host.Media.ActiveSources == 0, 8000, "host is free again");
        }

        static void Collect()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        // Four sessions warm every path up; the first one pairs the two devices.
        for (int i = 0; i < 4; i++) await One(i == 0);
        Collect();
        await Task.Delay(300);
        int baseline = Handles();
        ctx.Say($"handles before: {baseline}");
        for (int i = 0; i < 30; i++)
        {
            await One();
            if (i % 10 == 9) ctx.Say($"handles after {i + 1} sessions: {Handles()}");
        }
        Collect();
        await Task.Delay(500);
        int after = Handles();
        ctx.Say($"handles after thirty sessions and collection: {after} (baseline {baseline}, growth {after - baseline})");
        // Every session owns sockets, events, timers and threads; once they are closed and collected the count must be back at its plateau.
        Check.True(after - baseline < 30, $"handles grew by {after - baseline} over thirty sessions (baseline {baseline}, after {after})");
    }
}
