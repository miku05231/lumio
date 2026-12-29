using System.Diagnostics;
using System.Runtime.InteropServices;
using Lumio.App.Services;
using Lumio.App.Session;
using Lumio.Core;
using Microsoft.UI.Xaml;
#if REAL_CORE
using System.Net;
using Lumio.Media;
#endif

namespace Lumio.App;

/// <summary>Real-core trials driven from inside the detached app against a Lumio.Link host on loopback.</summary>
internal sealed partial class Checks
{
    private void DumpReal(string tag, SessionController controller)
    {
        var f = controller.Session?.Format;
        var st = controller.Stats;
        Line($"real {tag}: phase={controller.Phase} format={(f == null ? "-" : $"{f.Codec} {f.Width}x{f.Height}@{f.Fps} {f.BitrateKbps}kbps")} " +
             $"stats fps={st?.Fps:0.0} Mbps={st?.Mbps:0.0} rtt={st?.RttMs:0.0}ms decoder={st?.DecoderName ?? "-"}");
    }

    private async Task<bool> LiveAfterRestartAsync(SessionView view, int timeoutMs = 15000)
    {
        var c = view.Controller;
        bool stream = await Eventually(() => c.Phase == SessionPhase.Streaming, timeoutMs);
        bool format = stream && await Eventually(() => c.Session?.Format is { Width: > 0, Height: > 0 }, 6000);
        bool sample = format && await Eventually(() => c.Stats != null, 6000);
        return stream && format && sample;
    }

