using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using Lumio.Core;

namespace Lumio.Tests;

/// <summary>PROTOCOL.md section 6: one controlling viewer, up to three watching viewers, and their controls.</summary>
public static class ViewersTests
{
    public static IEnumerable<TestCase> Cases => new[]
    {
        Test("viewers: one controller and three watchers share one encoder; a watcher cannot control and 20 percent loss on one leaves the others untouched", Sharing, 45000),
        Test("viewers: watchers keep the picture when the controller leaves, and a new controller takes the running stream over", RolesAfterControllerLeaves, 45000),
        Test("viewers: view-only releases held input at once and ignores input and clipboard until it is switched off", ViewOnly, 30000),
        Test("viewers: mute-host silences the speakers while sound packets keep arriving, and is undone when the session ends", MuteHost, 30000),
        Test("viewers: lock-on-end locks the host on every way the session ends, unless power actions are not allowed", LockOnEnd, 45000),
        Test("viewers: watching needs a running stream and stops at four viewers, with clear messages", WatchLimits, 35000),
    };

    static TestCase Test(string name, Func<TestContext, Task> run, int timeoutMs = 30000) => new("viewers", name, run, timeoutMs);

    static IViewerSessionExtras Extras(IViewerSession session) => (IViewerSessionExtras)session;

    static async Task<WatchedSession> WatchAsync(TestPeer viewer, TestPeer host, StreamRequest? request = null, int timeoutMs = 15000)
    {
        var session = viewer.Node.Connect(host.Endpoint, request ?? Flows.Request(), ViewerRole.Watch);
        return await Flows.StartSessionAsync(session, host, true, timeoutMs);
    }

    static FakePresenter Presenter(TestPeer peer) => peer.Media.LastPresenter ?? throw new Exception(peer.Label + ": no presenter");

    // The host's private state is only read here, to aim the loss tap at one watcher's stream and to report why a check failed.
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    static object? Read(object? target, string name)
    {
        if (target == null) return null;
        var type = target.GetType();
        return type.GetField(name, Any)?.GetValue(target) ?? type.GetProperty(name, Any)?.GetValue(target);
    }

    static object HostStreamOf(TestPeer host) => Read(Read(host.Node, "_server"), "_stream") ?? throw new Exception("host has no stream");

    static List<object> HostMembers(TestPeer host)
    {
        var members = (System.Collections.IEnumerable)(Read(HostStreamOf(host), "_members") ?? throw new Exception("host stream has no member list"));
        var list = new List<object>();
        foreach (var m in members) list.Add(m);
        return list;
    }

    static ushort StreamIdOf(object member)
    {
        var keys = Read(member, "_keys") ?? throw new Exception("host viewer has no keys");
        return (ushort)(Read(keys, "StreamId") ?? throw new Exception("media keys have no stream id"));
    }

    static ushort[] StreamIds(TestPeer host) => HostMembers(host).Select(StreamIdOf).ToArray();

