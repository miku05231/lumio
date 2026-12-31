using System.Numerics;
using Lumio.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;
using DxgiResult = Vortice.DXGI.ResultCode;

namespace Lumio.Media;

/// <summary>When one picture passed each stage of the viewer, in clock ticks. Used by the bench.</summary>
internal readonly record struct PresentTiming(long Received, long DecodeStart, long Decoded, long Presented);

/// <summary>Decodes on one thread, converts and publishes on another and shows the newest finished picture on a third; the UI thread is never involved.</summary>
public sealed class VideoPresenter : IVideoPresenter, IDecodeLoad
{
    private const int Granularity = 256;
    private const double QueueLimitMs = 60;
    private const int QueueMinPictures = 3;
    private static readonly double[] SustainableRates = [120, 90, 75, 60, 45, 30];

    private sealed class Slot : IDisposable
    {
        public GpuPicture? Picture;
        public ulong Mark;
        public long Received, DecodeStart, Decoded;
        public void Dispose() => Picture?.Dispose();
    }

    private sealed class Packet
    {
        public byte[] Data = [];
        public int Length;
        public bool Key;
        public long Received;
    }

    private sealed class Decoded : IDisposable
    {
        public VideoDecoder? Decoder;
        public nint Frame;
        public int Width, Height;
        public long Received, DecodeStart;
        public void Dispose()
        {
            if (Frame != 0) { VideoDecoder.FreePicture(Frame); Frame = 0; }
            Decoder = null;
        }
    }

    private readonly GpuDevice _gpu;
    private readonly GpuSync _sync;
    private readonly Resampler _resampler;
    private readonly IDXGISwapChain2 _chain;
    private readonly nint _latency;
    private readonly Thread _decodeThread, _finishThread, _renderThread;
    private readonly AutoResetEvent _work = new(false), _show = new(false), _finishWork = new(false);
    private readonly ManualResetEvent _stop = new(false);
    private readonly object _queueGate = new(), _slotGate = new(), _statsGate = new(), _finishGate = new(), _decoderGate = new();
    // One on the screen, the others on their way: submitted to the graphics card or finished, oldest first in _coming.
    private readonly Slot[] _slots = [new(), new(), new(), new(), new(), new()];
    private readonly List<int> _coming = new(8);
    private readonly ShowPolicy _policy = new();
    private double _arrivalMs, _jitterMs; // under _slotGate
    private long _lastArrival;
    private volatile bool _lowestDelay;
    public bool LowestDelay { get => _lowestDelay; set => _lowestDelay = value; }
    private volatile int _displayHz;
    public int DisplayHz { get => _displayHz; set => _displayHz = value; }
    /// <summary>For the bench: 1 always the newest picture, 2 always evens out; 0 decides by itself.</summary>
    internal int ForceShow { get; set; }
    internal bool Evening => !_lowestDelay && _policy.Even;
    private readonly bool _allowHardware;
    private readonly long _simulatedDecodeTicks;

    // Packets waiting for the decoder. A stall of a few pictures is bridged; when the oldest waiting picture
    // has been waiting for longer than QueueLimitMs, the queue is emptied and the stream starts from a key frame.
    private readonly Queue<Packet> _queue = new();
    private readonly Stack<Packet> _spare = new();
    private bool _needKey = true, _reconfigured;
    private VideoCodec _codec = VideoCodec.H264;
    private int _generation;
    private double _decodeAverageTicks;
    private long _lastOverflowTicks, _lastRaiseTicks, _lastKeyRequestTicks;
    private bool _overflowBefore, _raisedBefore, _keyRequestedBefore;
    private long _queueOverflows;

    // At most one decoded picture waits for the finishing thread; a newer one replaces it.
    private Decoded? _pending;

    private int _shown = -1;
    private bool _firstDone;
    private ID3D11RenderTargetView? _back;
    private int _backWidth, _backHeight;
    private volatile bool _layoutChanged = true, _disposed;
    private (int Width, int Height, float ScaleX, float ScaleY) _panel = (1280, 720, 1, 1);
    private ScaleMode _scale;
    private (int Width, int Height) _video;
    private double _decodeMs, _waitMs, _fps;
    private int _fpsFrames;
    private long _fpsSince = Clock.Now, _dropped;
    private volatile string _decoderName = "";
    private volatile bool _hardware;

