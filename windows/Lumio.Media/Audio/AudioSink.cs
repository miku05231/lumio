using System.Runtime.InteropServices;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>Turns the jitter buffer into a continuous stream at the rate of the device, correcting clock drift.</summary>
internal sealed class PlayoutEngine(JitterBuffer jitter, int deviceRate)
{
    private readonly StereoResampler _resampler = new(AudioFormat.Rate, deviceRate);
    private readonly float[] _frame = new float[AudioFormat.FrameSamples];
    private double _level = JitterBuffer.StartMs;
    private double _speed = 1;

    public double Speed => _speed;
    public double LevelMs => _level;

    /// <summary>Fills an interleaved stereo buffer. Returns false when all of it is silence between streams.</summary>
    public bool Render(Span<float> stereo)
    {
        var any = false;
        for (var i = 0; i < stereo.Length; i += 2)
        {
            while (_resampler.Hungry)
            {
                var inside = _resampler.Pending * 1000 / AudioFormat.Rate;
                any |= jitter.Read(_frame, inside);
                _resampler.Write(_frame);
                Regulate();
            }

            _resampler.Read(_speed, out stereo[i], out stereo[i + 1]);
        }

        return any || jitter.Playing;
    }

    private void Regulate()
    {
        if (!jitter.Playing)
        {
            _speed = 1;
            _level = jitter.TargetMs;
            return;
        }

        var now = jitter.LevelMs + _resampler.Pending * 1000 / AudioFormat.Rate;
        _level += (now - _level) * 0.02; // about half a second
        // The mean level sits half a frame above the lowest one. 0.3 % is far below what one hears.
        var wanted = Math.Clamp((_level - jitter.TargetMs) * 0.0002, -0.003, 0.003);
        _speed += (1 + wanted - _speed) * 0.1;
    }
}

/// <summary>Plays the sound of the remote computer on the default output device with the shortest period it offers.</summary>
internal sealed unsafe class AudioSink : IAudioSink
{
    private readonly JitterBuffer _jitter = new();
    private readonly ManualResetEvent _stop = new(false);
    private readonly Thread _thread;
    private PlayoutEngine? _engine;
    private volatile float _volume = 1;
    private volatile bool _muted;
    private float _gain;
    private int _disposed;

    public bool Muted { get => _muted; set => _muted = value; }
    public double Volume { get => _volume; set => _volume = (float)Math.Clamp(value, 0, 1); }
    public double BufferMs => _engine?.LevelMs ?? 0;
    internal JitterBuffer Jitter => _jitter;
    internal double Speed => _engine?.Speed ?? 1;
    internal string Output { get; private set; } = "";

    public AudioSink()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Lumio audio output", Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Submit(uint sequence, ReadOnlySpan<byte> opus) => _jitter.Submit(sequence, opus, Clock.Now);

