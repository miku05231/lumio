using System.Buffers.Binary;
using System.Reflection;
using Lumio.Core;

namespace Lumio.Tests;

public static class SessionTests
{
    public static IEnumerable<TestCase> Cases => new[]
    {
        Test("session: mirror starts, streams valid frames, and the host returns to listening", BasicMirror),
        Test("session: format change reconfigures the viewer and frames continue without a broken reference", FormatChange),
        Test("session: display switch replaces the source and retargets input", DisplaySwitch),
        Test("session: audio flows, stops and resumes on the viewer's request", AudioToggle),
        Test("session: every discrete input kind arrives exactly once and in order under 5 percent loss", InputUnderLoss, 30000),
        Test("session: release-all reaches the sink when the viewer vanishes", ReleaseOnVanish),
        Test("input: a resting controller does not keep the host busy, a lost host does not leave it shaking", RestingController),
        Test("session: the viewer reconnects by itself after the connection is cut", ReconnectAfterCut),
        Test("session: a recorder gets everything from a key frame on, also after a reconnect, and may fail without harm", Recording, 40000),
        Test("session: a second viewer gets a clear busy message while the first streams", SecondViewerBusy),
        Test("session: held input is released after 1.5 s without media datagrams, and input resumes when they return", InputSilenceRelease),
    };

