using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Concentus;
using Lumio.Core;
using Lumio.Media;

namespace Lumio.Bench;

/// <summary>
/// Proves <see cref="SpeakerMute"/>: the host's output device is muted while the loopback capture still receives the
/// sound, and the state is put back on Dispose, on a normal process exit and at the next start after a crash.
/// </summary>
internal static class MuteCommand
{
    private sealed record Result(bool Ok, List<string> Failures, object Report) : IChecked;

    public static object Run(Options o) => o.Has("child") ? Child(o) : Parent(o);

    /// <summary>The part that runs in a separate process, to be killed or to exit without disposing anything.</summary>
    private static object Child(Options o)
    {
        var mute = new SpeakerMute();
        Console.Out.WriteLine("READY");
        Console.Out.Flush();
        if (o.Text("child", "hold") == "hold") Thread.Sleep(Timeout.Infinite);
        // Exiting without Dispose: the ProcessExit handler has to put the state back.
        return new { child = true, wasMuted = mute.WasMuted };
    }

    private static object Parent(Options o)
    {
        var failures = new List<string>();
        var report = new Dictionary<string, object?>();
        var original = Query();
        report["originalMuted"] = original.Muted;
        report["originalVolume"] = Math.Round(original.Volume, 4);
        report["device"] = original.Id;
        try
        {
            if (original.Muted) SetMuted(false);
            using (var tone = new Tone())
            using (var ear = new Ear())
            {
                Thread.Sleep(300);
                var baseline = ear.Measure(600);
                report["baselineRms"] = Math.Round(baseline, 4);
                if (baseline < 0.01) failures.Add($"the test tone does not come through the loopback capture (rms {baseline:0.0000})");

                var clock = Stopwatch.StartNew();
                var mute = new SpeakerMute();
                clock.Stop();
                report["muteMs"] = clock.ElapsedMilliseconds;
                try
                {
                    if (!Query().Muted) failures.Add("the output device is not muted while SpeakerMute is alive");
                    if (mute.WasMuted) failures.Add("SpeakerMute reports the device was muted before it started");
                    Thread.Sleep(150);
                    var muted = ear.Measure(600);
                    report["mutedRms"] = Math.Round(muted, 4);
                    if (muted < 0.01 || muted < baseline * 0.25) failures.Add($"the loopback capture is silent while the speakers are muted (rms {muted:0.0000} of {baseline:0.0000})");

                    clock.Restart();
                    mute.Dispose();
                    clock.Stop();
                    report["restoreMs"] = clock.ElapsedMilliseconds;
                    if (clock.ElapsedMilliseconds >= 2000) failures.Add($"restoring the speaker state took {clock.ElapsedMilliseconds} ms");
                    if (Query().Muted) failures.Add("the output device is still muted after Dispose");
                    if (File.Exists(SpeakerMute.StateFile)) failures.Add("the saved speaker state was left behind after Dispose");
                    var after = ear.Measure(500);
                    report["afterRms"] = Math.Round(after, 4);
                    if (after < 0.01) failures.Add($"no sound after the state was restored (rms {after:0.0000})");
                    mute.Dispose();
                    if (Query().Muted) failures.Add("the second Dispose changed the device state");
                }
                finally { mute.Dispose(); }

                // A process that is killed: the device stays muted and the saved state is still on disk.
                using (var child = StartChild("hold"))
                {
                    if (!Query().Muted) failures.Add("the child process did not mute the output device");
                    child.Kill(true);
                    child.WaitForExit(5000);
                }
                if (!Query().Muted) failures.Add("the output device should still be muted after the child crashed");
                var savedAfterCrash = File.Exists(SpeakerMute.StateFile);
                report["savedStateAfterCrash"] = savedAfterCrash;
                if (!savedAfterCrash) failures.Add("no saved speaker state after the child crashed");

                clock.Restart();
                var recovered = SpeakerMute.RecoverStale();
                clock.Stop();
                report["recoverMs"] = clock.ElapsedMilliseconds;
                if (!recovered) failures.Add("the saved speaker state was not restored after the crash");
                if (Query().Muted) failures.Add("the output device is not back in its earlier state after recovery");
                if (clock.ElapsedMilliseconds >= 2000) failures.Add($"recovering the speaker state took {clock.ElapsedMilliseconds} ms");
                if (File.Exists(SpeakerMute.StateFile)) failures.Add("the saved state was left behind after recovery");

                // A process that exits normally without disposing: the ProcessExit handler puts the state back.
                using (var child = StartChild("exit"))
                {
                    if (!Query().Muted) failures.Add("the exiting child did not mute the output device");
                    if (!child.WaitForExit(5000)) { child.Kill(true); failures.Add("the exiting child did not finish"); }
                }
                if (Query().Muted) failures.Add("the output device stayed muted after the child process exited");
                if (File.Exists(SpeakerMute.StateFile)) failures.Add("the saved state was left behind after a normal process exit");

                // The next start after a crash restores the saved state before muting for itself.
                using (var child = StartChild("hold"))
                {
                    child.Kill(true);
                    child.WaitForExit(5000);
                }
                if (!Query().Muted) failures.Add("the crashed child should have left the device muted");
                clock.Restart();
                var next = new SpeakerMute();
                clock.Stop();
                report["nextStartMs"] = clock.ElapsedMilliseconds;
                try
                {
                    if (next.WasMuted) failures.Add("the next start did not restore the state saved by the crashed run before muting again");
                    if (!Query().Muted) failures.Add("the next start did not mute the output device again");
                }
                finally { next.Dispose(); }
                if (Query().Muted) failures.Add("the output device is still muted after the next start was disposed");
                if (File.Exists(SpeakerMute.StateFile)) failures.Add("the saved state was left behind after the next start was disposed");

                var final = Query();
                var volumeUnchanged = Math.Abs(final.Volume - original.Volume) < 0.0001f;
                report["volumeUnchanged"] = volumeUnchanged;
                if (!volumeUnchanged) failures.Add("the volume level changed");
            }
        }
        finally
        {
            if (original.Muted) SetMuted(true);
        }
        return new Result(failures.Count == 0, failures, report);
    }

