using Lumio.Core;

namespace Lumio.Tests;

/// <summary>Every way out of a session has to release the host's devices, threads and leases, also when capture fails.</summary>
internal static class ResourceTests
{
    public static IEnumerable<TestCase> Cases => new[]
    {
        new TestCase("resources", "resources: host disconnect releases sources, audio, input, privacy and the viewer's devices", HostDisconnect, 30000),
        new TestCase("resources", "resources: a vanished viewer releases input and the virtual display lease of an extended session", VanishedExtend, 30000),
        new TestCase("resources", "resources: stopping hosting and disposing a node with a live session release everything", StopAndDispose, 30000),
        new TestCase("resources", "resources: a capture source that fails to start or cannot be created ends the session cleanly and the host recovers", CaptureStartFailure, 30000),
        new TestCase("resources", "resources: capture faults restart the source three times, and the fourth ends the session with everything released", FaultsRestartThenEnd, 30000),
        new TestCase("resources", "resources: a failed restart after a capture fault ends the session and leaves no source behind", FailedRestart, 30000),
    };

    static async Task HostDisconnect(TestContext ctx)
    {
        await using var host = new TestPeer("res-disc-host");
        await using var viewer = new TestPeer("res-disc-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(audio: true));
        var s = watch.Session;
        var presenter = viewer.Media.LastPresenter!;
        var audioSink = viewer.Media.LastAudioSink!;
        await Check.Until(() => presenter.Submitted >= 3 && audioSink.Count >= 2, 8000, "video and audio are flowing");
        var source = host.Media.LastSource!;
        var audioSource = host.Media.AudioSources.Last();

        s.PointerAbsolute(0.5, 0.5);
        await Check.Until(() => host.Inputs.Sinks.Count >= 1, 5000, "an input sink was created");
        var sink = host.Inputs.Sinks[^1];
        s.Button(1, true);
        await Check.Until(() => sink.Snapshot().Any(c => c.Op == InputOp.Button && c.A == 1 && c.B == 1), 5000, "a button is held");
        s.SetPrivacy(true);
        await Check.Until(() => host.Privacy.Created == 1 && host.Privacy.LastOn, 5000, "privacy screen is on");

        host.Node.DisconnectViewer();
        await Check.Until(() => s.Phase == SessionPhase.Ended, 6000, "the viewer sees the session end");
        Check.True(s.EndReason != null && s.EndReason.Contains("断开"), "end reason explains the host disconnected: " + s.EndReason);
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host is back to listening");
        Check.True(source.IsDisposed, "video source disposed");
        Check.Equal(0, host.Media.ActiveSources, "no video source remains active");
        Check.True(audioSource.IsDisposed, "audio source disposed");
        Check.Equal(0, host.Media.ActiveAudioSources, "no audio source remains active");
        Check.True(sink.IsDisposed, "input sink disposed");
        Check.True(sink.Snapshot().Any(c => c.Op == InputOp.ReleaseAll), "the held button was released before the sink went away");
        Check.Equal(1, host.Privacy.Disposed, "privacy screen disposed");
        Check.True(host.Privacy.States().Length == 1 && !host.Privacy.States()[0], "privacy screen was switched off");
        long emitted = source.Emitted;
        await Task.Delay(200);
        Check.Equal(emitted, source.Emitted, "the old capture thread stopped producing frames");
        Check.False(presenter.IsDisposed, "the presenter is owned by the viewer handle and is alive until that handle is disposed");

        await watch.DisposeAsync();
        Check.True(presenter.IsDisposed, "presenter disposed with the viewer handle");
        Check.True(audioSink.IsDisposed, "audio sink disposed with the viewer handle");
        Check.Equal(SessionPhase.Ended, s.Phase, "session stays ended");
        ctx.Say($"source emitted {source.Emitted} frames before release; privacy created {host.Privacy.Created} disposed {host.Privacy.Disposed}");
    }

    static async Task VanishedExtend(TestContext ctx)
    {
        // Three seconds without any control traffic is treated as silence, but the usual ping gap is two seconds.
        await using var host = new TestPeer("res-ext-host", new Timings { Silence = TimeSpan.FromSeconds(3) });
        await using var viewer = new TestPeer("res-ext-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        var request = new StreamRequest(StreamMode.Extend, null, 640, 360, 30, 0, [VideoCodec.H264], true);
        await using var watch = await Flows.ConnectAsync(viewer, host, request);
        var s = watch.Session;
        var presenter = viewer.Media.LastPresenter!;
        var audioSink = viewer.Media.LastAudioSink!;
        await Check.Until(() => presenter.Submitted >= 3 && audioSink.Count >= 2, 8000, "extended display is mirroring frames and audio");
        Check.Equal(1, host.Displays.ActiveLeases, "one virtual display lease is active");
        Check.Equal(1, host.Displays.Created, "one virtual display was created");
        Check.True(host.Displays.GetDisplays().Any(d => d.Virtual), "the virtual display is listed while the session lives");
        var source = host.Media.LastSource!;
        var audioSource = host.Media.AudioSources.Last();
        s.PointerAbsolute(0.5, 0.5);
        await Check.Until(() => host.Inputs.Sinks.Count >= 1, 5000, "an input sink was created");
        var sink = host.Inputs.Sinks[^1];
        s.Button(1, true);
        await Check.Until(() => sink.Snapshot().Any(c => c.Op == InputOp.Button && c.B == 1), 5000, "a button is held");
        Check.True(host.Inputs.Sinks[^1].Target?.Virtual == true, "input targets the virtual display");

        // The viewer vanishes: its control connection is cut and its session object is gone without a goodbye.
        Flows.CutControlLink(s, "viewer vanished");
        await watch.DisposeAsync();
        await Check.Until(() => s.Phase == SessionPhase.Ended, 6000, "viewer side is ended");
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 12000, "the host notices the vanished viewer");
        await Check.Until(() => host.Displays.ActiveLeases == 0, 5000, "the virtual display lease is released");
        Check.Equal(1, host.Displays.Disposed, "the virtual display was disposed once");
        Check.False(host.Displays.GetDisplays().Any(d => d.Virtual), "the virtual display is gone from the list");
        Check.Equal(0, host.Displays.Errors.Length, "the display service raised no errors: " + string.Join("; ", host.Displays.Errors.Select(e => e.Message)));
        Check.True(source.IsDisposed, "video source disposed");
        Check.Equal(0, host.Media.ActiveSources, "no video source remains active");
        Check.True(audioSource.IsDisposed, "audio source disposed");
        Check.Equal(0, host.Media.ActiveAudioSources, "no audio source remains active");
        Check.True(sink.IsDisposed, "input sink disposed");
        Check.True(sink.Snapshot().Any(c => c.Op == InputOp.ReleaseAll), "the held button was released when the viewer vanished");
        Check.True(presenter.IsDisposed, "viewer presenter disposed with its handle");
        Check.True(audioSink.IsDisposed, "viewer audio sink disposed with its handle");
        Check.Equal(HostPhase.Listening, host.Node.Host.Phase, "host still serves the next viewer");
        ctx.Say($"lease created {host.Displays.Created}, disposed {host.Displays.Disposed}; source emitted {source.Emitted}");
    }

    static async Task StopAndDispose(TestContext ctx)
    {
        await using var host = new TestPeer("res-stop-host");
        await using var viewer = new TestPeer("res-stop-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(audio: true));
        var s = watch.Session;
        var presenter = viewer.Media.LastPresenter!;
        var audioSink = viewer.Media.LastAudioSink!;
        await Check.Until(() => presenter.Submitted >= 3 && audioSink.Count >= 2, 8000, "video and audio are flowing");
        var source = host.Media.LastSource!;
        var audioSource = host.Media.AudioSources.Last();
        s.PointerAbsolute(0.5, 0.5);
        await Check.Until(() => host.Inputs.Sinks.Count >= 1, 5000, "an input sink was created");
        var sink = host.Inputs.Sinks[^1];

        await host.Node.SetHostingAsync(false);
        await Check.Until(() => s.Phase == SessionPhase.Ended, 6000, "the viewer is told the host stopped");
        Check.True(s.EndReason != null && s.EndReason.Contains("关闭"), "end reason explains the host closed the connection: " + s.EndReason);
        Check.Equal(HostPhase.Off, host.Node.Host.Phase, "hosting is off");
        Check.True(source.IsDisposed, "video source disposed when hosting stops");
        Check.True(audioSource.IsDisposed, "audio source disposed when hosting stops");
        Check.Equal(0, host.Media.ActiveSources, "no active video source after stop");
        Check.Equal(0, host.Media.ActiveAudioSources, "no active audio source after stop");
        Check.True(sink.IsDisposed, "input sink disposed when hosting stops");
        Check.True(sink.Snapshot().Any(c => c.Op == InputOp.ReleaseAll), "held input released when hosting stops");
        await watch.DisposeAsync();
        Check.True(presenter.IsDisposed, "viewer presenter disposed");
        Check.True(audioSink.IsDisposed, "viewer audio sink disposed");

        // Hosting can be switched on again on the same node.
        await host.Node.SetHostingAsync(true);
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host is listening again");
        var s2 = viewer.Node.Connect(host.Endpoint, Flows.Request());
        await using var watch2 = new WatchedSession(s2);
        await Check.Until(() => s2.Phase == SessionPhase.Streaming, 10000, "an already trusted viewer reconnects: " + s2.EndReason);
        var presenter2 = viewer.Media.LastPresenter!;
        await Check.Until(() => presenter2.Submitted >= 3, 5000, "second session delivers frames");
        var source2 = host.Media.LastSource!;
        Check.False(source2.IsDisposed, "second source is alive");

        // Disposing the host node while the session is live must end it and release the source.
        await host.DisposeAsync();
        await Check.Until(() => s2.Phase == SessionPhase.Ended, 6000, "the viewer session ends when the host node is disposed");
        Check.Equal(HostPhase.Off, host.Node.Host.Phase, "disposed host reports Off");
        Check.True(source2.IsDisposed, "source disposed by node disposal");
        Check.Equal(0, host.Media.ActiveSources, "no active source after node disposal");
        await watch2.DisposeAsync();
        Check.True(presenter2.IsDisposed, "viewer presenter disposed for the second session");
        ctx.Say($"sources created {host.Media.Sources.Count}, all disposed; viewer went {watch.DescribePhases()} then {watch2.DescribePhases()}");
    }

    static async Task CaptureStartFailure(TestContext ctx)
    {
        await using var host = new TestPeer("res-start-host");
        await using var viewer = new TestPeer("res-start-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        await using (var warm = await Flows.ConnectAsync(viewer, host)) { }
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "listening after the warm-up session");
        int before = host.Media.Sources.Count;

        // The capture source exists and its Start() throws.
        host.Media.NextStartFailures = 1;
        host.Media.NextStartFailureMessage = "camera is busy";
        var bad = new WatchedSession(viewer.Node.Connect(host.Endpoint, Flows.Request()));
        await Check.Until(() => bad.Session.Phase == SessionPhase.Ended, 15000, "a source that fails to start ends the session");
        Check.True(bad.Session.EndReason != null && bad.Session.EndReason.Contains("采集"), "viewer learns the screen could not be captured: " + bad.Session.EndReason);
        Check.Equal(before + 1, host.Media.Sources.Count, "one source was created for the failed attempt");
        var failedSource = host.Media.LastSource!;
        Check.True(failedSource.IsDisposed, "the failed source was disposed");
        Check.Equal(0, host.Media.ActiveSources, "no active source remains after a failed start");
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host listens again after a capture start error");
        Check.True(host.Log.Lines.Any(l => l.Contains("camera is busy")), "the cause is in the host log: " + host.LogTail(12));
        await bad.DisposeAsync();
        Check.True(viewer.Media.LastPresenter!.IsDisposed, "presenter disposed after the failed start");

        // The media factory itself throws while creating a source.
        host.Media.CreateVideoError = new InvalidOperationException("no capture device");
        var bad2 = new WatchedSession(viewer.Node.Connect(host.Endpoint, Flows.Request()));
        await Check.Until(() => bad2.Session.Phase == SessionPhase.Ended, 15000, "a factory failure ends the session");
        Check.True(bad2.Session.EndReason != null && bad2.Session.EndReason.Contains("采集"), "viewer learns capture is unavailable: " + bad2.Session.EndReason);
        Check.Equal(before + 1, host.Media.Sources.Count, "no source object was created when the factory threw");
        Check.Equal(0, host.Media.ActiveSources, "no source object is left active");
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host listens again after the factory error");
        await bad2.DisposeAsync();
        host.Media.CreateVideoError = null;

        // The same host can serve a normal session afterwards because the viewer is already trusted.
        var good = new WatchedSession(viewer.Node.Connect(host.Endpoint, Flows.Request()));
        await using (good)
        {
            await Check.Until(() => good.Session.Phase == SessionPhase.Streaming, 10000, "a later session starts normally: " + good.Session.EndReason);
            await Check.Until(() => viewer.Media.LastPresenter!.Submitted >= 3, 6000, "the later session delivers frames");
            Check.Equal(1, host.Media.ActiveSources, "one healthy source serves the later session");
        }
        ctx.Say($"sources before {before}, after start failure {host.Media.Sources.Count}; first log failure: {(host.Log.Lines.FirstOrDefault(l => l.Contains("camera is busy")) ?? "(missing)").Trim()}");
    }

    static async Task FaultsRestartThenEnd(TestContext ctx)
    {
        await using var host = new TestPeer("res-fault-host");
        await using var viewer = new TestPeer("res-fault-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host);
        var s = watch.Session;
        var presenter = viewer.Media.LastPresenter!;
        await Check.Until(() => presenter.Submitted >= 3, 5000, "first frames are flowing");
        int sources = host.Media.Sources.Count;
        Check.Equal(1, sources, "one source at first");

        for (int round = 1; round <= 3; round++)
        {
            var current = host.Media.LastSource!;
            long framesBefore = presenter.Submitted;
            current.RaiseFault(new InvalidOperationException("capture device lost #" + round));
            await Check.Until(() => host.Media.Sources.Count == sources + round, 5000, "source is replaced after fault " + round);
            await Check.Until(() => host.Media.LastSource!.IsStarted && presenter.Submitted >= framesBefore + 2, 6000, "the new source delivers frames after fault " + round);
            Check.True(current.IsDisposed, "faulted source disposed in round " + round);
            Check.Equal(1, host.Media.ActiveSources, "exactly one source remains after round " + round);
            Check.Equal(SessionPhase.Streaming, s.Phase, "session survives fault " + round);
        }
        Check.Equal(0L, presenter.MissingReference, "no frame after a restart lacked its reference");

        var lastSource = host.Media.LastSource!;
        long deliveredBeforeEnd = presenter.Submitted;
        lastSource.RaiseFault(new InvalidOperationException("capture device keeps failing"));
        await Check.Until(() => s.Phase == SessionPhase.Ended, 8000, "the fourth fault ends the session");
        Check.True(s.EndReason != null && (s.EndReason.Contains("反复中断") || s.EndReason.Contains("采集")), "reason: " + s.EndReason);
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host listens again after giving up on capture");
        Check.True(lastSource.IsDisposed, "the last source is disposed when the session ends");
        Check.Equal(0, host.Media.ActiveSources, "no active source remains");
        Check.Equal(0L, presenter.MissingReference, "every delivered frame had its reference across all restarts");
        Check.True(presenter.Submitted >= deliveredBeforeEnd, "frames delivered before the end stay delivered");
        await watch.DisposeAsync();
        Check.True(presenter.IsDisposed, "presenter disposed with the viewer handle");
        ctx.Say($"sources created {host.Media.Sources.Count}, frames delivered {presenter.Submitted}, missing refs {presenter.MissingReference}");
    }

    static async Task FailedRestart(TestContext ctx)
    {
        await using var host = new TestPeer("res-replace-host");
        await using var viewer = new TestPeer("res-replace-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host);
        var s = watch.Session;
        var presenter = viewer.Media.LastPresenter!;
        await Check.Until(() => presenter.Submitted >= 3, 5000, "first frames are flowing");
        var firstSource = host.Media.LastSource!;
        host.Media.CreateVideoError = new InvalidOperationException("capture card pulled out");
        firstSource.RaiseFault(new InvalidOperationException("device lost permanently"));
        await Check.Until(() => s.Phase == SessionPhase.Ended, 8000, "a failed restart ends the session");
        Check.True(s.EndReason != null && s.EndReason.Contains("采集"), "reason mentions capture: " + s.EndReason);
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host listens again after the failed restart");
        Check.True(firstSource.IsDisposed, "the faulted source was disposed");
        Check.Equal(0, host.Media.ActiveSources, "no active source remains");
        Check.Equal(1, host.Media.Sources.Count, "the replacement source was never created");
        await watch.DisposeAsync();
        Check.True(presenter.IsDisposed, "presenter disposed with the viewer handle");

        // Once the factory works again the same host serves a fresh session.
        host.Media.CreateVideoError = null;
        var again = new WatchedSession(viewer.Node.Connect(host.Endpoint, Flows.Request()));
        await using (again)
        {
            await Check.Until(() => again.Session.Phase == SessionPhase.Streaming, 10000, "the host recovers after the media factory stops throwing: " + again.Session.EndReason);
            await Check.Until(() => viewer.Media.LastPresenter!.Submitted >= 3, 6000, "the recovered session delivers frames");
            Check.Equal(1, host.Media.ActiveSources, "one healthy source after recovery");
        }
        ctx.Say($"first session delivered {presenter.Submitted} frames before the failed restart; a fresh session worked afterwards");
    }
}
