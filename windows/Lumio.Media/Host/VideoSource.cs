using System.Diagnostics;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>When one picture passed each stage, in clock ticks. Used by the bench.</summary>
internal readonly record struct EncodeTiming(long Present, long Taken, long Rendered, long Encoded, int Bytes, bool Key, bool Repeat);

/// <summary>Captures one display, converts and encodes on the GPU.</summary>
internal sealed class VideoSource : IVideoSource
{
    private readonly DisplayInfo _display;
    private readonly VideoFormat _wanted;
    private readonly EncoderTuning? _tuning;
    private readonly string? _forcedEncoder;
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _gate = new();
    private Pipeline? _pipeline;
    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _pointerInPicture = true;
    private int _keyRequested = 1;
    private int _fps, _kbps;
    private long _lastPointerEvent = -1;
    private int _lastPointerId;

    public VideoFormat Format { get; private set; }
    public string EncoderName { get; private set; } = "";
    public bool ZeroCopy { get; private set; }

    public event EncodedVideoHandler? Encoded;
    public event Action<VideoFormat>? FormatChanged;
    public event Action<CursorShape>? CursorChanged;
    public event Action<Exception>? Faulted;
    internal event Action<EncodeTiming>? Timing;
    /// <summary>Desktop pictures seen so far, for the bench.</summary>
    internal int CapturedPictures => _pipeline?.Capture.Version ?? 0;
    /// <summary>The pointer state the capture has now, for the bench.</summary>
    internal PointerState CurrentPointer => _pipeline?.Capture.Pointer ?? default;
    /// <summary>Whether the pointer was painted into the last picture, for the bench.</summary>
    internal bool PointerShown { get; private set; }

    public VideoSource(DisplayInfo display, VideoFormat wanted, EncoderTuning? tuning = null, string? forcedEncoder = null)
    {
        _display = display;
        _wanted = wanted;
        _tuning = tuning;
        _forcedEncoder = forcedEncoder;
        _fps = Math.Clamp(wanted.Fps, 1, 480);
        _kbps = wanted.BitrateKbps > 0 ? wanted.BitrateKbps : 0;
        Format = wanted;
        GpuDevice.RaiseProcessPriority();
        // Opening here lets the caller announce the real format and shows errors at the point of the request.
        _pipeline = Open();
    }

    private sealed class Pipeline(GpuDevice gpu, DesktopCapture capture, VideoEncoder encoder) : IDisposable
    {
        public GpuDevice Gpu => gpu;
        public DesktopCapture Capture => capture;
        public VideoEncoder Encoder { get; set; } = encoder;
        public PictureConverter Converter { get; } = new(gpu, encoder.Format.Width, encoder.Format.Height);
        public PointerPainter Pointer { get; } = new(gpu);

        public void Dispose()
        {
            capture.Dispose();
            Encoder.Dispose();
            Converter.Dispose();
            Pointer.Dispose();
            gpu.Dispose();
        }
    }

    private Pipeline Open()
    {
        var entry = DisplayCatalog.Find(_display) ?? throw new InvalidOperationException($"找不到显示器“{_display.Name}”");
        var gpu = GpuDevice.ForDisplay(entry.GdiName, out var output) ?? throw new InvalidOperationException($"找不到驱动“{_display.Name}”的显卡");
        DesktopCapture? capture = null;
        try
        {
            capture = new DesktopCapture(gpu, output!, entry.GdiName, entry.Info.Width, entry.Info.Height);
            var (width, height) = StreamSize(capture.Width, capture.Height, _wanted.Width, _wanted.Height, _wanted.Codec);
            var fps = Volatile.Read(ref _fps);
            var kbps = Volatile.Read(ref _kbps);
            if (kbps <= 0) kbps = AutoBitrate(_wanted.Codec, width, height, fps);
            var encoder = OpenEncoder(gpu, new VideoFormat(_wanted.Codec, width, height, fps, kbps));
            Format = encoder.Format;
            EncoderName = encoder.Spec.Label;
            ZeroCopy = encoder.ZeroCopy;
            MediaLog.Info($"Streaming {entry.GdiName} {capture.Width}x{capture.Height} on {gpu.AdapterName} with {encoder}");
            return new Pipeline(gpu, capture, encoder);
        }
        catch
        {
            if (capture == null) output?.Dispose();
            capture?.Dispose();
            gpu.Dispose();
            throw;
        }
    }

