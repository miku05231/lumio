using System.Runtime.InteropServices;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>Everything the default output device plays, as 10 ms Opus packets with a steady clock.</summary>
internal sealed unsafe class AudioSource : IAudioSource
{
    private readonly ManualResetEvent _stop = new(false);
    private Thread? _thread;
    private int _state;

    public event EncodedAudioHandler? Encoded;

    public void Start()
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "Lumio audio capture", Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    private void Run()
    {
        using var mmcss = new MmcssScope("Pro Audio", 1);
        var packer = new AudioPacketizer((opus, ticks) => Encoded?.Invoke(opus, ticks));
        Wasapi.IMMDeviceEnumerator? enumerator = null;
        DefaultDeviceWatcher? watcher = null;
        try
        {
            enumerator = Wasapi.CreateEnumerator();
            watcher = new DefaultDeviceWatcher(enumerator);
            var failures = 0;
            while (!_stop.WaitOne(0))
            {
                try
                {
                    if (Capture(enumerator, watcher, packer)) failures = 0;
                }
                catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or NotImplementedException or InvalidCastException)
                {
                    if (failures++ % 20 == 0) MediaLog.Warn("Audio capture", ex);
                }

                // No device or it just went away: keep the stream going with silence and look again.
                var until = Clock.Now + Clock.FromMs(Math.Min(2000, 100 << Math.Min(failures, 5)));
                while (Clock.Now < until && !_stop.WaitOne(10)) packer.Silence(Clock.Now);
            }
        }
        catch (Exception ex) { MediaLog.Error("Audio capture thread", ex); }
        finally
        {
            watcher?.Dispose();
            packer.Dispose();
            Wasapi.Free(enumerator);
        }
    }

    /// <summary>Captures until the device changes or fails. True when it ran at all.</summary>
    private bool Capture(Wasapi.IMMDeviceEnumerator enumerator, DefaultDeviceWatcher watcher, AudioPacketizer packer)
    {
        watcher.Changed.Reset();
        var device = Wasapi.DefaultOutput(enumerator);
        if (device == null) return false;
        Wasapi.IAudioClient3? client = null;
        Wasapi.IAudioCaptureClient? reader = null;
        using var ready = new AutoResetEvent(false);
        try
        {
            client = Wasapi.Activate<Wasapi.IAudioClient3>(device);
            // Windows converts the mix of the device (any rate, any channel layout) into our format.
            var format = Wasapi.WaveFormat.Float(AudioFormat.Rate, AudioFormat.Channels);
            const uint flags = Wasapi.Loopback | Wasapi.EventCallback | Wasapi.AutoConvert | Wasapi.BetterQuality | Wasapi.NoPersist;
            Marshal.ThrowExceptionForHR(client.Initialize(0, flags, 200_000, 0, (nint)(&format), 0));
            Marshal.ThrowExceptionForHR(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()));
            reader = Wasapi.Service<Wasapi.IAudioCaptureClient>(client);
            Marshal.ThrowExceptionForHR(client.Start());
            var waits = new WaitHandle[] { _stop, watcher.Changed, ready };
            while (true)
            {
                // Loopback stays quiet while nothing plays, so a short timeout keeps the clock running.
                var w = WaitHandle.WaitAny(waits, 10);
                if (w == 0) return true;
                if (w == 1)
                {
                    MediaLog.Info("Default audio output changed");
                    return true;
                }

                while (true)
                {
                    Marshal.ThrowExceptionForHR(reader.GetNextPacketSize(out var next));
                    if (next == 0) break;
                    Marshal.ThrowExceptionForHR(reader.GetBuffer(out var data, out var frames, out var state, out _, out var time));
                    if (frames > 0)
                    {
                        // The device reports the time of the first sample in 100 ns units of the performance counter.
                        var ticks = (state & Wasapi.BufferTimestampError) != 0 || time == 0 ? Clock.Now : (long)(time * (ulong)Clock.Frequency / 10_000_000);
                        if ((state & Wasapi.BufferSilent) != 0) packer.AddSilence((int)frames, ticks);
                        else packer.Add(new ReadOnlySpan<float>((void*)data, (int)frames * AudioFormat.Channels), ticks);
                    }

                    Marshal.ThrowExceptionForHR(reader.ReleaseBuffer(frames));
                }

                packer.Silence(Clock.Now);
            }
        }
        finally
        {
            client?.Stop();
            Wasapi.Free(reader);
            Wasapi.Free(client);
            Wasapi.Free(device);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state, 2) == 2) return;
        _stop.Set();
        if (_thread != null && _thread != Thread.CurrentThread) _thread.Join();
        if (_thread != Thread.CurrentThread) _stop.Dispose();
    }
}

/// <summary>Cuts a stream of samples into 10 ms packets and fills the time in which no samples come.</summary>
internal sealed class AudioPacketizer(EncodedAudioHandler output) : IDisposable
{
    /// <summary>Longer than any normal gap between two deliveries of the audio engine.</summary>
    private const double IdleMs = 35;

    private readonly OpusPacker _opus = new();
    private readonly float[] _frame = new float[AudioFormat.FrameSamples];
    private int _filled;
    private long _frameTicks;
    private long _lastInput = Clock.Now;
    private long _nextSilence;

    public void Add(ReadOnlySpan<float> samples, long ticks)
    {
        _lastInput = Clock.Now;
        _nextSilence = 0;
        var done = 0;
        while (done < samples.Length)
        {
            if (_filled == 0) _frameTicks = ticks + done / AudioFormat.Channels * Clock.Frequency / AudioFormat.Rate;
            var n = Math.Min(samples.Length - done, _frame.Length - _filled);
            samples.Slice(done, n).CopyTo(_frame.AsSpan(_filled));
            _filled += n;
            done += n;
            if (_filled == _frame.Length) Send();
        }
    }

    public void AddSilence(int frames, long ticks)
    {
        Span<float> zero = stackalloc float[AudioFormat.FrameSamples];
        zero.Clear();
        for (var left = frames; left > 0; left -= AudioFormat.Frame)
        {
            var n = Math.Min(left, AudioFormat.Frame);
            Add(zero[..(n * AudioFormat.Channels)], ticks + (frames - left) * Clock.Frequency / AudioFormat.Rate);
        }
    }

    /// <summary>Produces the silent packets that are due when the device has delivered nothing for a while.</summary>
    public void Silence(long now)
    {
        if (now - _lastInput < Clock.FromMs(IdleMs)) return;
        var step = Clock.Frequency / 100;
        // The first silent packet belongs right after the last real one, so the receiver sees no gap.
        if (_nextSilence == 0) _nextSilence = _lastInput + step;
        while (_nextSilence <= now)
        {
            _frame.AsSpan(_filled).Clear();
            if (_filled == 0) _frameTicks = _nextSilence;
            Send();
            _nextSilence += step;
        }
    }

    private void Send()
    {
        _filled = 0;
        output(_opus.Encode(_frame), _frameTicks);
    }

    public void Dispose() => _opus.Dispose();
}