    private static Process StartChild(string mode)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!, $"mute --child {mode}")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动子进程");
        var line = process.StandardOutput.ReadLine();
        if (line != "READY") throw new InvalidOperationException($"子进程没有就绪: {line}");
        return process;
    }

    private static (bool Muted, float Volume, string Id) Query()
    {
        var enumerator = Wasapi.CreateEnumerator();
        try
        {
            var device = Wasapi.DefaultOutput(enumerator) ?? throw new InvalidOperationException("没有可用的音频输出设备");
            try
            {
                var id = Wasapi.IdOf(device) ?? "";
                var volume = Wasapi.Activate<Wasapi.IAudioEndpointVolume>(device);
                try
                {
                    Marshal.ThrowExceptionForHR(volume.GetMute(out var muted));
                    Marshal.ThrowExceptionForHR(volume.GetMasterVolumeLevelScalar(out var level));
                    return (muted, level, id);
                }
                finally { Wasapi.Free(volume); }
            }
            finally { Wasapi.Free(device); }
        }
        finally { Wasapi.Free(enumerator); }
    }

    private static void SetMuted(bool muted)
    {
        var enumerator = Wasapi.CreateEnumerator();
        try
        {
            var device = Wasapi.DefaultOutput(enumerator) ?? throw new InvalidOperationException("没有可用的音频输出设备");
            try
            {
                var volume = Wasapi.Activate<Wasapi.IAudioEndpointVolume>(device);
                try
                {
                    var context = Guid.Empty;
                    Marshal.ThrowExceptionForHR(volume.SetMute(muted, ref context));
                }
                finally { Wasapi.Free(volume); }
            }
            finally { Wasapi.Free(device); }
        }
        finally { Wasapi.Free(enumerator); }
    }

    /// <summary>Plays a quiet 440 Hz tone to the default output device, in a loop, without needing a file.</summary>
    private sealed class Tone : IDisposable
    {
        [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool PlaySound(nint sound, nint module, uint flags);

        private GCHandle _memory;

        public Tone()
        {
            var wav = BuildWav();
            _memory = GCHandle.Alloc(wav, GCHandleType.Pinned);
            if (!PlaySound(_memory.AddrOfPinnedObject(), 0, 0x1 | 0x2 | 0x4 | 0x8))
            {
                _memory.Free();
                throw new InvalidOperationException($"无法播放测试音: {Marshal.GetLastWin32Error()}");
            }
        }

        public void Dispose()
        {
            PlaySound(0, 0, 0);
            if (_memory.IsAllocated) _memory.Free();
        }

        private static byte[] BuildWav()
        {
            const int rate = 48000, samples = 48000, dataBytes = samples * 2 * 2;
            var wav = new byte[44 + dataBytes];
            using (var stream = new MemoryStream(wav))
            using (var w = new BinaryWriter(stream))
            {
                w.Write(Encoding.ASCII.GetBytes("RIFF"));
                w.Write(36 + dataBytes);
                w.Write(Encoding.ASCII.GetBytes("WAVE"));
                w.Write(Encoding.ASCII.GetBytes("fmt "));
                w.Write(16);
                w.Write((short)1);
                w.Write((short)2);
                w.Write(rate);
                w.Write(rate * 4);
                w.Write((short)4);
                w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data"));
                w.Write(dataBytes);
                for (var i = 0; i < samples; i++)
                {
                    var v = (short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 0.08 * 32767);
                    w.Write(v);
                    w.Write(v);
                }
            }
            return wav;
        }
    }

    /// <summary>Listens to the loopback of the default output device and measures the level of the decoded sound.</summary>
    private sealed class Ear : IDisposable
    {
        private readonly AudioSource _source = new();
        private readonly ConcurrentQueue<byte[]> _packets = new();

        public Ear()
        {
            _source.Encoded += (opus, ticks) => _packets.Enqueue(opus.ToArray());
            _source.Start();
        }

        public double Measure(int milliseconds)
        {
            while (_packets.TryDequeue(out _)) { }
            Thread.Sleep(milliseconds);
            using var decoder = OpusCodecFactory.CreateDecoder(48000, 2);
            var pcm = new float[1920];
            double sum = 0;
            long count = 0;
            while (_packets.TryDequeue(out var packet))
            {
                var decoded = decoder.Decode(packet, pcm, 480, false);
                for (var i = 0; i < decoded * 2; i++) sum += pcm[i] * (double)pcm[i];
                count += decoded * 2;
            }
            return count > 0 ? Math.Sqrt(sum / count) : 0;
        }

        public void Dispose() => _source.Dispose();
    }
}