    public nint SwapChain => _chain.NativePointer;
    public int VideoWidth => _video.Width;
    public int VideoHeight => _video.Height;
    public event Action<int, int>? VideoSizeChanged;
    public event Action? FirstFrame;
    public event Action? NeedKeyFrame;
    /// <summary>The graphics device is gone. The owner must replace this presenter, its swap chain cannot live on.</summary>
    public event Action? DeviceLost;
    internal event Action<PresentTiming>? Timing;
    /// <summary>Packets that have arrived and are waiting for the decoder (for the slow-consumer measurement).</summary>
    internal int QueuedFrames { get { lock (_queueGate) return _queue.Count; } }
    /// <summary>How often a queue was emptied because its oldest picture was waiting for too long.</summary>
    internal long QueueOverflows => Interlocked.Read(ref _queueOverflows);

    /// <summary>Age of the oldest picture that still waits for the decoder, in milliseconds; 0 when none waits.</summary>
    public double QueueMs
    {
        get
        {
            lock (_queueGate)
            {
                return _queue.Count == 0 ? 0 : Clock.Ms(Clock.Now - _queue.Peek().Received);
            }
        }
    }

    /// <summary>Raised when the decoder cannot keep up; the argument is the frame rate it can sustain.</summary>
    public event Action<double>? Overloaded;

    public VideoPresenter() : this(true) { }

    internal VideoPresenter(bool allowHardware, int simulatedDecodeMs = 0)
    {
        _allowHardware = allowHardware;
        _simulatedDecodeTicks = simulatedDecodeMs > 0 ? Clock.FromMs(simulatedDecodeMs) : 0;
        Ffmpeg.Load();
        _gpu = GpuDevice.ForViewer();
        _sync = new GpuSync(_gpu);
        _resampler = new Resampler(_gpu);
        using (var dxgi = _gpu.Device.QueryInterface<IDXGIDevice>())
        using (var adapter = dxgi.GetAdapter())
        using (var factory = adapter.GetParent<IDXGIFactory2>())
        using (var chain = factory.CreateSwapChainForComposition(_gpu.Device, new SwapChainDescription1
        {
            Width = Pad(_panel.Width), Height = Pad(_panel.Height), Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput, BufferCount = 3, Scaling = Scaling.Stretch, SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore, Flags = SwapChainFlags.FrameLatencyWaitableObject
        }))
            _chain = chain.QueryInterface<IDXGISwapChain2>();
        _chain.MaximumFrameLatency = 1;
        _latency = _chain.FrameLatencyWaitableObject;
        (_backWidth, _backHeight) = ((int)Pad(_panel.Width), (int)Pad(_panel.Height));
        _decodeThread = new Thread(DecodeLoop) { IsBackground = true, Name = "Lumio decode", Priority = ThreadPriority.AboveNormal };
        _finishThread = new Thread(FinishLoop) { IsBackground = true, Name = "Lumio finish", Priority = ThreadPriority.AboveNormal };
        _renderThread = new Thread(RenderLoop) { IsBackground = true, Name = "Lumio present", Priority = ThreadPriority.Highest };
        _decodeThread.Start();
        _finishThread.Start();
        _renderThread.Start();
    }

    private static uint Pad(int size) => (uint)((Math.Max(size, 1) + Granularity - 1) / Granularity * Granularity);

    public RenderStats Stats
    {
        get
        {
            lock (_statsGate)
            {
                var stale = Clock.Now - _fpsSince > Clock.Frequency * 3 / 2;
                return new RenderStats(_decodeMs, _waitMs, stale ? 0 : _fps, Interlocked.Read(ref _dropped), _hardware, _decoderName);
            }
        }
    }

    public ScaleMode Scale
    {
        get => _scale;
        set
        {
            _scale = value;
            _layoutChanged = true;
            Signal(_show);
        }
    }