    internal static InputSender InputOf(IViewerSession session)
    {
        var field = session.GetType().GetField("_media", BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new Exception("no _media field");
        var media = field.GetValue(session) ?? throw new InvalidOperationException("viewer media is not ready");
        var prop = media.GetType().GetProperty("Input", BindingFlags.Instance | BindingFlags.Public) ?? throw new Exception("no Input property");
        return (InputSender)prop.GetValue(media)!;
    }

    internal static TestCase Test(string name, Func<TestContext, Task> run, int timeoutMs = 25000) => new("session", name, run, timeoutMs);

    public static async Task BasicMirror(TestContext ctx)
    {
        await using var host = new TestPeer("basic-host");
        await using var viewer = new TestPeer("basic-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 30));
        var session = watch.Session;
        Check.Equal(SessionPhase.Streaming, session.Phase);
        var presenter = viewer.Media.LastPresenter ?? throw new Exception("viewer never created a presenter");
        await Check.Until(() => presenter.Submitted >= 5, 6000, "presenter receives frames");
        Check.Equal(0L, presenter.Corrupt, "corrupt frames");
        Check.Equal(0L, presenter.MissingReference, "frames missing their reference");
        Check.True(presenter.FirstFrameCount >= 5, "frames submitted");
        var format = session.Format ?? throw new Exception("no format");
        Check.Equal(VideoCodec.H264, format.Codec, "codec");
        Check.Equal(640, format.Width, "width");
        Check.Equal(360, format.Height, "height");
        Check.Equal(30, format.Fps, "fps");
        Check.Equal(VideoCodec.H264, presenter.Format!.Codec, "presenter codec");
        Check.Equal(360, presenter.Format!.Height, "presenter height");
        Check.Equal(HostPhase.Active, host.Node.Host.Phase, "host phase");
        Check.Equal("Fake encoder", host.Node.Host.EncoderName, "encoder name");
        Check.Equal(30, host.Node.Host.Format!.Fps, "host format fps");
        var source = host.Media.LastSource ?? throw new Exception("host never created a video source");
        Check.True(source.IsStarted, "source started");
        Check.Equal(1, host.Media.ActiveSources, "one active source");
        Check.True(presenter.FrameIndices().SequenceEqual(Enumerable.Range(0, presenter.FrameIndices().Length).Select(i => (uint)i)), "frames arrive in order from index 0");
        await Check.Until(() => watch.Stats().Length >= 1, 2500, "stats reported");

        await watch.DisposeAsync();
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host listening after viewer left");
        await Check.Until(() => host.Media.ActiveSources == 0, 5000, "host source disposed");
        await Check.Until(() => session.Phase == SessionPhase.Ended, 3000, "viewer ended");
    }

    public static async Task FormatChange(TestContext ctx)
    {
        await using var host = new TestPeer("fmt-host");
        await using var viewer = new TestPeer("fmt-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 30));
        var session = watch.Session;
        var presenter = viewer.Media.LastPresenter ?? throw new Exception("no presenter");
        var source = host.Media.LastSource ?? throw new Exception("no source");
        await Check.Until(() => presenter.Submitted >= 3, 5000, "first frames");
        int sourcesBefore = host.Media.Sources.Count;

        source.ChangeFormat(new VideoFormat(VideoCodec.Hevc, 800, 450, 24, 0));
        await Check.Until(() => session.Format is { Codec: VideoCodec.Hevc, Width: 800, Height: 450, Fps: 24 }, 5000, "viewer sees the new configuration");
        await Check.Until(() => presenter.Format is { Codec: VideoCodec.Hevc, Width: 800, Height: 450, Fps: 24 }, 5000, "presenter reconfigured");
        Check.Equal(800, presenter.VideoWidth, "presenter width updated");
        Check.Equal(450, presenter.VideoHeight, "presenter height updated");
        Check.True(presenter.Configurations().Count(c => c.Codec == VideoCodec.Hevc && c.Width == 800 && c.Fps == 24) >= 1, "presenter received the new format");
        Check.Equal(VideoCodec.Hevc, host.Node.Host.Format!.Codec, "host status reports the new codec");
        Check.Equal(sourcesBefore, host.Media.Sources.Count, "format change does not replace the source");

        int seen = presenter.FrameIndices().Length;
        await Check.Until(() => presenter.FrameIndices().Length >= seen + 10, 5000, "frames continue after the format change");
        Check.Equal(0L, presenter.Corrupt, "corrupt frames after change");
        Check.Equal(0L, presenter.MissingReference, "missing references after change");
        var indices = presenter.FrameIndices();
        for (int i = 1; i < indices.Length; i++) Check.Equal(indices[i - 1] + 1, indices[i], "frame index continuity at " + i);
        var stats = watch.Stats();
        if (stats.Length > 0) Check.Equal(VideoCodec.Hevc, stats[^1].Format.Codec, "stats carry the new format");
        Check.Equal(24, source.Format.Fps, "source keeps its format");
    }

    public static async Task DisplaySwitch(TestContext ctx)
    {
        await using var host = new TestPeer("disp-host");
        await using var viewer = new TestPeer("disp-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 30));
        var session = watch.Session;
        var presenter = viewer.Media.LastPresenter ?? throw new Exception("no presenter");
        var first = host.Media.LastSource ?? throw new Exception("no source");
        await Check.Until(() => presenter.Submitted >= 3, 5000, "first frames");
        Check.False(first.IsDisposed, "first source is alive");

        session.SelectDisplay("d2");
        await Check.Until(() => host.Media.Sources.Count >= 2, 5000, "source for the second display");
        var second = host.Media.LastSource!;
        await Check.Until(() => first.IsDisposed, 5000, "first source disposed after the switch");
        Check.Equal(1, host.Media.ActiveSources, "exactly one active source");
        Check.False(second.IsDisposed, "second source alive");
        await Check.Until(() => second.Emitted >= 3, 5000, "second display emits frames");

        session.PointerAbsolute(0.25, 0.75);
        await Check.Until(() => host.Inputs.Sinks.Count >= 1 && host.Inputs.Sinks[^1].Target?.Id == "d2", 5000, "input target follows the new display");
        var sink = host.Inputs.Sinks[^1];
        Check.Equal("d2", sink.Target?.Id, "input target after switching");
        Check.True(sink.Snapshot().Any(c => c.Op == InputOp.PointerAbsolute && Math.Abs(c.U - 0.25) < 0.001 && Math.Abs(c.V - 0.75) < 0.001), "pointer after switch reached the sink");

        var indices = presenter.FrameIndices();
        await Check.Until(() => presenter.FrameIndices().Length >= indices.Length + 5, 5000, "frames continue from the second display");
        indices = presenter.FrameIndices();
        for (int i = 1; i < indices.Length; i++)
        {
            if (indices[i] != indices[i - 1] + 1)
                throw new Exception(
                    $"frame index continuity at {i}: expected {indices[i - 1] + 1} got {indices[i]}; frames=[{string.Join(",", indices)}]; " +
                    $"first emitted={first.Emitted} disposed={first.IsDisposed}; second emitted={second.Emitted} disposed={second.IsDisposed}; " +
                    $"sources={host.Media.Sources.Count} active={host.Media.ActiveSources}; phases={watch.DescribePhases()}; " +
                    $"configs=[{string.Join(",", presenter.Configurations().Select(f => $"{f.Codec}/{f.Width}x{f.Height}@{f.Fps}"))}]; " +
                    $"viewer totals={TotalsOf(session)}; host sender={SenderOf(host.Node)}; " +
                    $"host log: {host.LogTail(30)}");
        }
        Check.Equal(0L, presenter.Corrupt, "corrupt frames across display switch");
        Check.Equal(0L, presenter.MissingReference, "missing references across display switch");
        Check.Equal(2, session.Displays.Count(d => d.Id == "d1" || d.Id == "d2"), "viewer knows both displays");

        session.SelectDisplay("d1");
        await Check.Until(() => host.Media.Sources.Count >= 3, 5000, "source for the first display again");
        await Check.Until(() => second.IsDisposed, 5000, "second source disposed");
        Check.Equal(1, host.Media.ActiveSources, "one active source after switching back");
        await Check.Until(() => host.Inputs.Sinks[^1].Target?.Id == "d1", 5000, "input target back on the first display");
        await Check.Until(() => host.Media.LastSource!.Emitted >= 3, 5000, "third source emits frames");
        Check.True(watch.Phases().Contains(SessionPhase.Streaming), "still streaming after display switches");
    }

    static string TotalsOf(IViewerSession session)
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            var media = session.GetType().GetField("_media", F)?.GetValue(session);
            var frames = media?.GetType().GetField("_frames", F)?.GetValue(media);
            var totals = frames?.GetType().GetMethod("Snapshot", F)?.Invoke(frames, null);
            if (totals == null) return "no snapshot";
            return string.Join(",", totals.GetType().GetFields(F).Select(f => $"{f.Name}={f.GetValue(totals)}"));
        }
        catch (Exception e) { return "unreadable " + e.Message; }
    }

    static string SenderOf(ILumioNode node)
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            var server = node.GetType().GetField("_server", F)?.GetValue(node);
            var active = server?.GetType().GetField("_active", F)?.GetValue(server);
            var stream = active?.GetType().GetField("_stream", F)?.GetValue(active);
            var video = stream?.GetType().GetField("_video", F)?.GetValue(stream);
            if (video == null) return "no sender";
            var parts = new List<string>();
            foreach (var name in new[] { "FramesSent", "FramesDropped", "DatagramsRepeated", "Overflowed", "NextIndex", "_needKey", "_nextIndex", "_sentEnd" })
            {
                var f = video.GetType().GetField(name, F);
                if (f != null) parts.Add($"{name}={f.GetValue(video)}");
            }
            var q = video.GetType().GetField("_queue", F)?.GetValue(video);
            if (q != null) parts.Add("queue=" + (int)(q.GetType().GetProperty("Count")?.GetValue(q) ?? -1));
            var next = video.GetType().GetProperty("NextIndex", F);
            if (next != null) parts.Add($"NextIndex={next.GetValue(video)}");
            return string.Join(",", parts);
        }
        catch (Exception e) { return "unreadable " + e.Message; }
    }