    private VideoEncoder OpenEncoder(GpuDevice gpu, VideoFormat format)
    {
        Exception? last = null;
        var specs = _forcedEncoder != null
            ? [.. EncoderSpec.For(gpu.Vendor).Where(s => s.Name == _forcedEncoder)]
            : EncoderCatalog.For(gpu).Where(s => s.Codec == format.Codec).ToList();
        foreach (var spec in specs)
        {
            try { return new VideoEncoder(gpu, spec, format, _tuning); }
            catch (Exception ex)
            {
                last = ex;
                MediaLog.Warn($"{spec.Label} did not open for {format}", ex);
            }
        }

        throw new NotSupportedException($"这台电脑不能编码 {CodecName(format.Codec)}", last);
    }

    internal static string CodecName(VideoCodec c) => c switch { VideoCodec.H264 => "H.264", VideoCodec.Hevc => "HEVC", _ => "AV1" };

    /// <summary>The largest even size inside the wanted box with the shape of the display, never larger than the display.</summary>
    internal static (int Width, int Height) StreamSize(int width, int height, int boxWidth, int boxHeight, VideoCodec codec)
    {
        double limit = codec == VideoCodec.H264 ? 4096 : 8192;
        double w = boxWidth > 0 ? boxWidth : width, h = boxHeight > 0 ? boxHeight : height;
        // A box given for the other orientation (a phone held upright) still means the same amount of picture.
        if (w > h != width > height && w != h && width != height) (w, h) = (h, w);
        var scale = Math.Min(1, Math.Min(Math.Min(w, limit) / width, Math.Min(h, limit) / height));
        static int Even(double v) => Math.Max(128, (int)Math.Round(v / 2) * 2);
        return (Even(width * scale), Even(height * scale));
    }

