using Lumio.Core;

namespace Lumio.Tests;

/// <summary>The host's Allow* switches and shared-audio switch must hold against a live, trusted viewer.</summary>
internal static class SettingsTests
{
    public static IEnumerable<TestCase> Cases => new[]
    {
        new TestCase("settings", "settings: control switch disables input and privacy at once and re-enables them", ControlSwitch, 30000),
        new TestCase("settings", "settings: clipboard and audio switches are enforced on the host in a live session", ClipboardAudio, 30000),
        new TestCase("settings", "settings: power actions and files are refused until the host allows them", PowerFiles, 30000),
        new TestCase("settings", "settings: HostAtStart off keeps the host offline until hosting is switched on", HostAtStartOff, 30000),
    };

    static async Task ControlSwitch(TestContext ctx)
    {
        await using var host = new TestPeer("ctl-host");
        await using var viewer = new TestPeer("ctl-viewer");
        host.Node.Settings.AllowControl = false;
        host.Node.SaveSettings();
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host);
        var s = watch.Session;
        Check.False(s.Caps.Input, "input is not advertised while control is off");
        Check.False(s.Caps.Touch, "touch is not advertised while control is off");
        Check.False(s.Caps.Pad, "pad is not advertised while control is off");
        Check.False(s.Caps.Privacy, "privacy is not advertised while control is off");
        Check.True(s.Caps.Clipboard, "other permissions remain on");
        Check.True(s.Caps.Files, "files remain allowed");
        Check.True(s.Caps.Power, "power remains allowed");

        s.PointerAbsolute(0.5, 0.5);
        s.Button(1, true);
        s.Key(0x41, 0x1E, true);
        await Task.Delay(250);
        Check.Equal(0, host.Inputs.Sinks.Count, "no input sink is created while control is not allowed");
        Check.Equal(1, host.Media.ActiveSources, "the video stream itself is running");

        s.SetPrivacy(true);
        await Check.Until(() => watch.Notices().Any(n => n.Contains("隐私")), 3000, "the viewer is told that privacy is not supported");
        Check.Equal(0, host.Privacy.Created, "privacy screen is not created while control is off");

        host.Node.Settings.AllowControl = true;
        host.Node.SaveSettings();
        await Check.Until(() => s.Caps.Input && s.Caps.Touch && s.Caps.Pad && s.Caps.Privacy, 5000, "capabilities follow the host setting");
        await Task.Delay(60);
        s.PointerAbsolute(0.25, 0.75);
        s.Button(1, true);
        s.Key(0x42, 0x30, true);
        await Check.Until(() => host.Inputs.Sinks.Count >= 1 && host.Inputs.Sinks[^1].Snapshot().Any(c => c.Op == InputOp.Key && c.A == 0x42), 5000, "input reaches the sink after enabling control");
        var sink = host.Inputs.Sinks[^1];
        Check.True(host.Inputs.Events().Any(c => c.Op == InputOp.Button && c.A == 1 && c.B == 1), "button accepted after enabling control");
        Check.True(host.Inputs.Events().Any(c => c.Op == InputOp.PointerAbsolute && Math.Abs(c.U - 16384 / 65535.0) < 1e-6), "pointer accepted after enabling control");
        Check.False(sink.Snapshot().Any(c => c.Op == InputOp.ReleaseAll), "nothing was released before the switch was withdrawn");

        s.SetPrivacy(true);
        await Check.Until(() => host.Privacy.Created == 1 && host.Privacy.States().SequenceEqual([true]), 4000, "privacy screen is on");

