using Lumio.App.Demo;
using Lumio.App.Services;
using Lumio.Core;
#if REAL_CORE
using Lumio.Media;
#endif

namespace Lumio.App;

/// <summary>Everything the app needs from outside. DriverState and InstallDriver are separate because
/// ILumioNode does not expose the virtual display driver. Extra holds resources the node borrows but
/// does not own; the hub releases them after the node has stopped.</summary>
public sealed record AppParts(ILumioNode Node, IThumbnailSource Thumbnail, Func<VirtualDisplayState> DriverState, Func<Task<string?>> InstallDriver, bool Demo, IDisposable? Extra = null, Func<string, IMediaRecorder?>? Recorder = null);

/// <summary>The only file that knows concrete implementations.</summary>
public static class AppComposition
{
    public static bool IsDemo(Options o) =>
#if REAL_CORE
        o.Demo;
#else
        true;
#endif

    public static AppParts Create(Options options)
    {
#if REAL_CORE
        if (!options.Demo)
        {
            // Before anything of the media engine runs: its last line tells where a driver took the process down.
            MediaLog.Sink = (level, text) =>
            {
                if (level == MediaLogLevel.Error) Log.Warn("media error: " + text);
                else if (level == MediaLogLevel.Warning) Log.Warn("media: " + text);
                else if (level == MediaLogLevel.Info) Log.Info("media: " + text);
            };
            EncoderTests.Runner = (report, known, card) =>
            {
                var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in new[] { "--test-encoders", report, known, card }) start.ArgumentList.Add(a);
                try
                {
                    using var p = System.Diagnostics.Process.Start(start)!;
                    if (p.WaitForExit(20_000)) return p.ExitCode;
                    p.Kill();
                    // A process that is stuck inside a driver may never end.
                    return p.WaitForExit(3000) ? EncoderTests.Hung : EncoderTests.Stuck;
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { Log.Warn("encoder test process: " + e.Message); return null; }
            };
            string folder = options.Folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumio", "app");
            EncoderTests.Folder = folder;
            var displays = new DisplayService();
            var clipboard = new WindowsClipboardBridge();
            var privacy = new PrivacyScreen();
            ISpeakerMute mute = Environment.GetEnvironmentVariable("LUMIO_TEST_SPEAKER") == "fake" ? new CountingSpeakerMute() : new MediaSpeakerMute();
            // Ctrl+Alt+P on the host always lifts the covers, even while a viewer is still connected.
            HostPrivacy.RealOff = () => privacy.On = false;
            // The covers listen for it themselves: the registered combination may belong to another program.
            privacy.Leave = HostPrivacy.ForceOff;
            try
            {
                var media = new LumioMediaFactory();
                var node = new LumioNode(new LumioNodeOptions(
                    folder,
                    media,
                    displays,
                    // The host stream owns and disposes what these factories hand out.
                    () => new InputSink(),
                    () => privacy,
                    clipboard)
                {
                    Power = new WindowsPowerActions(),
                    AppVersion = Diagnostics.Version,
                    SpeakerMute = mute,
                    GamepadAvailable = () => InputSink.GamepadSupported,
                });
                return new AppParts(node, new GdiThumbnail(), () => displays.VirtualDisplay, DisplayDriver.InstallAsync, false, new RealResources(displays, clipboard, mute), media.CreateRecorder);
            }
            catch
            {
                clipboard.Dispose();
                displays.Dispose();
                throw;
            }
        }
#endif
        var demo = new DemoNode(options.State is "devices-empty" or "devices-search-none" or "files-empty");
        var state = VirtualDisplayState.DriverMissing;
        return new AppParts(demo, new DemoThumbnail(), () => state, async () => { await Task.Delay(1800); state = VirtualDisplayState.Ready; return null; }, true, null, file => new DemoRecorder(file));
    }

#if REAL_CORE
    /// <summary>The pieces of a real node that the node itself borrows and never disposes.</summary>
    private sealed class RealResources(DisplayService displays, WindowsClipboardBridge clipboard, ISpeakerMute mute) : IDisposable
    {
        public void Dispose()
        {
            (mute as IDisposable)?.Dispose();
            clipboard.Dispose();
            displays.Dispose();
        }
    }
#endif
}
