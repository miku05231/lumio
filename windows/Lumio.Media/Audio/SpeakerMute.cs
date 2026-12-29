using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Lumio.Media;

/// <summary>
/// Silences the host's own speakers while the loopback capture still hears the sound.
/// The state of the output device is written to disk before it is changed, so it can be put back
/// by <see cref="Dispose"/>, when the process exits, or by the next start after a crash.
/// </summary>
public sealed class SpeakerMute : IDisposable
{
    private sealed class SavedState
    {
        public int Owner { get; set; }
        public string Device { get; set; } = "";
        public bool Muted { get; set; }
    }

    private static readonly object Gate = new();
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumio");

    /// <summary>Where the state of the output device is kept while it is muted on the host's behalf.</summary>
    internal static string StateFile => Path.Combine(Folder, "speaker-mute.json");

    private readonly Wasapi.IAudioEndpointVolume _volume;
    private readonly bool _wasMuted;
    private readonly EventHandler _onExit;
    private int _restored;

    /// <summary>The mute state the output device had just before this instance changed it.</summary>
    public bool WasMuted { get; }

    /// <summary>True while the output device of the host is muted.</summary>
    public bool Muted
    {
        get
        {
            Marshal.ThrowExceptionForHR(_volume.GetMute(out var muted));
            return muted;
        }
    }

    /// <summary>Mutes the default output device of this computer.</summary>
    public SpeakerMute()
    {
        RecoverStale();
        var enumerator = Wasapi.CreateEnumerator();
        try
        {
            var device = Wasapi.DefaultOutput(enumerator) ?? throw new InvalidOperationException("没有可用的音频输出设备");
            try
            {
                var id = Wasapi.IdOf(device) ?? throw new InvalidOperationException("无法读取音频输出设备的标识");
                _volume = Wasapi.Activate<Wasapi.IAudioEndpointVolume>(device);
                Marshal.ThrowExceptionForHR(_volume.GetMute(out _wasMuted));
                WasMuted = _wasMuted;
                lock (Gate)
                {
                    // Written before the change: if the process disappears between these two lines the next start still knows what to put back.
                    Save(new SavedState { Owner = Environment.ProcessId, Device = id, Muted = _wasMuted });
                }
                var context = Guid.Empty;
                var r = _volume.SetMute(true, ref context);
                if (r < 0)
                {
                    lock (Gate) DeleteOwn();
                    Marshal.ThrowExceptionForHR(r);
                }
            }
            finally { Wasapi.Free(device); }
        }
        finally { Wasapi.Free(enumerator); }
        _onExit = (_, _) => Restore();
        AppDomain.CurrentDomain.ProcessExit += _onExit;
    }

    /// <summary>
    /// Puts the output device back the way it was when an earlier process muted it and did not get to restore it
    /// (it crashed or was killed). Returns true when a saved state was found and applied.
    /// </summary>
    public static bool RecoverStale()
    {
        SavedState? state;
        lock (Gate)
        {
            try
            {
                if (!File.Exists(StateFile)) return false;
                state = JsonSerializer.Deserialize<SavedState>(File.ReadAllText(StateFile));
                if (state == null || state.Device.Length == 0)
                {
                    File.Delete(StateFile);
                    return false;
                }
                if (state.Owner != Environment.ProcessId && OwnerAlive(state.Owner)) return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                MediaLog.Warn("The saved speaker state is unreadable", ex);
                return false;
            }
        }
        var restored = false;
        try
        {
            var enumerator = Wasapi.CreateEnumerator();
            try
            {
                var r = enumerator.GetDevice(state.Device, out var device);
                if (r >= 0 && device != null)
                {
                    try
                    {
                        var volume = Wasapi.Activate<Wasapi.IAudioEndpointVolume>(device);
                        try
                        {
                            var context = Guid.Empty;
                            Marshal.ThrowExceptionForHR(volume.SetMute(state.Muted, ref context));
                            restored = true;
                        }
                        finally { Wasapi.Free(volume); }
                    }
                    finally { Wasapi.Free(device); }
                }
                else MediaLog.Warn("The output device that was muted earlier is no longer there; its state cannot be put back");
            }
            finally { Wasapi.Free(enumerator); }
            lock (Gate)
            {
                if (File.Exists(StateFile)) File.Delete(StateFile);
            }
            if (restored) MediaLog.Info("The host's speaker state was restored after an earlier run that did not finish");
            return restored;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            MediaLog.Warn("Restoring the host's speaker state", ex);
            return false;
        }
    }

    private static bool OwnerAlive(int id)
    {
        if (id <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static void Save(SavedState state)
    {
        Directory.CreateDirectory(Folder);
        var temp = StateFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state));
        File.Move(temp, StateFile, true);
    }

    private static void DeleteOwn()
    {
        try { if (File.Exists(StateFile)) File.Delete(StateFile); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Restore()
    {
        if (Interlocked.Exchange(ref _restored, 1) != 0) return;
        try
        {
            var context = Guid.Empty;
            var r = _volume.SetMute(_wasMuted, ref context);
            if (r < 0) MediaLog.Warn($"The host's speaker state could not be restored: {r:X8}");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            MediaLog.Warn("Restoring the host's speaker state", ex);
        }
        finally
        {
            lock (Gate) DeleteOwn();
            Wasapi.Free(_volume);
        }
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.ProcessExit -= _onExit;
        Restore();
    }
}