    private void Run()
    {
        using var mmcss = new MmcssScope("Pro Audio", 1);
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
                    if (Play(enumerator, watcher)) failures = 0;
                }
                catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or NotImplementedException or InvalidCastException)
                {
                    if (failures++ % 20 == 0) MediaLog.Warn("Audio output", ex);
                }

                if (_stop.WaitOne(Math.Min(2000, 50 << Math.Min(failures, 6)))) break;
            }
        }
        catch (Exception ex) { MediaLog.Error("Audio output thread", ex); }
        finally
        {
            watcher?.Dispose();
            Wasapi.Free(enumerator);
        }
    }

    private bool Play(Wasapi.IMMDeviceEnumerator enumerator, DefaultDeviceWatcher watcher)
    {
        watcher.Changed.Reset();
        var device = Wasapi.DefaultOutput(enumerator);
        if (device == null) return false;
        Wasapi.IAudioClient3? client = null;
        Wasapi.IAudioRenderClient? writer = null;
        nint mix = 0;
        using var ready = new AutoResetEvent(false);
        try
        {
            client = Wasapi.Activate<Wasapi.IAudioClient3>(device);
            Marshal.ThrowExceptionForHR(client.GetMixFormat(out mix));
            var format = *(Wasapi.WaveFormat*)mix;
            int rate = (int)format.Rate, channels = format.Channels;
            var isFloat = format is { Tag: 3, Bits: 32 } || format is { Tag: 0xFFFE, Bits: 32 } && *(Guid*)(mix + 24) == new Guid("00000003-0000-0010-8000-00aa00389b71");
            var period = 0u;
            if (isFloat && client.GetSharedModeEnginePeriod(mix, out _, out _, out var shortest, out _) >= 0
                && client.InitializeSharedAudioStream(Wasapi.EventCallback, shortest, mix, 0) >= 0)
                period = shortest;
            if (period == 0)
            {
                // Old driver or an unusual mix format: the classic shared mode, with Windows converting for us.
                Wasapi.Free(client);
                client = Wasapi.Activate<Wasapi.IAudioClient3>(device);
                (rate, channels) = (AudioFormat.Rate, AudioFormat.Channels);
                var plain = Wasapi.WaveFormat.Float(rate, channels);
                Marshal.ThrowExceptionForHR(client.Initialize(0, Wasapi.EventCallback | Wasapi.AutoConvert | Wasapi.BetterQuality | Wasapi.NoPersist, 200_000, 0, (nint)(&plain), 0));
                client.GetDevicePeriod(out var normal, out _);
                period = (uint)(normal * rate / 10_000_000);
            }

            Marshal.ThrowExceptionForHR(client.GetBufferSize(out var capacity));
            Marshal.ThrowExceptionForHR(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()));
            writer = Wasapi.Service<Wasapi.IAudioRenderClient>(client);
            _engine = new PlayoutEngine(_jitter, rate);
            var fill = Math.Min(capacity, Math.Max(period * 2, (uint)(rate * 0.006)));
            var scratch = new float[capacity * 2];
            Output = $"{rate} Hz, {channels} channels, period {period * 1000.0 / rate:0.0} ms, fill {fill * 1000.0 / rate:0.0} ms";
            MediaLog.Info("Audio output: " + Output);
            Marshal.ThrowExceptionForHR(writer.GetBuffer(fill, out _));
            Marshal.ThrowExceptionForHR(writer.ReleaseBuffer(fill, Wasapi.BufferSilent));
            Marshal.ThrowExceptionForHR(client.Start());
            var waits = new WaitHandle[] { _stop, watcher.Changed, ready };
            while (true)
            {
                var w = WaitHandle.WaitAny(waits, 500);
                if (w is 0 or 1) return true;
                Marshal.ThrowExceptionForHR(client.GetCurrentPadding(out var queued));
                if (queued >= fill) continue;
                var frames = fill - queued;
                Marshal.ThrowExceptionForHR(writer.GetBuffer(frames, out var data));
                var stereo = scratch.AsSpan(0, (int)frames * 2);
                var audible = _engine.Render(stereo);
                if (audible) Write(stereo, new Span<float>((void*)data, (int)frames * channels), channels);
                Marshal.ThrowExceptionForHR(writer.ReleaseBuffer(frames, audible ? 0 : Wasapi.BufferSilent));
            }
        }
        finally
        {
            client?.Stop();
            Wasapi.Free(writer);
            Wasapi.Free(client);
            Wasapi.Free(device);
            Marshal.FreeCoTaskMem(mix);
        }
    }

    private void Write(ReadOnlySpan<float> stereo, Span<float> to, int channels)
    {
        var wanted = _muted ? 0 : _volume * _volume; // a square law feels even to the ear
        for (int i = 0, o = 0; i < stereo.Length; i += 2, o += channels)
        {
            _gain += (wanted - _gain) * 0.002f; // no clicks when muting
            float l = Math.Clamp(stereo[i] * _gain, -1, 1), r = Math.Clamp(stereo[i + 1] * _gain, -1, 1);
            if (channels == 1)
            {
                to[o] = (l + r) / 2;
                continue;
            }

            to[o] = l;
            to[o + 1] = r;
            for (var c = 2; c < channels; c++) to[o + c] = 0;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Set();
        _thread.Join();
        _stop.Dispose();
        _jitter.Dispose();
    }
}