    private async Task RealSessionsAsync()
    {
        string target = _options.Connect ?? "127.0.0.1";
        await RealShowAsync("session");
        _hub.Settings.Resolution = "native";
        _hub.Settings.Fps = 60;
        _hub.Settings.BitrateKbps = 0;
        _hub.Settings.Codec = "auto";
        _hub.Settings.Scale = "fit";
        _hub.SaveSettings();
        await Task.Delay(200);

        var clock = Stopwatch.StartNew();
        _main.Connect(target, StreamMode.Mirror, null);
        var view = _main.Session;
        if (view == null) { Line("real session: no session view was created", true); return; }
        view.KeepSize = true;
        bool streaming = await Eventually(() => view.Controller.Phase == SessionPhase.Streaming, 12000);
        bool frame = streaming && await Eventually(() => view.Surface.Visibility == Visibility.Visible, 6000);
        bool sample = frame && await Eventually(() => view.Controller.Stats != null, 5000);
        long connectMs = clock.ElapsedMilliseconds;
        Ok(streaming && frame && sample, $"real session connected to {target} in {connectMs} ms (phase={view.Controller.Phase} reason={view.Controller.EndReason})");
        if (!streaming || !frame || !sample)
        {
            await CloseRealAsync(view);
            return;
        }
        var c = view.Controller;
        var s = c.Session!;
        DumpReal("baseline", c);
        var displays = s.Displays;
        Line($"real displays offered by host: {displays.Count}: {string.Join("; ", displays.Select(d => $"{d.Id} {d.Name} {d.Width}x{d.Height}@{d.Hz} primary={d.Primary}"))}");
        Ok(displays.Count > 0, "host advertised at least one display");

        // ----- fps
        var sw = Stopwatch.StartNew();
        _hub.Settings.Fps = 30;
        _hub.SaveSettings();
        c.Session?.SetFps(30);
        // The host's Status.Format lags behind SetFps, but its own output and our decoded sample both change.
        bool fps30 = await Eventually(() => c.Stats is { Fps: > 15 and < 45 }, 7000);
        DumpReal("quality fps 30", c);
        await Task.Delay(1200);
        DumpReal("quality fps 30 steady", c);
        Ok(fps30, $"fps 30 reaches the stream and the measured sample ({sw.ElapsedMilliseconds} ms)");
        _hub.Settings.Fps = 60;
        _hub.SaveSettings();
        c.Session?.SetFps(60);
        bool fps60 = await Eventually(() => c.Stats is { Fps: > 45 }, 7000);
        DumpReal("quality fps 60 restored", c);
        Ok(fps60, "fps 60 restored");

        // ----- bitrate
        sw.Restart();
        _hub.Settings.BitrateKbps = 4000;
        _hub.SaveSettings();
        c.Session?.SetBitrate(4000);
        bool low = await Eventually(() => c.Session?.Format is { BitrateKbps: > 0 and <= 8000 } && c.Stats is { Mbps: < 10 }, 10000);
        DumpReal("quality bitrate 4000", c);
        await Task.Delay(1200);
        DumpReal("quality bitrate 4000 steady", c);
        Ok(low, $"bitrate 4 Mbps reaches the encoder and the measured rate falls ({sw.ElapsedMilliseconds} ms)");
        _hub.Settings.BitrateKbps = 0;
        _hub.SaveSettings();
        c.Session?.SetBitrate(0);
        // At 30 fps the automatic target reported by the host is 7741 kbps; after the fps switch back it climbs from there.
        bool high = await Eventually(() => c.Session?.Format is { BitrateKbps: >= 7000 } && c.Stats is { Mbps: > 6 }, 10000);
        DumpReal("quality bitrate auto restored", c);
        Ok(high, "automatic bitrate restored");

        // ----- scale (local presenter only)
        foreach (var (value, mode) in new[] { ("fill", ScaleMode.Fill), ("actual", ScaleMode.Actual), ("fit", ScaleMode.Fit) })
        {
            _hub.Settings.Scale = value;
            _hub.SaveSettings();
            view.ApplyScale();
            await Task.Delay(350);
            var applied = c.Session?.Presenter.Scale;
            DumpReal($"quality scale {value}", c);
            Ok(applied == mode, $"scale {value} reaches the real presenter ({applied})");
        }

        // ----- resolution (new stream)
        sw.Restart();
        _hub.Settings.Resolution = "1280x720";
        _hub.SaveSettings();
        await c.RestartAsync(view.MonitorSize());
        bool small = await LiveAfterRestartAsync(view) && await Eventually(() => c.Session?.Format is { Width: 1280, Height: 720 }, 3000);
        DumpReal("quality resolution 1280x720", c);
        await Task.Delay(1400);
        DumpReal("quality resolution 1280x720 steady", c);
        Ok(small, $"resolution 1280x720 reaches the host stream ({sw.ElapsedMilliseconds} ms)");
        sw.Restart();
        _hub.Settings.Resolution = "native";
        _hub.SaveSettings();
        await c.RestartAsync(view.MonitorSize());
        bool native = await LiveAfterRestartAsync(view) && await Eventually(() => c.Session?.Format is { Width: >= 1920, Height: >= 1080 }, 3000);
        DumpReal("quality resolution native restored", c);
        Ok(native, $"native resolution restored ({sw.ElapsedMilliseconds} ms)");

        // ----- codec (new stream)
        sw.Restart();
        _hub.Settings.Codec = "h264";
        _hub.SaveSettings();
        await c.RestartAsync(view.MonitorSize());
        bool h264 = await LiveAfterRestartAsync(view) && await Eventually(() => c.Session?.Format?.Codec == VideoCodec.H264, 3000);
        DumpReal("quality codec h264", c);
        await Task.Delay(1400);
        DumpReal("quality codec h264 steady", c);
        Ok(h264, $"codec H.264 reaches the host stream ({sw.ElapsedMilliseconds} ms)");
        _hub.Settings.Codec = "auto";
        _hub.SaveSettings();
        await c.RestartAsync(view.MonitorSize());
        bool auto = await LiveAfterRestartAsync(view);
        DumpReal("quality codec auto restored", c);
        Ok(auto, "automatic codec restored");

        // ----- display switch
        displays = c.Session?.Displays ?? [];
        if (displays.Count < 2)
        {
            Line($"real display switch: skipped — the host offers only one display ({string.Join("; ", displays.Select(d => $"{d.Name} {d.Width}x{d.Height}"))})");
        }
        else
        {
            var from = displays.FirstOrDefault(d => d.Id == c.DisplayId) ?? displays[0];
            var alt = displays.FirstOrDefault(d => d.Id != from.Id);
            if (alt == null) Line("real display switch: no alternate display id", true);
            else
            {
                sw.Restart();
                c.SelectDisplay(alt.Id);
                bool moved = await Eventually(() => c.Session?.Format is { } f && f.Width == alt.Width && f.Height == alt.Height, 7000);
                DumpReal($"display switched to {alt.Id} {alt.Name}", c);
                await Task.Delay(1300);
                DumpReal($"display {alt.Id} steady", c);
                Ok(moved, $"display switch {from.Name} -> {alt.Name} reaches the host stream ({sw.ElapsedMilliseconds} ms)");
                c.SelectDisplay(from.Id);
                bool back = await Eventually(() => c.Session?.Format is { } f && f.Width == from.Width && f.Height == from.Height, 7000);
                DumpReal($"display restored to {from.Id}", c);
                Ok(back, "display switch back reaches the host stream");
            }
        }

        // ----- mute (own speakers silent while remote picture and sound keep arriving)
        c.SetMuted(true);
        bool muted = await Eventually(() => c.Muted && c.Session!.Audio.Muted, 1000);
        var statsBeforeMute = c.Stats;
        await Task.Delay(1300);
        bool sound = c.Phase == SessionPhase.Streaming && c.Stats != null && c.Stats.Fps > 10;
        DumpReal("mute on (stream continues)", c);
        Ok(muted && sound, "mute silences local playback while frames keep arriving");
        c.SetMuted(false);
        bool loud = await Eventually(() => !c.Muted && !c.Session!.Audio.Muted, 1000);
        DumpReal("mute off", c);
        Ok(loud, "mute off restores local playback");

        // ----- snapshot through the session menu handler
        string shotDir = Environment.GetEnvironmentVariable("LUMIO_SNAPSHOT_DIR") is { Length: > 0 } sd ? sd : System.IO.Path.Combine(_hub.Store.Folder, "shots");
        Directory.CreateDirectory(shotDir);
        var oldShots = Directory.GetFiles(shotDir, "*.png").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var format = c.Session?.Format;
        view.TakeSnapshot();
        string? shot = null;
        await Eventually(() =>
        {
            shot = Directory.GetFiles(shotDir, "*.png").FirstOrDefault(p => !oldShots.Contains(p) && new FileInfo(p).Length > 8);
            return shot != null;
        }, 5000);
        if (shot == null) Line("real snapshot: no new picture file was written", true);
        else
        {
            var png = await File.ReadAllBytesAsync(shot);
            int w = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
            int h = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
            bool valid = png.Length > 24 && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47 && w > 0 && h > 0;
            Line($"real snapshot: {shot} {png.Length} bytes {w}x{h} (stream {format?.Width}x{format?.Height})");
            Ok(valid && format != null && w == format.Width && h == format.Height, "snapshot is a PNG of the current real picture");
        }

        // ----- fullscreen and back
        sw.Restart();
        view.SetFullScreen(true);
        bool full = await Eventually(() => view.Chrome.FullScreen, 3000);
        await Task.Delay(900);
        DumpReal("fullscreen on", c);
        Ok(full && c.Phase == SessionPhase.Streaming, $"fullscreen turned on while streaming ({sw.ElapsedMilliseconds} ms)");
        view.SetFullScreen(false);
        bool restored = await Eventually(() => !view.Chrome.FullScreen, 3000);
        await Task.Delay(900);
        DumpReal("fullscreen back", c);
        Ok(restored && c.Phase == SessionPhase.Streaming, "fullscreen back to the window while streaming");

        // ----- 10 s host pause (only the Link process launched by our own test command)
        if (!int.TryParse(Environment.GetEnvironmentVariable("LUMIO_REAL_HOST_PID"), out int hostPid))
        {
            Line("real host pause: LUMIO_REAL_HOST_PID is not set", true);
        }
        else
        {
            using var host = Process.GetProcessById(hostPid);
            bool isLink = host.ProcessName.Equals("Lumio.Link", StringComparison.OrdinalIgnoreCase);
            Ok(isLink, $"host pause targets our own Lumio.Link process pid={hostPid}");
            if (isLink)
            {
                nint h = OpenProcess(0x0800, false, hostPid);
                if (h == 0) Line($"real host pause: OpenProcess failed ({Marshal.GetLastWin32Error()})", true);
                else
                {
                    var seen = new HashSet<SessionPhase>();
                    var pause = Stopwatch.StartNew();
                    int suspended = NtSuspendProcess(h);
                    try
                    {
                        while (pause.ElapsedMilliseconds < 10000)
                        {
                            seen.Add(c.Phase);
                            await Task.Delay(150);
                        }
                        seen.Add(c.Phase);
                    }
                    finally
                    {
                        int resumed = NtResumeProcess(h);
                        CloseHandle(h);
                        Line($"real host pause: suspended={suspended == 0} resumed={resumed == 0} for {pause.ElapsedMilliseconds} ms; phases while paused: {string.Join(", ", seen)}");
                    }
                    var before = c.Stats;
                    bool liveAgain = await Eventually(() => c.Phase == SessionPhase.Streaming && c.Stats != null && !ReferenceEquals(c.Stats, before) && c.Stats.Fps > 10, 30000);
                    DumpReal("after host resume", c);
                    Ok(liveAgain, "real session shows fresh stats after the host was resumed");
                    if (c.Phase != SessionPhase.Streaming) { Line($"real host pause left the session {c.Phase}: {c.EndReason}", true); }
                }
            }
        }

        // ----- two real sessions at once: the main window keeps its host, a second Link host opens in its own window.
        // (Core's host treats a second connection with the same device fingerprint as a reconnect, so one host cannot be used twice.)
        string? secondTarget = Environment.GetEnvironmentVariable("LUMIO_REAL_TARGET2");
        if (string.IsNullOrEmpty(secondTarget))
            Line("real two sessions: LUMIO_REAL_TARGET2 is not set", true);
        else if (c.Phase != SessionPhase.Streaming)
            Line("real two sessions: skipped because the first session is no longer streaming", true);
        else
        {
            _main.Connect(secondTarget, StreamMode.Mirror, null);
            SessionController? second = null;
            await Eventually(() => (second = _hub.Sessions.FirstOrDefault(x => !ReferenceEquals(x, c))) != null, 3000);
            if (second == null) Line("real two sessions: no second controller was created", true);
            else
            {
                var sview = SessionWindow.Find(second)?.Content as SessionView;
                bool sstream = await Eventually(() => second.Phase == SessionPhase.Streaming, 15000);
                bool sframe = sstream && await Eventually(() => sview != null && sview.Surface.Visibility == Visibility.Visible && second.Stats != null, 8000);
                DumpReal($"second session to {secondTarget} in its own window", second);
                DumpReal("main session while the second is open", c);
                Ok(sstream && sframe, $"second real session shows pictures in its own window while the first is open (second={second.Phase} reason={second.EndReason})");
                Ok(c.Phase == SessionPhase.Streaming && c.Stats?.Fps > 10, "first session keeps Streaming while the second host is open");
                await Task.Delay(1500);
                DumpReal("second session steady", second);
                DumpReal("main session steady with two hosts", c);
                sview?.RequestClose();
                bool sgone = await Eventually(() => !_hub.Sessions.Contains(second), 7000);
                if (sgone) await Task.WhenAny(_main.Closing, Task.Delay(7000));
                Ok(sgone, "second session closed");
                await Task.Delay(900);
                DumpReal("main session after the second closed", c);
                Ok(c.Phase == SessionPhase.Streaming && c.Stats?.Fps > 10, "main session keeps streaming after the second closed");
            }
        }

        bool closed = await CloseRealAsync(view);
        Ok(closed, "main real session closed and returned to the devices page");

        // ----- close while still connecting, then prove the app still connects afterwards
        _main.Connect(target, StreamMode.Mirror, null);
        var quick = _main.Session;
        if (quick == null) Line("real close while connecting: no session view appeared", true);
        else
        {
            var phaseAtClose = quick.Controller.Phase;
            quick.RequestClose();
            bool gone = await Eventually(() => _main.Session == null, 7000);
            if (gone) await Task.WhenAny(_main.Closing, Task.Delay(7000));
            Ok(phaseAtClose != SessionPhase.Streaming && gone && _main.Closing.IsCompleted, $"window closed while {phaseAtClose}: returned to devices and settled");
        }
        var again = await OpenRealAsync(target);
        Ok(again != null, "a fresh real session after closing while connecting shows pictures");
        if (again != null)
        {
            await Task.Delay(900);
            DumpReal("after close-while-connecting", again.Controller);
            await CloseRealAsync(again);
        }
    }

#if REAL_CORE
    private async Task RealMuteHostAsync()
    {
        await RealShowAsync("mute-host");
        var fake = CountingSpeakerMute.Current;
        Ok(fake != null, "the counting speaker probe was installed through LUMIO_TEST_SPEAKER=fake");
        if (fake == null) return;
        Ok(!fake.On && fake.OnCount == 0 && fake.OffCount == 0, "speaker probe starts unmuted with zero transitions");
        await _hub.Node.SetHostingAsync(true);
        bool listening = await Eventually(() => _hub.Node.Host.Phase == HostPhase.Listening, 5000);
        Ok(listening, $"this app hosts for the local test viewer (phase={_hub.Node.Host.Phase})");
        if (!listening) return;

        // The app node refuses to connect to itself. A second real node with its own identity and data folder is the viewer.
        string viewerFolder = System.IO.Path.Combine(_hub.Store.Folder, "mute-test-viewer");
        if (Directory.Exists(viewerFolder)) Directory.Delete(viewerFolder, true);
        void AutoAllow(PairingRequest r) => r.Answer.TrySetResult(true);
        _hub.PairingRequested += AutoAllow;
        using var viewerDisplays = new DisplayService();
        await using var viewerNode = new LumioNode(new LumioNodeOptions(viewerFolder, new LumioMediaFactory(), viewerDisplays, () => new InputSink())
        {
            Power = new NoPowerActions(),
            ListenAddress = IPAddress.Loopback,
            DiscoveryPort = 0,
            ControlPort = 0,
            MediaPort = 0,
        });
        viewerNode.Settings.HostAtStart = false;
        viewerNode.Settings.AllowControl = false;
        viewerNode.Settings.AllowPower = false;
        viewerNode.Settings.AllowClipboard = false;
        viewerNode.Settings.AllowFiles = false;
        IViewerSession? viewer = null;
        try
        {
            await viewerNode.StartAsync();
            // The host may have taken a free port when the default one was occupied; the node reports the one it really holds.
            int port = ((LumioNode)_hub.Node).ControlPort;
            Line($"real mute-host: this app's host listens on port {port}");
            var session = viewerNode.Connect($"127.0.0.1:{port}", new StreamRequest(StreamMode.Mirror, null, 1280, 720, 60, 0, [VideoCodec.Hevc, VideoCodec.H264], true));
            viewer = session;
            var extras = session as IViewerSessionExtras;
            Ok(extras != null, "the local viewer supports the session extras");
            if (extras == null) return;
            session.Presenter.Resize(1280, 720, 1, 1);
            bool streaming = await Eventually(() => session.Phase == SessionPhase.Streaming, 15000);
            Line($"real mute-host viewer: phase={session.Phase} reason={session.EndReason} controls={extras.IsWatching == false} viewers={extras.ViewerCount}");
            Ok(streaming, "a local real viewer node with its own identity connected to this app's own host");
            if (!streaming) return;
            bool active = await Eventually(() => _hub.Node.Host.Phase == HostPhase.Active, 3000);
            Ok(active, $"host status became Active for {_hub.Node.Host.ViewerName}");

            extras.SetMuteHost(true);
            bool on = await Eventually(() => fake.On, 3000);
            Ok(on && fake.OnCount == 1, $"被控端静音 reaches ISpeakerMute.On=true (OnCount={fake.OnCount})");
            var sw = Stopwatch.StartNew();
            extras.SetMuteHost(true);
            await Task.Delay(350);
            Ok(fake.On && fake.OnCount == 1, "a repeated SetMuteHost(true) does not enter On twice");
            Line($"real mute-host: fake counter held On for {sw.ElapsedMilliseconds} ms; no real audio endpoint was used");
            extras.SetMuteHost(false);
            bool off = await Eventually(() => !fake.On, 3000);
            Ok(off && fake.OffCount == 1, $"SetMuteHost(false) reaches ISpeakerMute.On=false (OffCount={fake.OffCount})");
            extras.SetMuteHost(true);
            bool again = await Eventually(() => fake.On, 3000);
            await session.DisposeAsync();
            viewer = null;
            bool released = await Eventually(() => !fake.On, 3000);
            Ok(again && released && fake.OnCount == 2 && fake.OffCount == 2, $"ending the session releases mute-host (OnCount={fake.OnCount}, OffCount={fake.OffCount})");
        }
        catch (Exception e) { Line("real mute-host: " + e, true); }
        finally
        {
            _hub.PairingRequested -= AutoAllow;
            if (viewer != null) { try { await viewer.DisposeAsync(); } catch (Exception e) { Log.Warn("mute-host viewer cleanup: " + e.Message); } }
            await _hub.Node.SetHostingAsync(false);
            if (fake.On) fake.On = false;
        }
    }

    private sealed class NoPowerActions : IPowerActions
    {
        public void Lock() { }
        public void Sleep() { }
        public void Restart() { }
        public void Shutdown() { }
        public void TaskManager() { }
        public void ShowDesktop() { }
    }
#endif
}