    public static async Task AudioToggle(TestContext ctx)
    {
        await using var host = new TestPeer("audio-host");
        await using var viewer = new TestPeer("audio-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 30, audio: true));
        var session = watch.Session;
        var sink = viewer.Media.LastAudioSink ?? throw new Exception("no audio sink");
        await Check.Until(() => sink.Packets().Length >= 12, 5000, "audio packets arrive");
        Check.Equal(1, host.Media.ActiveAudioSources, "audio source active");
        Check.Equal(1, host.Media.AudioSources.Count, "one audio source created");
        var packets = sink.Packets();
        for (int i = 0; i < packets.Length; i++)
        {
            var p = packets[i];
            uint seq = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(p.Opus);
            Check.Equal(seq + 1, p.Sequence, "audio sequence at " + i);
            Check.True(p.Opus.Length >= 5, "audio payload nonempty");
            for (int k = 4; k < Math.Min(p.Opus.Length, 20); k++) Check.Equal((byte)(seq * 31 + k), p.Opus[k], "audio payload at " + i + "/" + k);
            if (i > 0) Check.True(p.Sequence > packets[i - 1].Sequence, "audio sequence increases at " + i);
        }

        session.SetAudio(false);
        await Check.Until(() => host.Media.ActiveAudioSources == 0, 5000, "audio source stopped");
        await Task.Delay(200);
        int afterStop = sink.Packets().Length;
        await Task.Delay(300);
        Check.Equal(afterStop, sink.Packets().Length, "no more audio after stopping");
        Check.True(host.Media.AudioSources.First().IsDisposed, "first audio source disposed");

        session.SetAudio(true);
        await Check.Until(() => host.Media.ActiveAudioSources == 1, 5000, "audio source restarted");
        await Check.Until(() => sink.Packets().Length >= afterStop + 8, 5000, "audio resumes");
        Check.Equal(2, host.Media.AudioSources.Count, "second audio source created");
        var resumed = sink.Packets();
        Check.True(resumed[^1].Sequence > resumed[afterStop - 1].Sequence, "audio continues with fresh sequence numbers");
        Check.Equal(VideoCodec.H264, session.Format!.Codec, "video unaffected");
    }

    static List<InputCall> DiscreteOnly(InputCall[] calls) => calls.Where(c => c.Op is InputOp.Button or InputOp.Wheel or InputOp.Key or InputOp.Touch or InputOp.ReleaseAll).ToList();

    static string Show(IEnumerable<InputCall> calls) => string.Join(" ; ", calls.Select(c => c.ToString()));

    public static async Task InputUnderLoss(TestContext ctx)
    {
        int inputDatagrams = 0, dropped = 0;
        DatagramTap tap = (ReadOnlySpan<byte> d, SendDatagram next) =>
        {
            if (d.Length >= 8 && d[0] == (byte)MediaType.Input)
            {
                Interlocked.Increment(ref inputDatagrams);
                uint seq = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(4, 4));
                if (seq % 20 == 7) { Interlocked.Increment(ref dropped); return; }
            }
            next(d);
        };
        await using var host = new TestPeer("input-host");
        await using var viewer = new TestPeer("input-viewer", mediaTap: tap);
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 30));
        var session = watch.Session;
        var presenter = viewer.Media.LastPresenter ?? throw new Exception("no presenter");
        await Check.Until(() => presenter.Submitted >= 2, 5000, "video started");

        var expected = new List<InputCall>();
        var sender = InputOf(session);
        async Task Step(Action action, params InputCall[] expect)
        {
            action();
            expected.AddRange(expect);
            await Task.Delay(4);
        }

        // Discrete events of every kind that has an identity on the wire.
        await Step(() => session.Button(1, true), new InputCall(InputOp.Button, A: 1, B: 1));
        await Step(() => session.Button(1, false), new InputCall(InputOp.Button, A: 1, B: 0));
        await Step(() => session.Wheel(120, -120), new InputCall(InputOp.Wheel, A: 120, B: -120));
        await Step(() => session.Key(0x41, 0x1E, true), new InputCall(InputOp.Key, A: 0x41, B: 0x1E, C: 1));
        await Step(() => session.Key(0x41, 0x1E, false), new InputCall(InputOp.Key, A: 0x41, B: 0x1E, C: 0));
        await Step(() => sender.Discrete(new InputEvent { Kind = InputKind.Touch, A = 3, B = (int)TouchPhase.Down, C = 20000, D = 30000, E = 45000 }),
            new InputCall(InputOp.Touch, A: 3, B: 0, U: 20000 / 65535.0, V: 30000 / 65535.0, P: 45000 / 65535.0));
        await Step(() => sender.Discrete(new InputEvent { Kind = InputKind.Touch, A = 3, B = (int)TouchPhase.Move, C = 25000, D = 31000, E = 46000 }),
            new InputCall(InputOp.Touch, A: 3, B: 1, U: 25000 / 65535.0, V: 31000 / 65535.0, P: 46000 / 65535.0));
        await Step(() => sender.Discrete(new InputEvent { Kind = InputKind.Touch, A = 3, B = (int)TouchPhase.Up, C = 25000, D = 31000, E = 0 }),
            new InputCall(InputOp.Touch, A: 3, B: 2, U: 25000 / 65535.0, V: 31000 / 65535.0, P: 0));
        // A button with coordinates first positions the pointer (continuous) and then presses.
        await Step(() => session.Button(2, true, 16384 / 65535.0, 1.0), new InputCall(InputOp.Button, A: 2, B: 1));
        await Step(() => session.Button(2, false), new InputCall(InputOp.Button, A: 2, B: 0));
        await Step(() => session.Wheel(0, -120), new InputCall(InputOp.Wheel, A: 0, B: -120));
        await Step(() => session.Button(3, true), new InputCall(InputOp.Button, A: 3, B: 1));
        await Step(() => session.Button(3, false), new InputCall(InputOp.Button, A: 3, B: 0));
        await Step(() => session.Key(0x70, 0x3B, true), new InputCall(InputOp.Key, A: 0x70, B: 0x3B, C: 1));
        await Step(() => session.Key(0x70, 0x3B, false), new InputCall(InputOp.Key, A: 0x70, B: 0x3B, C: 0));
        // System actions are valid input but have no sink call on a desktop: the host logs that they do nothing.
        await Step(() => session.SystemAction(2));
        await Step(() => session.SystemAction(5));
        // Explicit release-all is the last discrete event of this sequence.
        await Step(() => session.ReleaseAll(), new InputCall(InputOp.ReleaseAll));

        // Continuous kinds: newest wins, but each must still reach the sink.
        session.PointerAbsolute(0.125, 0.75);
        await Task.Delay(70);
        // One of these may be lost for good (PROTOCOL.md 4), so it is sent three times, each in a datagram of its own.
        for (int i = 0; i < 3; i++) { session.PointerRelative(7, -3); await Task.Delay(70); }
        var pad = new PadState(0x1001, 12, 34, 1234, -2345, 3456, -4567);
        session.Gamepad(1, pad);
        await Task.Delay(120);

        await Check.Until(() => host.Inputs.Sinks.Count >= 1 && DiscreteOnly(host.Inputs.Sinks[^1].Snapshot()).Count >= expected.Count, 8000, "all discrete events reach the host");
        await Task.Delay(100);
        var sink = host.Inputs.Sinks[^1];
        var all = sink.Snapshot();
        var actual = DiscreteOnly(all);
        Check.Equal(expected.Count, actual.Count, "number of discrete input calls");
        for (int i = 0; i < expected.Count; i++)
        {
            Check.Equal(expected[i].Op, actual[i].Op, $"discrete op #{i}");
            if (expected[i].Op == InputOp.Touch)
            {
                Check.Equal(expected[i].A, actual[i].A, $"touch pointer #{i}");
                Check.Equal(expected[i].B, actual[i].B, $"touch phase #{i}");
                Check.Near(expected[i].U, actual[i].U, 1e-9, $"touch u #{i}");
                Check.Near(expected[i].V, actual[i].V, 1e-9, $"touch v #{i}");
                Check.Near(expected[i].P, actual[i].P, 1e-9, $"touch pressure #{i}");
            }
            else
            {
                Check.Equal(expected[i], actual[i], $"discrete call #{i} ({expected[i].Op})");
            }
        }
        Check.True(all.Any(c => c.Op == InputOp.PointerAbsolute && Math.Abs(c.U - 16384 / 65535.0) < 1e-9 && Math.Abs(c.V - 65534 / 65535.0) < 1e-9),
            "button coordinates positioned the pointer: " + Show(all.Where(c => c.Op is InputOp.PointerAbsolute or InputOp.Button).Take(12)));
        Check.True(all.Any(c => c.Op == InputOp.PointerAbsolute && Math.Abs(c.U - 8192 / 65535.0) < 1e-6 && Math.Abs(c.V - 49151 / 65535.0) < 1e-6),
            "absolute pointer value reached the sink: " + Show(all.Where(c => c.Op == InputOp.PointerAbsolute)));
        Check.True(all.Any(c => c.Op == InputOp.PointerRelative && c.A == 7 && c.B == -3),
            "relative pointer value reached the sink: " + Show(all.Where(c => c.Op == InputOp.PointerRelative)));
        Check.True(all.Any(c => c.Op == InputOp.Gamepad && c.A == 1 && c.Pad == pad),
            "gamepad state reached the sink: " + Show(all.Where(c => c.Op == InputOp.Gamepad)));
        Check.True(host.Log.Lines.Any(l => l.Contains("phone buttons do nothing on a computer")), "system action was seen and refused with a log line");
        Check.Equal(0L, presenter.MissingReference, "video reference intact under input loss");
        Check.False(sink.IsDisposed, "input sink still alive");
        Check.True(dropped > 0, "the tap really dropped input datagrams");
        Check.True(inputDatagrams >= 20, "enough input datagrams were sent");
        Check.Near(0.05, dropped / (double)inputDatagrams, 0.01, "input loss ratio");
        ctx.Say($"input datagrams sent {inputDatagrams}, dropped {dropped}, discrete events {expected.Count}");
    }

    /// <summary>A controller that only lies there must not keep the host at full rate, and a lost host must not leave it shaking.</summary>
    public static async Task RestingController(TestContext ctx)
    {
        await using var host = new TestPeer("rest-host", new Timings { Silence = TimeSpan.FromSeconds(2) });
        await using var viewer = new TestPeer("rest-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        var watch = await Flows.ConnectAsync(viewer, host);
        var session = watch.Session;
        var presenter = viewer.Media.LastPresenter ?? throw new Exception("no presenter");
        await Check.Until(() => presenter.Submitted >= 2, 5000, "video started");
        var source = host.Media.LastSource ?? throw new Exception("no source");
        PadState rest = new(0, 0, 0, 128, -129, 300, -1), held = new(0x1000, 0, 0, 128, -129, 300, -1);
        PadState? Last() => host.Inputs.Sinks.Count == 0 ? null : host.Inputs.Sinks[^1].Snapshot().Where(c => c.Op == InputOp.Gamepad).Select(c => (PadState?)c.Pad).LastOrDefault();
        for (int i = 0; i < 6; i++) { session.Gamepad(0, rest with { Lx = (short)(128 + i) }); await Task.Delay(50); }
        await Check.Until(() => Last() is { Lx: 133 }, 3000, "a resting state still reaches the game");
        Check.Equal(0, source.Stirred, "a resting controller does not stir the source");
        session.Gamepad(0, held);
        await Check.Until(() => Last() == held && source.Stirred > 0, 3000, "a button does");
        session.Gamepad(0, rest);
        await Check.Until(() => Last() == rest, 3000, "letting go arrives");
        await Task.Delay(150); // its repeats
        int before = source.Stirred;
        session.Gamepad(0, rest with { Lx = 140 });
        await Check.Until(() => Last() is { Lx: 140 }, 3000, "at rest again");
        Check.Equal(before, source.Stirred, "quiet after letting go");

        host.Inputs.Sinks[^1].RaiseRumble(0, 500, 600);
        await Check.Until(() => watch.Rumbles().Any(r => r == (0, 500, 600)), 3000, "the rumble reaches the viewer");
        await host.DisposeAsync();
        await Check.Until(() => watch.Rumbles().Last(r => r.Pad == 0) == (0, 0, 0), 6000, "the rumble ends with the stream");
        await session.DisposeAsync();
    }

    public static async Task ReleaseOnVanish(TestContext ctx)
    {
        var timings = new Timings { Silence = TimeSpan.FromSeconds(2) };
        await using var host = new TestPeer("vanish-host", timings);
        await using var viewer = new TestPeer("vanish-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        var watch = await Flows.ConnectAsync(viewer, host);
        var session = watch.Session;
        var presenter = viewer.Media.LastPresenter ?? throw new Exception("no presenter");
        await Check.Until(() => presenter.Submitted >= 2, 5000, "video started");
        session.Button(1, true);
        session.Key(0x41, 0x1E, true);
        InputOf(session).Discrete(new InputEvent { Kind = InputKind.Touch, A = 2, B = 0, C = 20000, D = 20000, E = 30000 });
        await Check.Until(() => host.Inputs.Sinks.Count >= 1 && host.Inputs.Sinks[^1].Snapshot().Any(c => c.Op == InputOp.Touch), 5000, "held input reached the host");
        var sink = host.Inputs.Sinks[^1];
        Check.False(sink.IsDisposed, "sink alive while streaming");
        Check.False(sink.Snapshot().Any(c => c.Op == InputOp.ReleaseAll), "nothing released yet");

        Flows.CutControlLink(session);
        await session.DisposeAsync(); // the viewer process is gone: no reconnect, no more datagrams
        await Check.Until(() => sink.Snapshot().Any(c => c.Op == InputOp.ReleaseAll), 6000, "release-all after the viewer went silent");
        var calls = sink.Snapshot();
        int release = Array.FindIndex(calls, c => c.Op == InputOp.ReleaseAll);
        Check.True(calls.Take(release).Any(c => c.Op == InputOp.Key && c.C == 1), "key was held before release");
        Check.True(calls.Take(release).Any(c => c.Op == InputOp.Button && c.B == 1), "button was held before release");
        Check.True(calls.Take(release).Any(c => c.Op == InputOp.Touch && c.B == 0), "touch was held before release");
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 9000, "host gives up on the vanished viewer");
        await Check.Until(() => sink.IsDisposed, 3000, "input sink disposed when the session ends");
        // Sources are disposed on their own threads; the status turns to Listening before they are all gone.
        await Check.Until(() => host.Media.ActiveSources == 0, 3000, "video source disposed");
        Check.Equal(1, host.PairingCount, "no new pairing on reconnect attempts");
        Check.Equal(SessionPhase.Ended, session.Phase);
        await watch.DisposeAsync();
    }

    public static async Task ReconnectAfterCut(TestContext ctx)
    {
        await using var host = new TestPeer("reconnect-host");
        await using var viewer = new TestPeer("reconnect-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host);
        var session = watch.Session;
        var presenter = viewer.Media.LastPresenter ?? throw new Exception("no presenter");
        await Check.Until(() => presenter.Submitted >= 3, 5000, "first frames");
        int pairings = host.PairingCount;

        Flows.CutControlLink(session, "cut by test");
        await Check.Until(() => watch.Phases().Contains(SessionPhase.Reconnecting), 6000, "viewer reports reconnecting: " + watch.DescribePhases());
        long before = presenter.Submitted;
        await Check.Until(() => session.Phase == SessionPhase.Streaming && presenter.Submitted >= before + 5, 12000, "frames resume on the new connection: " + watch.DescribePhases() + " reason " + session.EndReason);
        Check.Equal(pairings, host.PairingCount, "reconnect does not pair again");
        Check.Equal(HostPhase.Active, host.Node.Host.Phase, "host active again");
        Check.Equal(1, host.Media.ActiveSources, "one source active after reconnect");
        Check.True(host.Media.Sources.Count >= 2, "new source created for the new stream");
        Check.True(host.Media.Sources.First().IsDisposed, "first source disposed");
        ctx.Say($"reconnect frames: {string.Join(",", presenter.FrameIndices())} corrupt={presenter.Corrupt} missing={presenter.MissingReference} sources={host.Media.Sources.Count}");
        foreach (var s in host.Media.Sources) ctx.Say($"  source disposed={s.IsDisposed} started={s.IsStarted} emitted={s.Emitted} keyReq={s.KeyRequests} errors={s.Errors.Length}");
        await Task.Delay(200);
        foreach (var s in host.Media.Sources) ctx.Say($"  later emitted={s.Emitted}");
        ctx.Say($"reconnect frames later: {string.Join(",", presenter.FrameIndices())}");
        ctx.Say(host.Log.Tail(15));
        Check.Equal(0L, presenter.Corrupt, "corrupt frames after reconnect");
        Check.Equal(0L, presenter.MissingReference, "missing references after reconnect");
        var after = presenter.FrameIndices();
        Check.True(after[^1] >= 5, "new stream restarted frame numbering");
        Check.Equal(SessionPhase.Streaming, session.Phase, "session recovered");
        await Check.Until(() => session.Phase == SessionPhase.Streaming, 1000, "still streaming");
        await watch.DisposeAsync();
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host listening at the end");
    }

    sealed class Tape : IMediaRecorder
    {
        public readonly List<(uint Index, bool Key, VideoFormat Format)> Pictures = [];
        public readonly List<uint> Sound = [];
        public bool Broken;
        public int Count { get { lock (Pictures) return Pictures.Count; } }
        public int Sounds { get { lock (Sound) return Sound.Count; } }
        public IReadOnlyList<string> Files => [];
        public TimeSpan Length => default;
        public long Bytes => 0;
        public event Action<string>? Failed { add { } remove { } }
        public void Video(ReadOnlySpan<byte> frame, bool keyFrame, long ticks, VideoFormat format)
        {
            if (Broken) throw new IOException("disk is gone");
            lock (Pictures) Pictures.Add(((uint)Pictures.Count, keyFrame, format));
        }
        public void Audio(uint sequence, ReadOnlySpan<byte> opus, long ticks) { lock (Sound) Sound.Add(sequence); }
        public Task<IReadOnlyList<string>> FinishAsync() => Task.FromResult(Files);
        public void Dispose() { }
    }

    public static async Task Recording(TestContext ctx)
    {
        await using var host = new TestPeer("record-host");
        await using var viewer = new TestPeer("record-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(fps: 30, audio: true));
        var session = watch.Session;
        var presenter = viewer.Media.LastPresenter ?? throw new Exception("no presenter");
        await Check.Until(() => presenter.Submitted >= 40, 6000, "a running stream");
        var tape = new Tape();
        long shown = presenter.Submitted;
        session.Record(tape);
        await Check.Until(() => { lock (tape.Pictures) return tape.Pictures.Any(p => p.Key); }, 1500, "a key frame comes soon, asked for by the recorder");
        await Check.Until(() => tape.Sounds >= 20, 3000, "sound");
        await Check.Until(() => presenter.Submitted > shown + 5, 1500, "the picture on the screen goes on");
        Check.Equal(0L, presenter.MissingReference, "nothing was left out for the viewer");
        lock (tape.Pictures) Check.Equal(640, tape.Pictures[0].Format.Width, "format comes along");

        Flows.CutControlLink(session, "cut by test");
        await Check.Until(() => watch.Phases().Contains(SessionPhase.Reconnecting), 6000, "reconnecting");
        int before = tape.Count;
        await Check.Until(() => session.Phase == SessionPhase.Streaming && tape.Count >= before + 10, 12000, "recorded again after the reconnect");
        lock (tape.Pictures) Check.True(tape.Pictures.Skip(before).Any(p => p.Key), "with a key frame");
        lock (tape.Sound) Check.True(tape.Sound.Zip(tape.Sound.Skip(1)).All(p => p.Second > p.First), "sound numbers rise over the reconnect");

        // A computer never sends a key frame by itself, but a file needs some to jump to.
        int keysBefore;
        lock (tape.Pictures) keysBefore = tape.Pictures.Count(p => p.Key);
        await Check.Until(() => { lock (tape.Pictures) return tape.Pictures.Count(p => p.Key) > keysBefore; }, 7500, "another key frame after about five seconds of recording");

        shown = presenter.Submitted;
        tape.Broken = true;
        await Check.Until(() => presenter.Submitted >= shown + 20, 5000, "a recorder that fails does not cost the picture");
        int at = tape.Sounds;
        await Task.Delay(300);
        Check.Equal(at, tape.Sounds, "and is not asked again");
        session.Record(null);
        Check.Equal(SessionPhase.Streaming, session.Phase, "still streaming");
    }

    public static async Task SecondViewerBusy(TestContext ctx)
    {
        await using var host = new TestPeer("busy-host");
        await using var first = new TestPeer("busy-first");
        await using var second = new TestPeer("busy-second");
        await host.StartAsync();
        await first.StartAsync();
        await second.StartAsync();

        await using (var warm = await Flows.ConnectAsync(second, host))
        {
            Check.Equal(SessionPhase.Streaming, warm.Session.Phase);
            await warm.DisposeAsync();
            await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host free after warm-up");
        }

        await using var watch1 = await Flows.ConnectAsync(first, host);
        var presenter1 = first.Media.LastPresenter ?? throw new Exception("no presenter for the first viewer");
        await Check.Until(() => presenter1.Submitted >= 3, 5000, "first viewer sees frames");
        int pairings = host.PairingCount;

        var s2 = second.Node.Connect(host.Endpoint, Flows.Request());
        await using var watch2 = new WatchedSession(s2);
        await Check.Until(() => s2.Phase == SessionPhase.Ended, 8000, "second viewer is turned away");
        string reason = s2.EndReason ?? "";
        Check.True(reason.Contains("正在被") && reason.Contains("请稍后再试"), "clear busy message for the second viewer: " + reason);
        Check.True(reason.Contains(first.Node.DeviceName), "busy message names the viewer using the host: " + reason);
        Check.Equal(pairings, host.PairingCount, "a known second viewer does not need to pair again");
        Check.Equal(SessionPhase.Streaming, watch1.Session.Phase, "first viewer still streaming");
        long before = presenter1.Submitted;
        await Task.Delay(250);
        Check.True(presenter1.Submitted > before, "first viewer keeps receiving frames");
        Check.Equal(HostPhase.Active, host.Node.Host.Phase, "host still active for the first viewer");
        ctx.Say($"busy frames: {string.Join(",", presenter1.FrameIndices())} corrupt={presenter1.Corrupt} missing={presenter1.MissingReference} sources={host.Media.Sources.Count}");
        Check.Equal(0L, presenter1.MissingReference, "first stream unaffected");
    }

    public static async Task InputSilenceRelease(TestContext ctx)
    {
        int dropViewerDatagrams = 0, dropped = 0;
        DatagramTap tap = (ReadOnlySpan<byte> d, SendDatagram next) =>
        {
            if (Volatile.Read(ref dropViewerDatagrams) != 0) { Interlocked.Increment(ref dropped); return; }
            next(d);
        };
        await using var host = new TestPeer("silence-host");
        await using var viewer = new TestPeer("silence-viewer", mediaTap: tap);
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host);
        var session = watch.Session;
        var presenter = viewer.Media.LastPresenter ?? throw new Exception("no presenter");
        await Check.Until(() => presenter.Submitted >= 3, 5000, "video flowing");
        session.PointerAbsolute(0.5, 0.5);
        session.Key(0x41, 0x1E, true);
        session.Button(1, true);
        await Check.Until(() => host.Inputs.Sinks.Count >= 1 && host.Inputs.Sinks[^1].Snapshot().Any(c => c.Op == InputOp.Key && c.C == 1), 5000, "held key reached the host");
        var sink = host.Inputs.Sinks[^1];
        Check.False(sink.Snapshot().Any(c => c.Op == InputOp.ReleaseAll), "nothing released while datagrams arrive");

        // The viewer keeps sending hellos and input repeats, but nothing reaches the host any more.
        Volatile.Write(ref dropViewerDatagrams, 1);
        long droppedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        await Check.Until(() => sink.Snapshot().Any(c => c.Op == InputOp.ReleaseAll), 5000, "the host releases held input after 1.5 s without datagrams");
        double waited = System.Diagnostics.Stopwatch.GetElapsedTime(droppedAt).TotalMilliseconds;
        Check.True(waited >= 1400, "release-all was not premature: " + waited.ToString("F0") + " ms");
        Check.Equal(SessionPhase.Streaming, session.Phase, "the session itself stays up while media datagrams are missing");
        Check.False(sink.IsDisposed, "sink stays alive while the session streams");
        Check.Equal(1, host.Media.ActiveSources, "video source is still running");
        int releases = sink.Snapshot().Count(c => c.Op == InputOp.ReleaseAll);
        await Task.Delay(300);
        Check.Equal(releases, sink.Snapshot().Count(c => c.Op == InputOp.ReleaseAll), "release-all is not repeated while nothing is held");

        Volatile.Write(ref dropViewerDatagrams, 0);
        await Task.Delay(150);
        session.Key(0x41, 0x1E, false);
        session.Button(1, false);
        await Check.Until(() => sink.Snapshot().Any(c => c.Op == InputOp.Key && c.C == 0) && sink.Snapshot().Any(c => c.Op == InputOp.Button && c.B == 0), 5000, "input works again once datagrams flow again");
        Check.Equal(SessionPhase.Streaming, session.Phase, "still streaming at the end");
        ctx.Say($"release-all came {waited:F0} ms after the viewer's datagrams were dropped ({dropped} were discarded by the tap)");
    }
}