    /// <summary>The automatic maximum of the protocol document, section 5.</summary>
    internal static int AutoBitrate(VideoCodec codec, int width, int height, int fps)
    {
        var bits = codec switch { VideoCodec.H264 => 0.10, VideoCodec.Hevc => 0.07, _ => 0.055 };
        var rate = fps <= 60 ? fps : 60 + (fps - 60) * 0.6;
        return (int)Math.Clamp(width * (double)height * rate * bits / 1000, 5_000, 120_000);
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stop, this);
            if (_thread != null) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "Lumio encode", Priority = ThreadPriority.Highest };
            _thread.Start();
        }
    }

    public void RequestKeyFrame()
    {
        Volatile.Write(ref _keyRequested, 1);
        _wake.Set();
    }

    public void SetBitrate(int kbps)
    {
        Volatile.Write(ref _kbps, Math.Max(100, kbps));
        _wake.Set();
    }

    public void SetFps(int fps)
    {
        Volatile.Write(ref _fps, Math.Clamp(fps, 1, 480));
        _wake.Set();
    }

    // A graphics card that has nothing to do slows down within a moment: on an RTX 3080 Ti encoding a picture took 8.5 ms instead
    // of 2.8 after half a second of rest, and decoding 4.6 instead of 1.6. While somebody types or moves the mouse the stream
    // therefore runs on at its full rate, also when nothing changes. That keeps both graphics cards and the Wi-Fi awake.
    private static readonly long AwakeTicks = Clock.FromMs(1000);
    private long _stirred = long.MinValue / 2;

    public void Stir()
    {
        var now = Clock.Now;
        if (now - Interlocked.Exchange(ref _stirred, now) < AwakeTicks / 2) return;
        try { _wake.Set(); }
        catch (ObjectDisposedException) { }
    }

    public void SetCursorInPicture(bool on)
    {
        _pointerInPicture = on;
        Volatile.Write(ref _lastPointerEvent, -1);
        _wake.Set();
    }

    private void Run()
    {
        using var mmcss = new MmcssScope("Capture", 1);
        using var waiter = new PreciseWaiter();
        long missingSince = 0;
        while (!_stop)
        {
            try
            {
                if (_pipeline == null)
                {
                    var before = Format;
                    _pipeline = Open();
                    Volatile.Write(ref _keyRequested, 1);
                    if (before.Width != Format.Width || before.Height != Format.Height || before.Codec != Format.Codec) FormatChanged?.Invoke(Format);
                }

                missingSince = 0;
                RunPipeline(_pipeline, waiter);
                if (_stop) break;
                MediaLog.Info($"Capture is built again: {_pipeline.Capture.Lost}");
            }
            catch (Exception ex)
            {
                if (_stop) break;
                MediaLog.Warn("Video source", ex);
                var now = Clock.Now;
                if (missingSince == 0) missingSince = now;
                if (Clock.Ms(now - missingSince) > 10_000)
                {
                    // Ten seconds without a usable display or encoder: that is not a mode change any more.
                    ClosePipeline();
                    Faulted?.Invoke(ex);
                    return;
                }
            }

            ClosePipeline();
            waiter.Wait([_wake.SafeWaitHandle.DangerousGetHandle()], Clock.Now + Clock.FromMs(150));
        }

        ClosePipeline();
    }

    private void ClosePipeline()
    {
        var p = _pipeline;
        _pipeline = null;
        p?.Dispose();
    }

    private void RunPipeline(Pipeline p, PreciseWaiter waiter)
    {
        var capture = p.Capture;
        capture.Start();
        ReadOnlySpan<nint> handles = [capture.Changed.SafeWaitHandle.DangerousGetHandle(), _wake.SafeWaitHandle.DangerousGetHandle()];
        int sentVersion = 0, sentPointer = 0;
        var shown = false; // the last picture has a pointer in it
        long due = 0, lastSent = 0, lastChange = Clock.Now, lastRetune = 0;
        GpuPicture? held = null;
        long heldTicks = 0;

        // The callback is a field-free closure that lives as long as this loop, so sending allocates nothing.
        var bytes = 0;
        var wasKey = false;
        PacketHandler deliver = (data, key, ticks) =>
        {
            bytes += data.Length;
            wasKey |= key;
            Encoded?.Invoke(new EncodedVideo(data, key, ticks));
        };

        while (!_stop && capture.Lost == null)
        {
            var now = Clock.Now;
            var fps = Volatile.Read(ref _fps);
            var interval = Clock.Frequency / fps;
            Retune(p, fps, now, ref lastRetune);

            var pointer = capture.Pointer;
            ReportPointer(pointer);
            var drawPointer = _pointerInPicture || pointer.ByHand;
            var newPicture = capture.Version != sentVersion;
            var pending = newPicture || (drawPointer ? pointer.Version != sentPointer : shown) && capture.Version > 0;
            var key = Volatile.Read(ref _keyRequested) != 0;

            long wait;
            var repeat = false;
            if (capture.Version == 0) wait = now + Clock.FromMs(200);
            else if (key && now - lastSent >= Clock.FromMs(2)) wait = 0;
            else if (pending)
            {
                lastChange = now;
                wait = NextSend(capture, due, interval, now, newPicture);
            }
            else
            {
                // Still picture: let the quality settle for a second, then only keep the stream alive.
                var step = Math.Max(interval, Clock.FromMs(8));
                // While the screen changes by itself, the next new picture comes first and a repeat only fills a real gap: encoding
                // a repeat at the very moment the new one arrives would hold that up and add pictures to the stream.
                if (now - capture.LastArrival < 3 * step) step += step / 2;
                wait = lastSent + (now - Volatile.Read(ref _stirred) < AwakeTicks ? step
                    : now - lastChange < Clock.Frequency ? Clock.FromMs(100) : Clock.FromMs(500));
                repeat = true;
            }

            if (wait > now)
            {
                waiter.Wait(handles, wait);
                continue;
            }

            if (newPicture || held == null)
            {
                held = capture.Take(out heldTicks, out sentVersion);
                if (held == null) continue;
            }

            var taken = Clock.Now;
            var present = repeat || !newPicture ? taken : heldTicks;
            if (key) Interlocked.Exchange(ref _keyRequested, 0);
            sentPointer = pointer.Version;
            var (luma, chroma) = p.Encoder.NextTarget();
            using (p.Gpu.Exclusive())
            {
                var drawn = drawPointer && pointer is { Visible: true, Image: not null } && p.Pointer.Draw(held, pointer.Image, pointer.X, pointer.Y);
                p.Converter.Convert(held, luma, chroma);
                if (drawn) p.Pointer.Erase(held);
                PointerShown = shown = drawn;
            }

            var rendered = Clock.Now;
            bytes = 0;
            wasKey = false;
            p.Encoder.Submit(key, present, deliver);
            var encoded = Clock.Now;
            Timing?.Invoke(new EncodeTiming(present, taken, rendered, encoded, bytes, wasKey, repeat));

            lastSent = taken;
            // Keep the average at the wanted rate, but never pay back more than one missed slot. A repeated picture takes no
            // slot: the new one that comes right after it must not wait.
            if (!repeat) due = taken - due > interval ? taken + interval : due + interval;
        }
    }

    /// <summary>The moment the pending picture should go out; now or earlier means at once.</summary>
    private static long NextSend(DesktopCapture capture, long due, long interval, long now, bool newPicture)
    {
        // Displays deliver with some jitter. A picture that is a little early for its slot is taken as on time.
        var early = Math.Min(Clock.FromMs(1.5), interval / 5);
        if (now >= due - early && now - capture.LastArrival < Clock.FromMs(1)) return 0;
        if (!newPicture) return due;
        // The slot is about to open with an older picture although the display is just about to deliver a newer one.
        var gap = capture.LastArrivalGap;
        var next = capture.LastArrival + gap;
        if (gap < interval && next >= due - early && next <= due + Clock.FromMs(2)) return next + Clock.FromMs(1);
        return due;
    }

    private void Retune(Pipeline p, int fps, long now, ref long lastRetune)
    {
        var kbps = Volatile.Read(ref _kbps);
        var current = p.Encoder.Format;
        if (kbps <= 0) kbps = fps == current.Fps ? current.BitrateKbps : AutoBitrate(current.Codec, current.Width, current.Height, fps);
        if (fps == current.Fps && kbps == current.BitrateKbps) return;
        if (!p.Encoder.TryRetune(fps, kbps))
        {
            // This encoder has to be opened again, which costs a key frame: not for tiny steps and not all the time.
            var small = fps == current.Fps && Math.Abs(kbps - current.BitrateKbps) < current.BitrateKbps * 0.12;
            if (small || now - lastRetune < Clock.Frequency) return;
            var spec = p.Encoder.Spec;
            p.Encoder.Dispose();
            p.Encoder = new VideoEncoder(p.Gpu, spec, current with { Fps = fps, BitrateKbps = kbps }, _tuning);
            Volatile.Write(ref _keyRequested, 1);
        }

        lastRetune = now;
        Format = p.Encoder.Format;
    }

    private const int MousePresent = 19;
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    private void ReportPointer(in PointerState pointer)
    {
        if (_pointerInPicture || CursorChanged == null || pointer.Image == null) return;
        // Without a mouse Windows never draws a pointer. That is no program hiding it, and the viewer goes on drawing its own.
        if (!pointer.Visible && GetSystemMetrics(MousePresent) == 0) return;
        var id = pointer.Image.Id;
        var stamp = pointer.Visible ? 1L : 0L;
        if (Volatile.Read(ref _lastPointerEvent) == stamp && _lastPointerId == id) return;
        Volatile.Write(ref _lastPointerEvent, stamp);
        _lastPointerId = id;
        CursorChanged.Invoke(pointer.Image.ToShape(pointer.Visible));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stop) return;
            _stop = true;
        }

        _wake.Set();
        if (_thread != null && _thread != Thread.CurrentThread) _thread.Join();
        if (_thread == null) ClosePipeline();
        if (_thread != Thread.CurrentThread) _wake.Dispose();
    }
}