        host.Node.Settings.AllowControl = false;
        host.Node.SaveSettings();
        await Check.Until(() => host.Privacy.States().Length == 1 && !host.Privacy.States()[0], 4000, "privacy screen is switched off when control is withdrawn");
        await Check.Until(() => sink.Snapshot().Any(c => c.Op == InputOp.ReleaseAll), 4000, "held input is released when control is withdrawn");
        await Check.Until(() => !s.Caps.Input && !s.Caps.Privacy, 4000, "the viewer sees the capabilities change");
        int count = sink.Snapshot().Length;
        s.PointerAbsolute(0.9, 0.1);
        s.Button(1, false);
        s.Key(0x42, 0x30, false);
        await Task.Delay(300);
        Check.Equal(count, sink.Snapshot().Length, "no further input reaches the sink after control is withdrawn");
        Check.Equal(SessionPhase.Streaming, s.Phase, "video keeps streaming");
        ctx.Say($"privacy screens created {host.Privacy.Created}, disposed {host.Privacy.Disposed}");
    }

    static async Task ClipboardAudio(TestContext ctx)
    {
        await using var host = new TestPeer("clip-host");
        await using var viewer = new TestPeer("clip-viewer");
        host.Node.Settings.AllowClipboard = false;
        host.Node.Settings.ShareAudio = false;
        host.Node.SaveSettings();
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host, Flows.Request(audio: true));
        var s = watch.Session;
        Check.False(s.Caps.Clipboard, "clipboard is not advertised while off");
        Check.False(s.Caps.Audio, "audio is not advertised while off");

        viewer.Clipboard.RaiseText("viewer text while off");
        host.Clipboard.RaiseText("host text while off");
        await Task.Delay(300);
        Check.Equal(0, host.Clipboard.Texts.Length, "no text reaches the host while clipboard is off");
        Check.Equal(0, viewer.Clipboard.Texts.Length, "no text reaches the viewer while clipboard is off");
        Check.Equal(0, host.Media.AudioSources.Count, "no audio source while ShareAudio is off");
        Check.Equal(0, viewer.Media.LastAudioSink!.Count, "no audio packets while ShareAudio is off");

        host.Node.Settings.AllowClipboard = true;
        host.Node.Settings.ShareAudio = true;
        host.Node.SaveSettings();
        await Check.Until(() => s.Caps.Clipboard && s.Caps.Audio, 5000, "capabilities follow the host settings");
        await Check.Until(() => viewer.Media.LastAudioSink!.Count >= 8, 5000, "audio packets arrive after ShareAudio is switched on");
        Check.Equal(1, host.Media.ActiveAudioSources, "one audio source is active");
        int before = viewer.Media.LastAudioSink!.Count;
        var stats = await WaitStats(watch);
        Check.True(stats.Mbps > 0, "viewer reports throughput");

        viewer.Clipboard.RaiseText("from viewer");
        await Check.Until(() => host.Clipboard.Texts.Contains("from viewer"), 3000, "viewer text reaches the host after enabling");
        host.Clipboard.RaiseText("from host");
        await Check.Until(() => viewer.Clipboard.Texts.Contains("from host"), 3000, "host text reaches the viewer after enabling");

        host.Node.Settings.ShareAudio = false;
        host.Node.SaveSettings();
        await Check.Until(() => host.Media.ActiveAudioSources == 0 && !s.Caps.Audio, 5000, "audio stops when ShareAudio is switched off");
        await Task.Delay(150);
        int quiet = viewer.Media.LastAudioSink!.Count;
        await Task.Delay(250);
        Check.Equal(quiet, viewer.Media.LastAudioSink!.Count, "no audio packets after ShareAudio is switched off");
        Check.True(quiet >= before, "audio had flowed before it was stopped");
        Check.Equal(SessionPhase.Streaming, s.Phase, "video keeps streaming");

        host.Node.Settings.AllowClipboard = false;
        host.Node.SaveSettings();
        await Check.Until(() => !s.Caps.Clipboard, 4000, "clipboard capability withdrawn");
        viewer.Clipboard.Clear();
        host.Clipboard.Clear();
        viewer.Clipboard.RaiseText("viewer after off");
        host.Clipboard.RaiseText("host after off");
        await Task.Delay(300);
        Check.Equal(0, host.Clipboard.Texts.Length, "no text reaches the host after clipboard is off");
        Check.Equal(0, viewer.Clipboard.Texts.Length, "no text reaches the viewer after clipboard is off");
        ctx.Say($"audio packets before stop {quiet}, started at {before}");
    }

    static async Task<SessionStats> WaitStats(WatchedSession watch)
    {
        SessionStats? found = null;
        await Check.Until(() => (found = watch.Stats().LastOrDefault(s => s.Mbps > 0)) != null, 4000, "a statistics tick with throughput");
        return found!;
    }

    static async Task PowerFiles(TestContext ctx)
    {
        await using var host = new TestPeer("pf-host");
        await using var viewer = new TestPeer("pf-viewer");
        host.Node.Settings.AllowPower = false;
        host.Node.Settings.AllowFiles = false;
        host.Node.SaveSettings();
        await host.StartAsync();
        await viewer.StartAsync();
        await using var watch = await Flows.ConnectAsync(viewer, host);
        var s = watch.Session;
        Check.False(s.Caps.Power, "power is not advertised while off");
        Check.False(s.Caps.Files, "files are not advertised while off");

        s.Power("lock");
        await Check.Until(() => watch.Notices().Any(n => n.Contains("电源")), 3000, "the viewer is told the host does not allow power actions");
        await Task.Delay(150);
        Check.Equal(0, host.Power.Count, "no power action runs while off");

        string file = Path.Combine(TestPaths.Dir("pf-src"), "note.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "please refuse me");
        Exception? refused = null;
        try { await viewer.Node.SendFilesAsync(host.Node.DeviceId, [file], CancellationToken.None); }
        catch (Exception e) { refused = e; }
        Check.True(refused is InvalidOperationException, "sending fails with a clear error while files are off: " + refused);
        Check.True(refused!.Message.Contains("文件"), "the error names the file permission: " + refused.Message);
        Check.Equal(0, host.Clipboard.Texts.Length, "no side effects");
        Check.Equal(0, host.Inputs.Sinks.Count, "no input was involved");

        host.Node.Settings.AllowPower = true;
        host.Node.Settings.AllowFiles = true;
        host.Node.SaveSettings();
        await Check.Until(() => s.Caps.Power && s.Caps.Files, 5000, "capabilities follow the host settings");

        string[] actions = ["lock", "sleep", "restart", "shutdown", "taskManager", "desktop"];
        foreach (var action in actions)
        {
            s.Power(action);
            await Task.Delay(560); // the host rate-limits power actions to one per 500 ms
        }
        await Check.Until(() => host.Power.Count == actions.Length, 5000, "every allowed power action runs: " + string.Join(",", host.Power.Calls));
        Check.Equal(string.Join(",", actions), string.Join(",", host.Power.Calls), "power actions arrive in order");

        int seen = viewer.Progress.Length;
        await viewer.Node.SendFilesAsync(host.Node.DeviceId, [file], CancellationToken.None);
        await Check.Until(() => viewer.Progress.Skip(seen).Any(p => p.Finished && !p.Incoming), 15000, "the second file send reports its own finished progress");
        var done = viewer.Progress.Skip(seen).Last(p => p.Finished && !p.Incoming);
        Check.True(done.Error == null, "file send finished without error: " + done.Error);
        Check.Equal("note.txt", done.Name, "progress belongs to the new attempt");
        var landed = await host.WaitProgressAsync(p => p.Incoming && p.Finished && p.Name == "note.txt", 5000);
        Check.True(landed.Error == null && landed.Path != null && File.Exists(landed.Path), "the host received the file once power and files were allowed");
        Check.Equal("please refuse me", File.ReadAllText(landed.Path!), "received file content");
    }

    static async Task HostAtStartOff(TestContext ctx)
    {
        await using var host = new TestPeer("lazy-host");
        await using var viewer = new TestPeer("lazy-viewer");
        host.Node.Settings.HostAtStart = false;
        await host.StartAsync();
        await viewer.StartAsync();
        await Task.Delay(250);
        Check.Equal(HostPhase.Off, host.Node.Host.Phase, "the host does not listen when HostAtStart is off");
        Check.Equal(0, host.Node.ControlPort, "no control port is advertised while hosting is off");
        Check.Equal(HostPhase.Off, host.Node.Host.Phase, "still off until asked");

        await host.Node.SetHostingAsync(true);
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening && host.Node.ControlPort > 0, 5000, "hosting can be switched on explicitly");
        await using var watch = await Flows.ConnectAsync(viewer, host);
        Check.Equal(SessionPhase.Streaming, watch.Session.Phase, "a viewer can pair and stream with the explicitly started host");
        await watch.DisposeAsync();
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host still serves after the session");
    }
}