    public void Resize(int pixelWidth, int pixelHeight, float scaleX, float scaleY)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0) return;
        lock (_slotGate) _panel = (Math.Min(pixelWidth, 16384), Math.Min(pixelHeight, 16384), scaleX > 0 ? scaleX : 1, scaleY > 0 ? scaleY : 1);
        _layoutChanged = true;
        Signal(_show);
    }

    public void Configure(VideoFormat format)
    {
        lock (_queueGate)
        {
            _codec = format.Codec;
            _reconfigured = true;
            _needKey = true;
            RecycleAll();
            _overflowBefore = false;
            _raisedBefore = false;
            _keyRequestedBefore = false;
            _decodeAverageTicks = 0;
        }

        Signal(_work);
    }

    public void Submit(ReadOnlySpan<byte> frame, bool keyFrame, long receivedTicks)
    {
        if (frame.IsEmpty || _disposed) return;
        var accepted = false;
        var request = false;
        var overload = 0.0;
        var now = Clock.Now;
        lock (_queueGate)
        {
            if (_needKey && !keyFrame)
            {
                Interlocked.Increment(ref _dropped);
                // Still waiting for the key frame a request has asked for. Pictures keep arriving at the source
                // rate, so asking again here is what keeps a stalled stream from staying stalled, and it is what
                // limits requests to one every 250 ms.
                if (!_keyRequestedBefore || now - _lastKeyRequestTicks >= Clock.FromMs(250))
                {
                    _keyRequestedBefore = true;
                    _lastKeyRequestTicks = now;
                    request = true;
                }
            }
            else if (keyFrame)
            {
                // A key frame starts the chain anew; pictures that waited before it are not needed any more.
                RecycleAll();
                _needKey = false;
                accepted = true;
            }
            // A short queue is ordinary jitter: up to QueueMinPictures pictures may always wait, whatever their
            // age. Only when more than that are waiting and the oldest has been waiting for longer than
            // QueueLimitMs is the queue emptied.
            else if (_queue.Count > QueueMinPictures && Clock.Ms(now - _queue.Peek().Received) > QueueLimitMs)
            {
                // The oldest waiting picture is older than a remote viewer should feel. Waiting any longer only
                // adds delay, so the queue is emptied and the stream starts again from a key frame. Pictures that
                // already went to the decoder are still shown, which is why up to three may always wait.
                RecycleAll();
                Interlocked.Increment(ref _dropped);
                Interlocked.Increment(ref _queueOverflows);
                _needKey = true;
                if (!_keyRequestedBefore || now - _lastKeyRequestTicks >= Clock.FromMs(250))
                {
                    _keyRequestedBefore = true;
                    _lastKeyRequestTicks = now;
                    request = true;
                }

                overload = RegisterOverflow(now);
            }
            else accepted = true;

            if (accepted)
            {
                var packet = _spare.Count > 0 ? _spare.Pop() : new Packet();
                if (packet.Data.Length < frame.Length) packet.Data = new byte[frame.Length];
                frame.CopyTo(packet.Data);
                (packet.Length, packet.Key, packet.Received) = (frame.Length, keyFrame, receivedTicks);
                _queue.Enqueue(packet);
            }
        }

        if (request)
        {
            MediaLog.Info("Decoder overloaded, asking for a key frame");
            NeedKeyFrame?.Invoke();
        }
        if (accepted) Signal(_work);
        // After the key-frame request has gone out, so a handler that reacts by lowering the source rate
        // has all requests of this overflow already counted.
        if (overload > 0) Overloaded?.Invoke(overload);
    }

    /// <summary>
    /// Book-keeping of an overflow. A single stall raises nothing; when two overflows fall within two seconds
    /// the decoder is too slow for the rate it is fed with. The sustained rate is then reported, and at most
    /// once every three seconds. Returns 0 when no report is due.
    /// </summary>
    private double RegisterOverflow(long now) // under _queueGate
    {
        var sustained = _overflowBefore && now - _lastOverflowTicks <= Clock.FromMs(2000);
        _overflowBefore = true;
        _lastOverflowTicks = now;
        if (!sustained) return 0;
        if (_raisedBefore && now - _lastRaiseTicks < Clock.FromMs(3000)) return 0;
        _raisedBefore = true;
        _lastRaiseTicks = now;
        var throughput = _decodeAverageTicks > 0 ? Clock.Frequency / _decodeAverageTicks : 120;
        var wanted = throughput * 0.9;
        foreach (var rate in SustainableRates)
            if (wanted >= rate) return rate;
        return SustainableRates[^1];
    }

    /// <summary>Gives up every packet that is still waiting for the decoder.</summary>
    private void RecycleAll() // under _queueGate
    {
        Interlocked.Add(ref _dropped, _queue.Count);
        while (_queue.Count > 0) _spare.Push(_queue.Dequeue());
    }

    private void DecodeLoop()
    {
        using var mmcss = new MmcssScope("Playback", 1);
        using var waiter = new PreciseWaiter();
        VideoDecoder? decoder = null;
        var softwareOnly = !_allowHardware;
        var failures = 0;
        try
        {
            while (true)
            {
                if (WaitHandle.WaitAny(_decodeWaits ??= [_stop, _work]) == 0) return;
                while (true)
                {
                    Packet packet;
                    bool renew;
                    VideoCodec codec;
                    lock (_queueGate)
                    {
                        if (_queue.Count == 0) break;
                        packet = _queue.Dequeue();
                        (codec, renew) = (_codec, _reconfigured);
                        _reconfigured = false;
                    }

                    try
                    {
                        if (decoder != null && decoder.Codec != codec)
                        {
                            Retire(decoder);
                            decoder = null;
                            softwareOnly = !_allowHardware;
                            failures = 0;
                        }

                        decoder ??= new VideoDecoder(_gpu, codec, !softwareOnly);
                        if (renew) lock (_decoderGate) decoder.Flush();
                        var start = Clock.Now;
                        // The packet buffer goes back to the pool for the next Submit as soon as the decoder has
                        // taken the data, so its arrival time has to be kept before that happens.
                        var received = packet.Received;
                        // Starting the decoder on this picture and picking its result up again are two steps: while
                        // the finishing thread converts the previous picture, this thread already decodes the next.
                        decoder.Submit(packet.Data.AsSpan(0, packet.Length), packet.Key);
                        lock (_queueGate) _spare.Push(packet);
                        // Simulates a slower graphics card for the bench: the decoder alone takes this long.
                        if (_simulatedDecodeTicks > 0) waiter.Sleep(start + _simulatedDecodeTicks);
                        var picked = decoder.PickUp();
                        var finished = Clock.Now;
                        lock (_queueGate)
                        {
                            // How long one picture took to decode is the measure of what this machine can sustain.
                            var took = (double)(finished - start);
                            _decodeAverageTicks = _decodeAverageTicks <= 0 ? took : _decodeAverageTicks + (took - _decodeAverageTicks) * 0.15;
                        }
                        if (picked) HandOff(decoder, received, start);
                        _decoderName = decoder.Name;
                        _hardware = decoder.Hardware;
                        failures = 0;
                    }
                    catch (Exception ex) when (ex is FfmpegException or NotSupportedException or SharpGen.Runtime.SharpGenException)
                    {
                        if (_gpu.Removed) throw;
                        MediaLog.Warn("Decoding failed", ex);
                        Interlocked.Increment(ref _dropped);
                        if (++failures >= 3 && decoder is { Hardware: true })
                        {
                            MediaLog.Warn("Hardware decoder keeps failing, switching to the CPU");
                            softwareOnly = true;
                            Retire(decoder);
                            decoder = null;
                        }
                        else if (decoder != null)
                        {
                            lock (_decoderGate) decoder.Flush();
                        }

                        lock (_queueGate)
                        {
                            _needKey = true;
                            RecycleAll();
                        }

                        NeedKeyFrame?.Invoke();
                    }
                }
            }
        }
        catch (Exception ex) { Fail("Decode thread", ex); }
        finally
        {
            if (decoder != null) Retire(decoder);
        }
    }

    private WaitHandle[]? _decodeWaits;

    /// <summary>Hands a decoded picture over to the finishing thread; if one is still waiting there, the newer wins.</summary>
    private void HandOff(VideoDecoder decoder, long received, long start)
    {
        var (width, height) = decoder.Size;
        var frame = VideoDecoder.AllocatePicture();
        decoder.MovePicture(frame);
        var item = new Decoded { Decoder = decoder, Frame = frame, Width = width, Height = height, Received = received, DecodeStart = start };
        lock (_finishGate)
        {
            if (_pending != null)
            {
                Interlocked.Increment(ref _dropped);
                _pending.Dispose();
            }

            _pending = item;
        }

        Signal(_finishWork);
    }

    /// <summary>Takes a decoder out of use: a picture of it still waiting to be finished is dropped first.</summary>
    private void Retire(VideoDecoder decoder)
    {
        lock (_decoderGate)
        {
            lock (_finishGate)
            {
                if (_pending != null && ReferenceEquals(_pending.Decoder, decoder))
                {
                    Interlocked.Increment(ref _dropped);
                    _pending.Dispose();
                    _pending = null;
                }
            }

            decoder.Dispose();
        }
    }

    /// <summary>Converts and publishes the pictures the decoder hands over, one after another on its own thread.</summary>
    private void FinishLoop()
    {
        using var mmcss = new MmcssScope("Playback", 1);
        try
        {
            while (true)
            {
                if (WaitHandle.WaitAny(_finishWaits ??= [_stop, _finishWork]) == 0) return;
                while (true)
                {
                    Decoded? item;
                    lock (_decoderGate)
                    {
                        lock (_finishGate)
                        {
                            item = _pending;
                            _pending = null;
                        }

                        if (item == null) break;
                        try { Publish(item); }
                        finally { item.Dispose(); }
                    }
                }
            }
        }
        catch (Exception ex) { Fail("Finish thread", ex); }
    }

    private WaitHandle[]? _finishWaits;

    private void Publish(Decoded item)
    {
        Slot slot;
        int index;
        lock (_slotGate)
        {
            if (_coming.Count == _slots.Length - 1)
            {
                // The display takes nothing, a hidden window for example. Or the graphics card is that far behind: then the oldest
                // is the picture that is waited for, and it must stay or nothing would ever be shown.
                _coming.RemoveAt(_sync.Reached(_slots[_coming[1]].Mark) ? 0 : 1);
                Interlocked.Increment(ref _dropped);
            }

            index = 0;
            while (index == _shown || _coming.Contains(index)) index++;
            slot = _slots[index];
        }

        if (slot.Picture == null || slot.Picture.Width != item.Width || slot.Picture.Height != item.Height)
        {
            slot.Picture?.Dispose();
            slot.Picture = new GpuPicture(_gpu, item.Width, item.Height, Format.B8G8R8A8_UNorm);
        }

        item.Decoder!.Draw(item.Frame, slot.Picture.Rtv);
        (slot.Received, slot.DecodeStart, slot.Decoded) = (item.Received, item.DecodeStart, 0);
        slot.Mark = _sync.Mark();
        var resized = false;
        lock (_slotGate)
        {
            _coming.Add(index);
            var gap = _lastArrival == 0 ? 0 : Clock.Ms(item.Received - _lastArrival);
            _lastArrival = item.Received;
            if (gap >= 100) _arrivalMs = _jitterMs = 0;
            else if (gap > 0)
            {
                _arrivalMs = _arrivalMs <= 0 ? gap : _arrivalMs + (gap - _arrivalMs) * 0.05;
                _jitterMs += (Math.Abs(gap - _arrivalMs) - _jitterMs) * 0.03;
            }
            if (_video != (item.Width, item.Height))
            {
                _video = (item.Width, item.Height);
                _layoutChanged = resized = true;
            }
        }

        Signal(_show);
        if (resized) VideoSizeChanged?.Invoke(item.Width, item.Height);
    }

    private void RenderLoop()
    {
        using var mmcss = new MmcssScope("Playback", 2);
        using var waiter = new PreciseWaiter();
        try
        {
            var stop = _stop.SafeWaitHandle.DangerousGetHandle();
            var show = _show.SafeWaitHandle.DangerousGetHandle();
            long period = Clock.FromMs(8), periodRead = 0;
            while (true)
            {
                // First the display must be ready to take a picture, then the newest one is chosen.
                // A window that is not visible may never signal, hence the limit.
                if (waiter.Wait([stop, _latency], Clock.Now + Clock.FromMs(100)) == 0) return;
                var refresh = Clock.Now;
                if (refresh - periodRead > Clock.Frequency) (period, periodRead) = (_displayHz is >= 20 and <= 1000 ? Clock.Frequency / _displayHz : RefreshTicks(), refresh);
                // What is presented after this moment misses the refresh.
                var last = refresh + period - Clock.FromMs(3);
                var layout = false;
                int index, skipped;
                while (true)
                {
                    // Taken back before the new size is read, so that a change in this moment is not lost.
                    if (_layoutChanged) { _layoutChanged = false; layout = true; }
                    index = Choose(Clock.Now < last, out var next, out skipped);
                    if (index >= 0 || layout) break;
                    if (next >= 0)
                    {
                        // Until this picture is finished; the newest one only as long as it can still make it.
                        var limit = Clock.Now < last ? last : Clock.Now + Clock.FromMs(200);
                        if (!_sync.Wait(_slots[next].Mark, limit, waiter, stop) && limit != last) MediaLog.Warn("The GPU needed more than 200 ms for a picture");
                        if (_disposed) return;
                    }
                    else if (waiter.Wait([stop, show], Clock.Now + Clock.Frequency) == 0) return;
                }

                Slot? slot = null;
                lock (_slotGate)
                {
                    if (_shown >= 0) slot = _slots[_shown];
                }

                var fresh = index >= 0;
                Draw(slot, layout);
                var r = _chain.Present(0, PresentFlags.None);
                if (r == DxgiResult.DeviceRemoved || r == DxgiResult.DeviceReset) r.CheckError();
                if (r.Failure) MediaLog.Debug($"Present: {r.Code:X8}");
                if (fresh)
                {
                    Account(slot!);
                    double arrival, jitter;
                    lock (_slotGate) (arrival, jitter) = (_arrivalMs, _jitterMs);
                    _policy.Shown(Clock.Ms(Clock.Now), skipped, arrival, jitter, Clock.Ms(period));
                }
            }
        }
        catch (Exception ex) { Fail("Present thread", ex); }
    }

    /// <summary>
    /// The picture for this refresh, or -1 when it has to be waited for: then <paramref name="next"/> tells for which one, or is -1
    /// too when none is on its way. See <see cref="ShowPolicy"/>.
    /// </summary>
    /// <param name="time">There is time left to wait for a newer picture.</param>
    private int Choose(bool time, out int next, out int skipped)
    {
        lock (_slotGate)
        {
            var finished = 0;
            while (finished < _coming.Count && _sync.Reached(_slots[_coming[finished]].Mark))
            {
                var slot = _slots[_coming[finished++]];
                if (slot.Decoded == 0) slot.Decoded = Clock.Now;
            }

            skipped = 0;
            var even = ForceShow == 2 || ForceShow == 0 && !_lowestDelay && _policy.Even;
            // A finished picture is there, but a newer one may still make it.
            var newer = !even && time && finished < _coming.Count;
            if (finished == 0 || newer)
            {
                next = _coming.Count == 0 ? -1 : newer ? _coming[^1] : _coming[0];
                return -1;
            }

            next = -1;
            skipped = ShowPolicy.Pick(finished, even);
            var chosen = _coming[skipped];
            Interlocked.Add(ref _dropped, skipped);
            _coming.RemoveRange(0, skipped + 1);
            _shown = chosen; // under the same lock, else Publish could take this slot for a free one
            return chosen;
        }
    }

    /// <summary>Time from one refresh to the next as Windows tells it for the whole desktop; used while the monitor is not known.</summary>
    internal static unsafe long RefreshTicks()
    {
        // DWM_TIMING_INFO, packed: size, rateRefresh (2 x 4 bytes), qpcRefreshPeriod, ...
        var info = stackalloc byte[TimingInfoSize];
        *(uint*)info = TimingInfoSize;
        var ticks = DwmGetCompositionTimingInfo(0, info) == 0 ? *(long*)(info + 12) : 0;
        return ticks > Clock.FromMs(1.5) && ticks < Clock.FromMs(50) ? ticks : Clock.FromMs(8.3);
    }

    private const int TimingInfoSize = 292;
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] private static extern unsafe int DwmGetCompositionTimingInfo(nint window, byte* info);

    private void Fail(string where, Exception ex)
    {
        if (_disposed) return;
        MediaLog.Error(where, ex);
        _disposed = true;
        DeviceLost?.Invoke();
    }

    private void Account(Slot slot)
    {
        var now = Clock.Now;
        Timing?.Invoke(new PresentTiming(slot.Received, slot.DecodeStart, slot.Decoded, now));
        lock (_statsGate)
        {
            static double Blend(double old, double value) => old == 0 ? value : old + (value - old) * 0.1;
            // From arrival, so that waiting for the decoder is part of the number.
            _decodeMs = Blend(_decodeMs, Clock.Ms(slot.Decoded - slot.Received));
            _waitMs = Blend(_waitMs, Clock.Ms(now - slot.Decoded));
            _fpsFrames++;
            var span = now - _fpsSince;
            if (span >= Clock.Frequency / 2)
            {
                _fps = _fpsFrames * (double)Clock.Frequency / span;
                _fpsFrames = 0;
                _fpsSince = now;
            }
        }

        if (_firstDone) return;
        _firstDone = true;
        FirstFrame?.Invoke();
    }

    private void Draw(Slot? slot, bool layout)
    {
        (int Width, int Height, float ScaleX, float ScaleY) panel;
        lock (_slotGate) panel = _panel;
        using var _ = _gpu.Exclusive();
        if (layout)
        {
            if (panel.Width > _backWidth || panel.Height > _backHeight || _backWidth > panel.Width + 4 * Granularity || _backHeight > panel.Height + 4 * Granularity)
            {
                // Buffers are larger than the panel, so dragging a window edge seldom needs new ones.
                _back?.Dispose();
                _back = null;
                _gpu.Context.ClearState();
                _gpu.Context.Flush();
                (_backWidth, _backHeight) = ((int)Pad(panel.Width), (int)Pad(panel.Height));
                _chain.ResizeBuffers(3, (uint)_backWidth, (uint)_backHeight, Format.B8G8R8A8_UNorm, SwapChainFlags.FrameLatencyWaitableObject).CheckError();
            }

            _chain.SetSourceSize((uint)panel.Width, (uint)panel.Height);
            // A composition swap chain stretches the source area over the whole buffer. Undo that, or the picture is
            // too large by the padding (1.2 times for a panel of 2136 pixels in a buffer of 2560) and cut off.
            _chain.MatrixTransform = Matrix3x2.CreateScale(
                (float)panel.Width / _backWidth / panel.ScaleX, (float)panel.Height / _backHeight / panel.ScaleY);
        }

        if (_back == null)
        {
            using var buffer = _chain.GetBuffer<ID3D11Texture2D>(0); // flip model: buffer 0 is always the one to draw into
            _back = _gpu.Device.CreateRenderTargetView(buffer);
        }

        _gpu.Context.ClearRenderTargetView(_back, new Vortice.Mathematics.Color4(0, 0, 0, 1));
        if (slot?.Picture is not { } picture) return;
        var (part, to) = Layout(panel.Width, panel.Height, picture.Width, picture.Height, _scale);
        if (to.Width <= 0 || to.Height <= 0) return;
        _gpu.Passes.Begin();
        _resampler.Draw(picture.Srv, picture.Width, picture.Height, part, _back, to);
        _gpu.Passes.End();
    }

    /// <summary>Which part of the picture goes to which rectangle of the panel.</summary>
    internal static (RectF Part, Rect To) Layout(int panelWidth, int panelHeight, int width, int height, ScaleMode mode)
    {
        if (width <= 0 || height <= 0) return default;
        var scale = mode switch
        {
            ScaleMode.Actual => 1.0,
            ScaleMode.Fill => Math.Max((double)panelWidth / width, (double)panelHeight / height),
            _ => Math.Min((double)panelWidth / width, (double)panelHeight / height)
        };
        int fullWidth = Math.Max(1, (int)Math.Round(width * scale)), fullHeight = Math.Max(1, (int)Math.Round(height * scale));
        int w = Math.Min(fullWidth, panelWidth), h = Math.Min(fullHeight, panelHeight);
        float partWidth = (float)(w * (double)width / fullWidth), partHeight = (float)(h * (double)height / fullHeight);
        float x = (width - partWidth) / 2, y = (height - partHeight) / 2;
        if (fullWidth == width) x = MathF.Floor(x); // unscaled pictures stay on whole texels
        if (fullHeight == height) y = MathF.Floor(y);
        return (new RectF(x, y, partWidth, partHeight), new Rect((panelWidth - w) / 2, (panelHeight - h) / 2, w, h));
    }

    public bool TryMap(double x, double y, out double u, out double v)
    {
        (int Width, int Height, float ScaleX, float ScaleY) panel;
        (int Width, int Height) video;
        lock (_slotGate) (panel, video) = (_panel, _video);
        u = v = 0;
        var (part, to) = Layout(panel.Width, panel.Height, video.Width, video.Height, _scale);
        if (to.Width <= 0 || to.Height <= 0) return false;
        double px = (x - to.X) / to.Width, py = (y - to.Y) / to.Height;
        u = Math.Clamp((part.X + Math.Clamp(px, 0, 1) * part.Width) / video.Width, 0, 1);
        v = Math.Clamp((part.Y + Math.Clamp(py, 0, 1) * part.Height) / video.Height, 0, 1);
        return px is >= 0 and <= 1 && py is >= 0 and <= 1;
    }

    public unsafe byte[]? Snapshot()
    {
        if (_disposed) return null;
        int width, height;
        ID3D11Texture2D staging;
        try
        {
            lock (_slotGate)
            {
                if (_shown < 0 || _slots[_shown].Picture is not { } picture) return null;
                (width, height) = (picture.Width, picture.Height);
                staging = _gpu.CreateTexture(width, height, Format.B8G8R8A8_UNorm, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
                _gpu.Context.CopyResource(staging, picture.Texture);
            }

            using (staging)
            {
                var pixels = new byte[width * height * 4];
                var map = _gpu.Context.Map(staging, 0, MapMode.Read);
                try
                {
                    for (var row = 0; row < height; row++)
                        new ReadOnlySpan<byte>((byte*)map.DataPointer + row * map.RowPitch, width * 4).CopyTo(pixels.AsSpan(row * width * 4));
                }
                finally { _gpu.Context.Unmap(staging, 0); }

                return Png.Encode(pixels, width, height, width * 4, false);
            }
        }
        catch (SharpGen.Runtime.SharpGenException ex)
        {
            MediaLog.Warn("Snapshot", ex);
            return null;
        }
    }

    /// <summary>What the last presented back buffer looks like is not readable after a flip, so tests draw into their own target.</summary>
    internal unsafe byte[] RenderForTest(int panelWidth, int panelHeight, ScaleMode mode)
    {
        using var target = new GpuPicture(_gpu, panelWidth, panelHeight, Format.B8G8R8A8_UNorm);
        using var staging = _gpu.CreateTexture(panelWidth, panelHeight, Format.B8G8R8A8_UNorm, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        lock (_slotGate)
        using (_gpu.Exclusive())
        {
            var picture = _slots[_shown].Picture!;
            _gpu.Context.ClearRenderTargetView(target.Rtv, new Vortice.Mathematics.Color4(0, 0, 0, 1));
            var (part, to) = Layout(panelWidth, panelHeight, picture.Width, picture.Height, mode);
            _gpu.Passes.Begin();
            _resampler.Draw(picture.Srv, picture.Width, picture.Height, part, target.Rtv, to);
            _gpu.Passes.End();
            _gpu.Context.CopyResource(staging, target.Texture);
        }

        var pixels = new byte[panelWidth * panelHeight * 4];
        var map = _gpu.Context.Map(staging, 0, MapMode.Read);
        for (var row = 0; row < panelHeight; row++)
            new ReadOnlySpan<byte>((byte*)map.DataPointer + row * map.RowPitch, panelWidth * 4).CopyTo(pixels.AsSpan(row * panelWidth * 4));
        _gpu.Context.Unmap(staging, 0);
        return pixels;
    }

    /// <summary>Events may be raised by callers that race with Dispose.</summary>
    private void Signal(EventWaitHandle handle)
    {
        try { handle.Set(); }
        catch (ObjectDisposedException) when (_disposed) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _generation, -1) == -1) return;
        _disposed = true;
        _stop.Set();
        if (Thread.CurrentThread != _decodeThread) _decodeThread.Join();
        if (Thread.CurrentThread != _finishThread) _finishThread.Join();
        if (Thread.CurrentThread != _renderThread) _renderThread.Join();
        lock (_finishGate)
        {
            _pending?.Dispose();
            _pending = null;
        }

        lock (_queueGate)
        {
            while (_queue.Count > 0) _spare.Push(_queue.Dequeue());
        }

        lock (_slotGate)
        {
            foreach (var s in _slots) s.Dispose();
            _shown = -1;
            _coming.Clear();
        }

        _back?.Dispose();
        _resampler.Dispose();
        CloseHandle(_latency);
        _chain.Dispose();
        _sync.Dispose();
        _gpu.Dispose();
        _work.Dispose();
        _show.Dispose();
        _finishWork.Dispose();
        _stop.Dispose();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