    static async Task<WatchedSession> ControllerAsync(TestPeer viewer, TestPeer host, int fps = 30)
    {
        var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: fps));
        await Check.Until(() => Presenter(viewer).Submitted >= 2, 6000, viewer.Label + " sees the first frames");
        return watch;
    }

    public static async Task Sharing(TestContext ctx)
    {
        // Every fifth host-to-viewer datagram of the stream that does not belong to the three healthy viewers is dropped:
        // that is the watcher joining last, and only its own video stream is hit.
        HashSet<ushort>? healthy = null;
        int offeredToLossy = 0, dropped = 0;
        DatagramTap tap = (ReadOnlySpan<byte> datagram, SendDatagram next) =>
        {
            if (datagram.Length >= 4 && datagram[0] == 1 && healthy is { } known && !known.Contains(BinaryPrimitives.ReadUInt16BigEndian(datagram[2..4])))
            {
                if (Interlocked.Increment(ref offeredToLossy) % 5 == 0) { Interlocked.Increment(ref dropped); return; }
            }
            next(datagram);
        };

        await using var host = new TestPeer("share-host", mediaTap: tap);
        await using var ctrl = new TestPeer("share-ctrl");
        await using var w1 = new TestPeer("share-w1");
        await using var w2 = new TestPeer("share-w2");
        await using var w3 = new TestPeer("share-w3");
        await host.StartAsync(); await ctrl.StartAsync(); await w1.StartAsync(); await w2.StartAsync(); await w3.StartAsync();

        await using var cw = await ControllerAsync(ctrl, host, 30);
        var c = cw.Session;
        await using var w1w = await WatchAsync(w1, host);
        await using var w2w = await WatchAsync(w2, host);
        var u1 = w1w.Session; var u2 = w2w.Session;
        var pC = Presenter(ctrl); var pW1 = Presenter(w1); var pW2 = Presenter(w2);
        await Check.Until(() => pW1.Submitted >= 3 && pW2.Submitted >= 3, 6000, "the first two watchers see frames");

        Check.False(Extras(c).IsWatching, "the controlling viewer is not a watcher");
        Check.True(Extras(u1).IsWatching, "a watcher knows its part");
        Check.True(Extras(u2).IsWatching, "a watcher knows its part");
        Check.True(c.Caps.Input, "the controller is offered input");
        Check.False(u1.Caps.Input, "a watcher is never offered input");
        Check.Equal(1, host.Media.ActiveSources, "one capture for all viewers");
        Check.Equal(1, host.Media.Sources.Count, "one video source was created");
        var source = host.Media.LastSource ?? throw new Exception("host has no source");
        Check.Equal(30, c.Format?.Fps ?? -1, "controller format fps");
        Check.Equal(30, u1.Format?.Fps ?? -1, "watcher format fps");

        healthy = StreamIds(host).ToHashSet();
        Check.Equal(3, healthy.Count, "three viewer streams exist before the lossy watcher joins");
        await using var w3w = await WatchAsync(w3, host);
        var u3 = w3w.Session; var pW3 = Presenter(w3);
        await Check.Until(() => Extras(c).ViewerCount == 4 && Extras(u1).ViewerCount == 4 && Extras(u2).ViewerCount == 4 && Extras(u3).ViewerCount == 4,
            6000, $"every viewer learns that four viewers share the stream (counts {Extras(c).ViewerCount},{Extras(u1).ViewerCount},{Extras(u2).ViewerCount},{Extras(u3).ViewerCount})");
        Check.Equal(1, host.Media.Sources.Count, "still one video source with four viewers");
        Check.Equal(1, host.Media.ActiveSources, "still one active capture with four viewers");
        Check.Equal(30, u3.Format?.Fps ?? -1, "the joining watcher gets the shared format");
        Check.Equal(c.Format!.Width, u3.Format!.Width, "shared width");
        Check.Equal(c.Format.Height, u3.Format.Height, "shared height");
        Check.False(u3.Caps.Input, "the lossy watcher is never offered input");

        // An idr wish from a watcher reaches the host too: one key frame answers it for everybody.
        int keysBefore = source.KeyRequests;
        var link3 = Flows.PeekLink(u3) ?? throw new Exception("watcher has no control link");
        var asked = Stopwatch.StartNew();
        while (source.KeyRequests <= keysBefore && asked.ElapsedMilliseconds < 6000)
        {
            link3.Post(new IdrMsg { LastGood = 0 });
            await Task.Delay(80);
        }
        Check.True(source.KeyRequests > keysBefore, "an idr wish from a watcher causes a key frame");
        Check.Equal(1, host.Media.Sources.Count, "the fresh key frame did not recreate the source");

        await Check.Until(() => pW3.Submitted >= 3, 12000, "the watcher under 20 percent loss still receives pictures");
        Check.True(Volatile.Read(ref dropped) > 0, "the tap really dropped every fifth video datagram of that watcher");
        Check.True(Volatile.Read(ref offeredToLossy) >= 20, "enough video datagrams went to the lossy watcher: " + Volatile.Read(ref offeredToLossy));

        // The others are undisturbed: valid frames, in order, at their full rate.
        foreach (var (name, p) in new[] { ("controller", pC), ("watcher 1", pW1), ("watcher 2", pW2) })
        {
            Check.Equal(0L, p.Corrupt, name + " corrupt frames");
            Check.Equal(0L, p.MissingReference, name + " frames missing their reference");
        }
        long c0 = pC.Submitted, a0 = pW1.Submitted, b0 = pW2.Submitted;
        await Task.Delay(1000);
        long c1 = pC.Submitted - c0, a1 = pW1.Submitted - a0, b1 = pW2.Submitted - b0;
        Check.True(c1 >= 15, $"controller kept its frame rate ({c1} frames in 1 s)");
        Check.True(a1 >= 15, $"watcher 1 kept its frame rate ({a1} frames in 1 s)");
        Check.True(b1 >= 15, $"watcher 2 kept its frame rate ({b1} frames in 1 s)");

        // A watcher may ask for the sound stream, but nothing else it says steers the host.
        int sinkCalls = host.Inputs.Events().Count;
        int powerCalls = host.Power.Count;
        int privacyCreated = host.Privacy.Created;
        int clipTexts = host.Clipboard.Texts.Length;
        int fpsCalls = source.FpsCalls;
        int bitrateCalls = source.Bitrates.Length;
        u1.PointerAbsolute(0.25, 0.25);
        u1.PointerRelative(5, -5);
        u1.Button(1, true); u1.Button(1, false);
        u1.Key(0x41, 0x1E, true); u1.Key(0x41, 0x1E, false);
        u1.Wheel(120, 0);
        u1.Gamepad(0, new PadState(1, 0, 0, 100, 0, 0, 0));
        u1.ReleaseAll();
        u1.SendText("a watcher must not type");
        u1.SetBitrate(1500);
        u1.SetFps(20);
        u1.SetPrivacy(true);
        u1.Power("lock");
        w1.Clipboard.RaiseText("a watcher must not paste");
        Extras(u1).SetViewOnly(true); Extras(u1).SetMuteHost(true); Extras(u1).SetLockOnEnd(true);
        await Task.Delay(700);
        Check.Equal(sinkCalls, host.Inputs.Events().Count, "watcher input is ignored");
        Check.Equal(powerCalls, host.Power.Count, "watcher power is ignored");
        Check.Equal(privacyCreated, host.Privacy.Created, "watcher privacy is ignored");
        Check.Equal(clipTexts, host.Clipboard.Texts.Length, "watcher clipboard is ignored");
        Check.Equal(30, host.Node.Host.Format?.Fps ?? -1, "watcher cannot change the shared frame rate");
        Check.Equal(30, source.Format.Fps, "the encoder still runs at the shared frame rate");
        Check.Equal(fpsCalls, source.FpsCalls, "no fps change reached the encoder");
        // The controller's own rate control may adjust the automatic bitrate at any time; what must never arrive is the watcher's wish.
        Check.False(source.Bitrates.Contains(1500), "the watcher's bitrate request did not reach the encoder: " + string.Join(",", source.Bitrates));
        Check.True(source.Bitrates.Length >= bitrateCalls, "bitrates recorded by the encoder");
        Check.Equal(SessionPhase.Streaming, c.Phase, "controller still streaming");
        Check.False(Presenter(w1).Corrupt > 0 || Presenter(w1).MissingReference > 0, "watcher's attempts did not disturb the stream");

        // The one setting a watcher does own: the sound of its own session.
        u1.SetAudio(true);
        await Check.Until(() => host.Media.ActiveAudioSources > 0 && w1.Media.LastAudioSink is { Count: > 0 }, 6000, "a watcher asking for sound starts the shared audio");
        var audioSink = w1.Media.LastAudioSink ?? throw new Exception("watcher has no audio sink");
        int heard = audioSink.Count;
        await Check.Until(() => audioSink.Count > heard, 3000, "audio packets reach the watcher");
        u1.SetAudio(false);
        await Check.Until(() => host.Media.ActiveAudioSources == 0, 5000, "the audio source stops when no viewer wants sound");

        Extras(u1).SetViewOnly(false); Extras(u1).SetMuteHost(false); Extras(u1).SetLockOnEnd(false);
        await Task.Delay(200);
        await w3w.DisposeAsync(); await w2w.DisposeAsync(); await w1w.DisposeAsync(); await cw.DisposeAsync();
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 6000, "host is free after all viewers left");
        await Check.Until(() => host.Media.ActiveSources == 0, 6000, "capture is released after the last viewer left");
        Check.Equal(1, host.Media.Sources.Count, "no extra capture was ever created");
        ctx.Say($"lossy watcher: {dropped} of {offeredToLossy} video datagrams dropped; frames controller={pC.Submitted} w1={pW1.Submitted} w2={pW2.Submitted} w3={pW3.Submitted}; rates {c1}/{a1}/{b1} per second");
    }

    public static async Task RolesAfterControllerLeaves(TestContext ctx)
    {
        await using var host = new TestPeer("roles-host");
        await using var pc1 = new TestPeer("roles-c1");
        await using var pw1 = new TestPeer("roles-w1");
        await using var pw2 = new TestPeer("roles-w2");
        await using var pc2 = new TestPeer("roles-c2");
        await host.StartAsync(); await pc1.StartAsync(); await pw1.StartAsync(); await pw2.StartAsync(); await pc2.StartAsync();

        var c1w = await ControllerAsync(pc1, host, 24);
        await using var w1w = await WatchAsync(pw1, host);
        await using var w2w = await WatchAsync(pw2, host);
        var c1 = c1w.Session; var w1 = w1w.Session; var w2 = w2w.Session;
        var p1 = Presenter(pw1); var p2 = Presenter(pw2);
        await Check.Until(() => p1.Submitted >= 3 && p2.Submitted >= 3, 6000, "watchers see frames");
        await Check.Until(() => Extras(c1).ViewerCount == 3 && Extras(w1).ViewerCount == 3 && Extras(w2).ViewerCount == 3, 5000, "three viewers announced");
        Check.Equal(24, w1.Format?.Fps ?? -1, "watcher sees the controller's format");
        Check.Equal(24, w2.Format?.Fps ?? -1, "watcher sees the controller's format");
        var firstSource = host.Media.LastSource ?? throw new Exception("no source");

        // The controller leaves: the watchers keep the running stream and its format.
        await c1w.DisposeAsync();
        await Check.Until(() => Extras(w1).ViewerCount == 2 && Extras(w2).ViewerCount == 2, 6000, "watchers learn that the controller left");
        Check.Equal(SessionPhase.Streaming, w1.Phase, "watcher 1 still streaming");
        Check.Equal(SessionPhase.Streaming, w2.Phase, "watcher 2 still streaming");
        Check.True(Extras(w1).IsWatching, "watcher 1 is still only watching");
        Check.Equal(24, w1.Format?.Fps ?? -1, "format stays when the controller leaves");
        Check.Equal(HostPhase.Active, host.Node.Host.Phase, "host is still active for the watchers");
        Check.Equal(1, host.Media.ActiveSources, "the capture keeps running");
        Check.False(firstSource.IsDisposed, "the source was not recreated");
        long a0 = p1.Submitted, b0 = p2.Submitted;
        await Check.Until(() => p1.Submitted >= a0 + 5 && p2.Submitted >= b0 + 5, 5000, "watchers keep receiving frames after the controller left");

        // A new controlling viewer takes the running stream over: same source, same format, and it can steer input again.
        await using var c2w = await ControllerAsync(pc2, host, 30);
        var c2 = c2w.Session;
        await Check.Until(() => Extras(c2).ViewerCount == 3 && Extras(w1).ViewerCount == 3 && Extras(w2).ViewerCount == 3, 6000, "the new controller makes three viewers");
        Check.False(Extras(c2).IsWatching, "the new controller is not a watcher");
        Check.Equal(24, c2.Format?.Fps ?? -1, "the new controller receives the running stream's format, not its own wish");
        Check.Equal(24, w1.Format?.Fps ?? -1, "watcher 1 format is unchanged");
        Check.Equal(1, host.Media.Sources.Count, "no second source for the new controller");
        Check.Equal(1, host.Media.ActiveSources, "the same capture serves all three");
        Check.True(c2.Caps.Input, "the new controller is offered input again");
        c2.Key(0x42, 0x30, true);
        try
        {
            await Check.Until(() => host.Inputs.Sinks.Count >= 1 && host.Inputs.Sinks[^1].Snapshot().Any(c => c.Op == InputOp.Key && c.A == 0x42 && c.C == 1), 6000, "input of the new controller reaches the host");
        }
        catch (TimeoutException e)
        {
            var snap = host.Inputs.Sinks.Count > 0 ? string.Join(";", host.Inputs.Sinks[^1].Snapshot().Select(c => $"{c.Op}:{c.A}:{c.B}:{c.C}")) : "(no sink)";
            throw new TimeoutException($"{e.Message}. sinks={host.Inputs.Sinks.Count} last=[{snap}] events={host.Inputs.Events().Count} hostPhase={host.Node.Host.Phase} viewers={Extras(c2).ViewerCount}. Host log:\n{host.Log.Tail(40)}. Viewer log:\n{pc2.Log.Tail(20)}", e);
        }
        c2.Key(0x42, 0x30, false);

        // The new controller leaves as well: the watchers stay on, still with the format they have.
        await c2w.DisposeAsync();
        await Check.Until(() => Extras(w1).ViewerCount == 2 && Extras(w2).ViewerCount == 2, 6000, "two watchers remain after the second controller left");
        Check.Equal(SessionPhase.Streaming, w1.Phase, "watcher 1 still streaming");
        Check.Equal(24, w1.Format?.Fps ?? -1, "format stays after the second controller left");
        a0 = p1.Submitted; b0 = p2.Submitted;
        await Check.Until(() => p1.Submitted >= a0 + 5 && p2.Submitted >= b0 + 5, 5000, "frames continue for the watchers without a controller");
        Check.Equal(24, host.Node.Host.Format?.Fps ?? -1, "host status keeps the format");

        await w1w.DisposeAsync();
        await Check.Until(() => Extras(w2).ViewerCount == 1, 6000, "the last watcher learns it is alone");
        Check.Equal(SessionPhase.Streaming, w2.Phase, "the last watcher still sees the stream");
        b0 = p2.Submitted;
        await Check.Until(() => p2.Submitted >= b0 + 5, 5000, "frames continue for the last watcher");
        Check.Equal(1, host.Media.ActiveSources, "capture still alive for the last watcher");

        await w2w.DisposeAsync();
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 6000, "the host ends the session with the last viewer");
        await Check.Until(() => host.Media.ActiveSources == 0, 6000, "capture released after the last viewer left");
        Check.Equal(1, host.Media.Sources.Count, "one shared source for the whole lifetime of the stream");
        Check.Equal(SessionPhase.Ended, w2.Phase, "the last watcher sees the session ended");
        ctx.Say($"watchers' frames: w1={p1.Submitted} w2={p2.Submitted} over one source");
    }

    public static async Task ViewOnly(TestContext ctx)
    {
        await using var host = new TestPeer("viewonly-host");
        await using var viewer = new TestPeer("viewonly-viewer");
        await host.StartAsync(); await viewer.StartAsync();
        await using var watch = await ControllerAsync(viewer, host);
        var session = watch.Session;
        var presenter = Presenter(viewer);
        var extras = Extras(session);

        session.Button(1, true);
        session.Key(0x41, 0x1E, true);
        await Check.Until(() => host.Inputs.Sinks.Count >= 1 && host.Inputs.Sinks[^1].Snapshot().Any(c => c.Op == InputOp.Key && c.A == 0x41 && c.C == 1) && host.Inputs.Sinks[^1].Snapshot().Any(c => c.Op == InputOp.Button && c.A == 1 && c.B == 1),
            6000, "held input reached the host");
        var sink = host.Inputs.Sinks[^1];
        Check.False(sink.Snapshot().Any(c => c.Op == InputOp.ReleaseAll), "nothing is released while view-only is off");

        extras.SetViewOnly(true);
        await Check.Until(() => sink.Snapshot().Any(c => c.Op == InputOp.ReleaseAll), 5000, "switching view-only on releases everything held");
        var calls = sink.Snapshot();
        int release = Array.FindIndex(calls, c => c.Op == InputOp.ReleaseAll);
        Check.True(calls.Take(release).Any(c => c.Op == InputOp.Key && c.A == 0x41 && c.C == 1), "the held key came before the release");
        Check.True(calls.Take(release).Any(c => c.Op == InputOp.Button && c.A == 1 && c.B == 1), "the held button came before the release");
        int afterRelease = calls.Length;

        long framesBefore = presenter.Submitted;
        session.Key(0x42, 0x30, true);
        session.Button(2, true);
        session.PointerAbsolute(0.1, 0.9);
        session.PointerRelative(3, 4);
        session.Wheel(120, 0);
        session.Gamepad(0, new PadState(1, 0, 0, 100, 0, 0, 0));
        session.SendText("view-only must not type");
        viewer.Clipboard.RaiseText("view-only must not paste");
        await Task.Delay(800);
        var all = sink.Snapshot();
        Check.Equal(afterRelease, all.Length, "no input reached the sink while view-only is on");
        Check.False(all.Skip(afterRelease).Any(c => c.Op is InputOp.Text or InputOp.Key or InputOp.Button or InputOp.PointerAbsolute or InputOp.PointerRelative or InputOp.Wheel or InputOp.Gamepad), "no input kind slipped through while view-only is on");
        Check.Equal(0, host.Clipboard.Texts.Length, "clipboard from a view-only viewer is ignored");
        await Check.Until(() => presenter.Submitted >= framesBefore + 5, 4000, "the picture keeps coming while view-only is on");

        extras.SetViewOnly(false);
        await Task.Delay(200);
        session.Key(0x42, 0x30, true);
        viewer.Clipboard.RaiseText("allowed again");
        await Check.Until(() => sink.Snapshot().Any(c => c.Op == InputOp.Key && c.A == 0x42 && c.C == 1), 5000, "input works again once view-only is off");
        await Check.Until(() => host.Clipboard.Texts.Contains("allowed again"), 5000, "clipboard works again once view-only is off");
        ctx.Say($"view-only: release-all at call {release}, {afterRelease} calls before the blocked attempts, presenter frames {presenter.Submitted}");
    }

    public static async Task MuteHost(TestContext ctx)
    {
        var speaker = new FakeSpeakerMute();
        await using var host = new TestPeer("mute-host", speakerMute: speaker);
        await using var viewer = new TestPeer("mute-viewer");
        await host.StartAsync(); await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 30, audio: true));
        var session = watch.Session;
        var presenter = Presenter(viewer);
        var extras = Extras(session);
        await Check.Until(() => presenter.Submitted >= 3 && viewer.Media.LastAudioSink is { Count: > 0 }, 8000, "video and sound are flowing");
        var sink = viewer.Media.LastAudioSink ?? throw new Exception("no audio sink");
        Check.False(speaker.On, "the host speakers are not muted at the start");

        extras.SetMuteHost(true);
        await Check.Until(() => speaker.On, 4000, "the host speakers are muted");
        int audioAt = sink.Count;
        long framesAt = presenter.Submitted;
        await Task.Delay(700);
        Check.True(speaker.On, "the mute stays on");
        Check.True(sink.Count >= audioAt + 20, $"the stream keeps its sound while the speakers are muted ({sink.Count - audioAt} packets in 700 ms)");
        Check.True(presenter.Submitted >= framesAt + 10, "the picture keeps coming while the speakers are muted");

        extras.SetMuteHost(false);
        await Check.Until(() => !speaker.On, 4000, "un-muting restores the speakers");
        int heard = sink.Count;
        await Check.Until(() => sink.Count >= heard + 10, 3000, "sound packets keep arriving after un-muting");

        extras.SetMuteHost(true);
        await Check.Until(() => speaker.On, 4000, "muted again");

        // The wish belongs to the session, not to one connection.
        int changes = speaker.Changes;
        long shown = presenter.Submitted;
        Flows.CutControlLink(session, "cut by test");
        await Check.Until(() => session.Phase == SessionPhase.Streaming && presenter.Submitted >= shown + 5 && speaker.Changes >= changes + 2 && speaker.On, 12000, "muted again after a reconnect");
        await watch.DisposeAsync();
        await Check.Until(() => !speaker.On, 6000, "the mute is undone when the session ends");
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 6000, "host listening after the session");
        Check.Equal(0, host.Media.ActiveAudioSources, "the audio source is released");
        ctx.Say($"mute: {sink.Count} audio packets received in total, speaker changed {speaker.Changes} times");
    }

    public static async Task LockOnEnd(TestContext ctx)
    {
        await using var host = new TestPeer("lock-host");
        await using var pa = new TestPeer("lock-a");
        await using var pb = new TestPeer("lock-b");
        await using var pc = new TestPeer("lock-c");
        await using var pd = new TestPeer("lock-d");
        await using var pe = new TestPeer("lock-e");
        await using var pf = new TestPeer("lock-f");
        await host.StartAsync();
        foreach (var p in new[] { pa, pb, pc, pd, pe, pf }) await p.StartAsync();

        async Task<WatchedSession> Open(TestPeer peer)
        {
            var w = await Flows.ConnectAsync(peer, host, Flows.Request(fps: 30));
            await Check.Until(() => Presenter(peer).Submitted >= 2, 6000, peer.Label + " sees frames");
            Extras(w.Session).SetLockOnEnd(true);
            await Task.Delay(150); // the setting travels on the same link ahead of the leave
            return w;
        }

        // 1. The viewer leaves on its own.
        var w1 = await Open(pa);
        await w1.DisposeAsync();
        await Check.Until(() => host.Power.Count == 1, 6000, "lock when the viewer left");
        Check.Equal("lock", host.Power.Calls[^1], "action for the viewer leaving");
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 6000, "host listening after the viewer left");

        // 2. The host disconnects the viewer.
        var w2 = await Open(pb);
        host.Node.DisconnectViewer();
        await Check.Until(() => host.Power.Count == 2, 6000, "lock when the host disconnected the viewer");
        Check.Equal("lock", host.Power.Calls[^1], "action for the disconnect");
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 6000, "host listening after the disconnect");
        await w2.DisposeAsync();

        // 3. The connection is cut without a goodbye.
        var w3 = await Open(pc);
        Flows.CutControlLink(w3.Session);
        await Check.Until(() => host.Power.Count == 3, 6000, "lock when the connection was cut");
        await w3.DisposeAsync();
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 8000, "host listening after the cut");

        // 4. Hosting is switched off at the host while the viewer is there.
        var w4 = await Open(pd);
        await host.Node.SetHostingAsync(false);
        await Check.Until(() => host.Power.Count == 4, 6000, "lock when hosting was switched off");
        Check.Equal("lock", host.Power.Calls[^1], "action for hosting being switched off");
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Off, 4000, "host off");
        await host.Node.SetHostingAsync(true);
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 4000, "host listening again");
        await w4.DisposeAsync();

        // 5. Power actions are not allowed: the host must not lock itself.
        host.Node.Settings.AllowPower = false;
        host.Node.SaveSettings();
        int before = host.Power.Count;
        var w5 = await Open(pe);
        await w5.DisposeAsync();
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 6000, "host listening after the disallowed lock test");
        await Task.Delay(400);
        Check.Equal(before, host.Power.Count, "no lock when power actions are not allowed");

        // 6. The viewer takes the wish back before leaving: no lock either.
        host.Node.Settings.AllowPower = true;
        host.Node.SaveSettings();
        var w6 = await Flows.ConnectAsync(pf, host, Flows.Request(fps: 30));
        await Check.Until(() => Presenter(pf).Submitted >= 2, 6000, "sixth viewer sees frames");
        Extras(w6.Session).SetLockOnEnd(true);
        await Task.Delay(150);
        Extras(w6.Session).SetLockOnEnd(false);
        await Task.Delay(150);
        await w6.DisposeAsync();
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 6000, "host listening after lock-on-end was taken back");
        await Task.Delay(400);
        Check.Equal(before, host.Power.Count, "no lock after the wish was taken back");
        Check.Equal(4, host.Power.Count, "four sessions locked the host, nothing else did");
        ctx.Say($"host locked {host.Power.Count} times: {string.Join(",", host.Power.Calls)}");
    }

    public static async Task WatchLimits(TestContext ctx)
    {
        await using var host = new TestPeer("limits-host");
        await using var first = new TestPeer("limits-first");
        await using var w1 = new TestPeer("limits-w1");
        await using var w2 = new TestPeer("limits-w2");
        await using var w3 = new TestPeer("limits-w3");
        await using var w4 = new TestPeer("limits-w4");
        await host.StartAsync(); await first.StartAsync(); await w1.StartAsync(); await w2.StartAsync(); await w3.StartAsync(); await w4.StartAsync();

        // Pair the first viewer with a short session so that later connections do not ask for pairing again.
        await using (var warm = await Flows.ConnectAsync(first, host))
        {
            await Check.Until(() => Presenter(first).Submitted >= 2, 5000, "warm-up streams");
        }
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 6000, "host free after warm-up");

        // Watching needs a stream: with no viewer sharing a picture there is nothing to watch.
        var lonely = first.Node.Connect(host.Endpoint, Flows.Request(), ViewerRole.Watch);
        await using (var lw = new WatchedSession(lonely))
        {
            await Check.Until(() => lonely.Phase == SessionPhase.Ended, 8000, "watching without a stream ends");
            string why = lonely.EndReason ?? "";
            Check.True(why.Contains("没有在共享"), "clear message when no stream runs: " + why);
        }
        Check.Equal(1, host.PairingCount, "the refused watch did not need a new pairing");
        Check.Equal(HostPhase.Listening, host.Node.Host.Phase, "host still listening after the empty watch");

        // `first` is already trusted now, so this controller connection does not ask for pairing again.
        var firstSession = first.Node.Connect(host.Endpoint, Flows.Request());
        await using var cw = new WatchedSession(firstSession);
        var c = cw.Session;
        await Check.Until(() => c.Phase == SessionPhase.Streaming, 10000, $"controller streaming (phase {c.Phase}, reason {c.EndReason})");
        await Check.Until(() => Presenter(first).Submitted >= 2, 6000, "controller sees the first frames");
        await using var w1s = await WatchAsync(w1, host);
        await using var w2s = await WatchAsync(w2, host);
        await using var w3s = await WatchAsync(w3, host);
        await Check.Until(() => Extras(c).ViewerCount == 4 && Extras(w1s.Session).ViewerCount == 4 && Extras(w2s.Session).ViewerCount == 4 && Extras(w3s.Session).ViewerCount == 4,
            6000, "all four viewers are told that four viewers are on the stream");

        // A fourth watcher is one too many, and the message says so. It pairs first (a new device), then is told.
        var fifth = w4.Node.Connect(host.Endpoint, Flows.Request(), ViewerRole.Watch);
        await using (var fw = new WatchedSession(fifth))
        {
            var request = await host.WaitPairingAsync(8000);
            request.Answer.TrySetResult(true);
            await Check.Until(() => fifth.Phase == SessionPhase.Ended, 8000, "a fourth watcher is turned away");
            string why = fifth.EndReason ?? "";
            Check.True(why.Contains("满") || why.Contains("三位"), "clear message for the fourth watcher: " + why);
        }
        Check.Equal(4, Extras(c).ViewerCount, "the stream still has four viewers");
        Check.Equal(SessionPhase.Streaming, c.Phase, "the controller still streams after the refusal");
        Check.Equal(SessionPhase.Streaming, w1s.Session.Phase, "watcher 1 still streams after the refusal");
        Check.Equal(1, host.Media.ActiveSources, "capture is untouched by the refusal");

        // A second controlling viewer is told that the host is in use and that it can watch instead.
        var second = w1.Node.Connect(host.Endpoint, Flows.Request());
        await using (var sw = new WatchedSession(second))
        {
            await Check.Until(() => second.Phase == SessionPhase.Ended, 8000, "a second controlling viewer is turned away");
            string why = second.EndReason ?? "";
            Check.True(why.Contains("正在被") && why.Contains("请稍后再试"), "busy message for a second controller: " + why);
            Check.True(why.Contains("观看"), "the busy message offers watching instead: " + why);
            Check.True(why.Contains(first.Node.DeviceName), "the busy message names the controller: " + why);
        }
        Check.Equal(4, Extras(c).ViewerCount, "still four viewers after the refused controller");
        Check.Equal(SessionPhase.Streaming, w2s.Session.Phase, "watchers still streaming");
        long before = Presenter(w2).Submitted;
        await Check.Until(() => Presenter(w2).Submitted >= before + 3, 3000, "watchers still receiving frames");

        await w3s.DisposeAsync(); await w2s.DisposeAsync(); await w1s.DisposeAsync(); await cw.DisposeAsync();
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 6000, "host free after everyone left");
        await Check.Until(() => host.Media.ActiveSources == 0, 6000, "capture released");
        ctx.Say("refusals: " + fifth.EndReason + " | " + second.EndReason);
    }
}
