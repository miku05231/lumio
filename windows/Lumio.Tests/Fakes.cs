using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using Lumio.Core;

namespace Lumio.Tests;

/// <summary>Deterministic fake picture: a 24 byte header plus a pattern derived from the frame number.</summary>
public static class FakeFrame
{
    public const int HeaderSize = 24;
    public const uint Magic = 0x4C4D4631; // "LMF1"

    static ulong Seed(uint index) => (0x9E3779B97F4A7C15UL ^ ((ulong)index * 0xBF58476D1CE4E5B9UL)) | 1UL;
    static ulong Next(ulong x) { x ^= x << 13; x ^= x >> 7; x ^= x << 17; return x; }

    public static void Fill(Span<byte> data, uint index, bool key, long captureTicks)
    {
        if (data.Length < HeaderSize) throw new ArgumentException("frame too small");
        BinaryPrimitives.WriteUInt32BigEndian(data, Magic);
        BinaryPrimitives.WriteUInt32BigEndian(data[4..], index);
        BinaryPrimitives.WriteInt64BigEndian(data[8..], captureTicks);
        data[16] = key ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(data[17..], (uint)data.Length);
        data[21] = 0xD5; data[22] = 0x1A; data[23] = 0x00;
        ulong s = Seed(index);
        int i = HeaderSize;
        for (; i + 8 <= data.Length; i += 8) { s = Next(s); BinaryPrimitives.WriteUInt64LittleEndian(data[i..], s); }
        if (i < data.Length) { s = Next(s); for (int k = 0; i < data.Length; i++, k++) data[i] = (byte)(s >> (8 * k)); }
    }

    public static bool TryRead(ReadOnlySpan<byte> data, out uint index, out bool key, out long captureTicks, out string? problem)
    {
        index = 0; key = false; captureTicks = 0; problem = null;
        if (data.Length < HeaderSize) { problem = "short frame"; return false; }
        if (BinaryPrimitives.ReadUInt32BigEndian(data) != Magic) { problem = "magic"; return false; }
        index = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        captureTicks = BinaryPrimitives.ReadInt64BigEndian(data[8..]);
        byte k = data[16];
        if (k > 1) { problem = "key flag"; return false; }
        key = k == 1;
        if (BinaryPrimitives.ReadUInt32BigEndian(data[17..]) != (uint)data.Length || data[21] != 0xD5 || data[22] != 0x1A || data[23] != 0x00) { problem = "header fields"; return false; }
        ulong s = Seed(index);
        int i = HeaderSize;
        for (; i + 8 <= data.Length; i += 8)
        {
            s = Next(s);
            if (BinaryPrimitives.ReadUInt64LittleEndian(data[i..]) != s) { problem = $"pattern at {i}"; return false; }
        }
        if (i < data.Length)
        {
            s = Next(s);
            for (int m = 0; i < data.Length; i++, m++) if (data[i] != (byte)(s >> (8 * m))) { problem = $"tail at {i}"; return false; }
        }
        return true;
    }
}

public sealed class FakeDisplayService : IDisplayService
{
    readonly object _gate = new();
    readonly List<DisplayInfo> _displays;
    readonly List<Exception> _errors = new();

    public FakeDisplayService(params DisplayInfo[] displays)
    {
        _displays = displays.Length > 0
            ? displays.ToList()
            : [new DisplayInfo("d1", "Main screen", 1920, 1080, 60, true, false) { Left = 0, Top = 0 }, new DisplayInfo("d2", "Second screen", 1280, 720, 60, false, false) { Left = 1920, Top = 0 }];
    }

    public VirtualDisplayState VirtualDisplay { get; set; } = VirtualDisplayState.Ready;
    public event Action? Changed;
    public int Created, Disposed, ActiveLeases;
    public string? LastCreatedId;
    public bool FailCreate;

    public IReadOnlyList<DisplayInfo> GetDisplays() { lock (_gate) return _displays.ToArray(); }

    public void SetDisplays(params DisplayInfo[] displays)
    {
        lock (_gate) { _displays.Clear(); _displays.AddRange(displays); }
        RaiseChanged();
    }

    public void RaiseChanged()
    {
        Action? h; lock (_gate) h = Changed;
        if (h == null) return;
        foreach (Action a in h.GetInvocationList())
        {
            try { a(); } catch (Exception e) { lock (_gate) _errors.Add(e); }
        }
    }

    public Exception[] Errors { get { lock (_gate) return _errors.ToArray(); } }

    public Task<IDisplayLease> CreateVirtualAsync(int width, int height, int hz, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (FailCreate) throw new InvalidOperationException("fake virtual display failed");
        DisplayInfo d;
        lock (_gate)
        {
            Created++;
            d = new DisplayInfo("virtual-" + Created, "Virtual " + Created, width, height, hz, false, true) { Left = 0, Top = 0 };
            _displays.Add(d);
            ActiveLeases++;
            LastCreatedId = d.Id;
        }
        return Task.FromResult<IDisplayLease>(new Lease(this, d));
    }

    sealed class Lease(FakeDisplayService service, DisplayInfo display) : IDisplayLease
    {
        int _disposed;
        public DisplayInfo Display => display;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (service._gate) { service.Disposed++; service.ActiveLeases--; service._displays.RemoveAll(d => d.Id == display.Id); }
            service.RaiseChanged();
        }
    }
}

public enum InputOp { Target, PointerAbsolute, PointerRelative, Button, Wheel, Key, Text, Touch, Gamepad, ReleaseAll, Dispose }

public sealed record InputCall(InputOp Op, int A = 0, int B = 0, int C = 0, double U = 0, double V = 0, double P = 0, PadState Pad = default, string? Text = null)
{
    public override string ToString() => $"{Op}({A},{B},{C},{U:F4},{V:F4},{P:F4},{Pad},{Text})";
}

public sealed class FakeInputLog
{
    readonly object _gate = new();
    readonly List<FakeInputSink> _sinks = new();
    int _next;

    public FakeInputSink Create()
    {
        var s = new FakeInputSink(this, Interlocked.Increment(ref _next));
        lock (_gate) _sinks.Add(s);
        return s;
    }

    public IReadOnlyList<FakeInputSink> Sinks { get { lock (_gate) return _sinks.ToArray(); } }

    /// <summary>Every event applied to any sink, without target changes and disposal.</summary>
    public List<InputCall> Events()
    {
        var r = new List<InputCall>();
        foreach (var s in Sinks) foreach (var c in s.Snapshot()) if (c.Op != InputOp.Target && c.Op != InputOp.Dispose) r.Add(c);
        return r;
    }

    public List<InputCall> AllCalls()
    {
        var r = new List<InputCall>();
        foreach (var s in Sinks) r.AddRange(s.Snapshot());
        return r;
    }
}

public sealed class FakeInputSink : IInputSink
{
    readonly object _gate = new();
    readonly List<InputCall> _calls = new();
    public int Id { get; }
    public bool IsDisposed { get; private set; }
    public DisplayInfo? Target { get; private set; }
    public event Action<int, ushort, ushort>? Rumble;

    internal FakeInputSink(FakeInputLog owner, int id) { Id = id; }

    void Add(InputCall c) { lock (_gate) _calls.Add(c); }
    public InputCall[] Snapshot() { lock (_gate) return _calls.ToArray(); }
    public void SetTarget(DisplayInfo display) { lock (_gate) { Target = display; _calls.Add(new InputCall(InputOp.Target, Text: display.Id)); } }
    public void PointerAbsolute(double u, double v) => Add(new(InputOp.PointerAbsolute, U: u, V: v));
    public void PointerRelative(int dx, int dy) => Add(new(InputOp.PointerRelative, A: dx, B: dy));
    public void Button(int button, bool down) => Add(new(InputOp.Button, A: button, B: down ? 1 : 0));
    public void Wheel(int vertical, int horizontal) => Add(new(InputOp.Wheel, A: vertical, B: horizontal));
    public void Key(ushort virtualKey, ushort scanCode, bool down) => Add(new(InputOp.Key, A: virtualKey, B: scanCode, C: down ? 1 : 0));
    public void Text(string text) => Add(new(InputOp.Text, Text: text));
    public void Touch(int pointer, TouchPhase phase, double u, double v, double pressure) => Add(new(InputOp.Touch, A: pointer, B: (int)phase, U: u, V: v, P: pressure));
    public void Gamepad(int pad, in PadState state) => Add(new(InputOp.Gamepad, A: pad, Pad: state));
    public void ReleaseAll() => Add(new(InputOp.ReleaseAll));
    public void Dispose() { lock (_gate) { if (IsDisposed) return; IsDisposed = true; _calls.Add(new(InputOp.Dispose)); } }
    public void RaiseRumble(int pad, ushort low, ushort high) => Rumble?.Invoke(pad, low, high);
}

public sealed class FakePrivacyTracker
{
    readonly object _gate = new();
    readonly List<Screen> _screens = new();
    public int Created, Disposed;
    public bool LastOn;

    public IPrivacyScreen Create()
    {
        var s = new Screen(this);
        lock (_gate) { Created++; _screens.Add(s); }
        return s;
    }

    public bool[] States() { lock (_gate) return _screens.Select(s => s.On).ToArray(); }

    sealed class Screen(FakePrivacyTracker owner) : IPrivacyScreen
    {
        bool _on; int _disposed;
        public bool On
        {
            get { lock (owner._gate) return _on; }
            set { lock (owner._gate) { _on = value; owner.LastOn = value; } }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (owner._gate) { _on = false; owner.LastOn = false; owner.Disposed++; }
        }
    }
}

public sealed class FakePower : IPowerActions
{
    readonly object _gate = new();
    readonly List<string> _calls = new();
    public string[] Calls { get { lock (_gate) return _calls.ToArray(); } }
    public int Count { get { lock (_gate) return _calls.Count; } }
    void Add(string what) { lock (_gate) _calls.Add(what); }
    public void Lock() => Add("lock");
    public void Sleep() => Add("sleep");
    public void Restart() => Add("restart");
    public void Shutdown() => Add("shutdown");
    public void TaskManager() => Add("taskManager");
    public void ShowDesktop() => Add("desktop");
}

public sealed class FakeSpeakerMute : ISpeakerMute
{
    volatile bool _on;
    int _changes;
    public bool On
    {
        get => _on;
        set { _on = value; Interlocked.Increment(ref _changes); }
    }
    public int Changes => Volatile.Read(ref _changes);
}

public sealed class FakeClipboard : IClipboardBridge
{
    readonly object _gate = new();
    readonly List<string> _texts = new();
    readonly List<byte[]> _images = new();
    public event Action<string>? TextCopied;
    public event Action<byte[]>? ImageCopied;
    public string[] Texts { get { lock (_gate) return _texts.ToArray(); } }
    public byte[][] Images { get { lock (_gate) return _images.ToArray(); } }
    public string? LastText { get { lock (_gate) return _texts.Count == 0 ? null : _texts[^1]; } }
    public byte[]? LastImage { get { lock (_gate) return _images.Count == 0 ? null : _images[^1]; } }
    /// <summary>When true the bridge reports its own writes back, as a clipboard listener would.</summary>
    public volatile bool Echo;
    public void SetText(string text)
    {
        lock (_gate) _texts.Add(text);
        if (Echo) TextCopied?.Invoke(text);
    }
    public void SetPng(byte[] png)
    {
        lock (_gate) _images.Add(png.ToArray());
        if (Echo) ImageCopied?.Invoke(png.ToArray());
    }
    /// <summary>An application (or a clipboard manager echoing our own write) reports a copied text.</summary>
    public void RaiseText(string text) => TextCopied?.Invoke(text);
    public void RaiseImage(byte[] png) => ImageCopied?.Invoke(png.ToArray());
    public void Clear() { lock (_gate) { _texts.Clear(); _images.Clear(); } }
}

public sealed class FakeMediaFactory : IMediaFactory
{
    public readonly ConcurrentQueue<FakeVideoSource> Sources = new();
    public readonly ConcurrentQueue<FakePresenter> Presenters = new();
    public readonly ConcurrentQueue<FakeAudioSource> AudioSources = new();
    public readonly ConcurrentQueue<FakeAudioSink> AudioSinks = new();

    volatile IReadOnlyList<VideoCodec> _encoders = [VideoCodec.H264, VideoCodec.Hevc, VideoCodec.Av1];
    volatile IReadOnlyList<VideoCodec> _decoders = [VideoCodec.H264, VideoCodec.Hevc, VideoCodec.Av1];
    public IReadOnlyList<VideoCodec> EncoderCodecs { get => _encoders; set => _encoders = value; }
    public IReadOnlyList<VideoCodec> DecoderCodecs { get => _decoders; set => _decoders = value; }
    public volatile int FrameSize = 3000;
    public volatile int KeyInterval = 30;
    public volatile int AudioPacketSize = 80;
    public Exception? CreateVideoError;
    public bool FailAudio;
    int _nextStartFailures;
    /// <summary>How many times Start() of the next created source throws; the budget is consumed when the source is created.</summary>
    public int NextStartFailures { get => Volatile.Read(ref _nextStartFailures); set => Volatile.Write(ref _nextStartFailures, value); }
    public string NextStartFailureMessage = "fake capture start failed";
    int _frameCounter = -1;

    public uint NextFrameIndex() => unchecked((uint)Interlocked.Increment(ref _frameCounter));

    public IVideoSource CreateVideoSource(DisplayInfo display, VideoFormat wanted)
    {
        if (CreateVideoError != null) throw CreateVideoError;
        var s = new FakeVideoSource(this, display, wanted);
        int startFailures = Interlocked.Exchange(ref _nextStartFailures, 0);
        if (startFailures > 0) { s.StartFailuresRemaining = startFailures; s.StartFailureMessage = NextStartFailureMessage; }
        Sources.Enqueue(s);
        return s;
    }

    public IAudioSource CreateAudioSource()
    {
        if (FailAudio) throw new InvalidOperationException("fake audio capture is not available");
        var s = new FakeAudioSource(this);
        AudioSources.Enqueue(s);
        return s;
    }

    public IVideoPresenter CreatePresenter()
    {
        var p = new FakePresenter();
        Presenters.Enqueue(p);
        return p;
    }

    public IAudioSink CreateAudioSink()
    {
        var s = new FakeAudioSink();
        AudioSinks.Enqueue(s);
        return s;
    }

    public FakePresenter? LastPresenter => Presenters.LastOrDefault();
    public FakeVideoSource? LastSource => Sources.LastOrDefault();
    public FakeAudioSink? LastAudioSink => AudioSinks.LastOrDefault();
    public int ActiveSources => Sources.Count(s => !s.IsDisposed);
    public int ActiveAudioSources => AudioSources.Count(s => !s.IsDisposed);
}

public sealed class FakeVideoSource : IVideoSource
{
    int _stirred;
    public int Stirred => Volatile.Read(ref _stirred);
    public void Stir() => Interlocked.Increment(ref _stirred);
    readonly FakeMediaFactory _factory;
    readonly DisplayInfo _display;
    readonly PreciseWaiter _waiter = new();
    readonly ConcurrentQueue<Exception> _errors = new();
    readonly object _gate = new();
    VideoFormat _format;
    Thread? _thread;
    volatile bool _stop;
    volatile bool _started;
    int _state; // 0 new, 1 started, 2 disposed
    int _keyNext = 1;
    long _emitted;
    byte[] _buffer = new byte[4096];
    readonly List<int> _bitrates = new();
    readonly List<int> _fps = new();

    public int StartFailuresRemaining;
    public string StartFailureMessage = "fake capture start failed";
    public int DisposeDelayMs;

    public FakeVideoSource(FakeMediaFactory factory, DisplayInfo display, VideoFormat wanted)
    {
        _factory = factory;
        _display = display;
        _format = wanted;
    }

    public VideoFormat Format => Volatile.Read(ref _format);
    public string EncoderName => "Fake encoder";
    public bool ZeroCopy => false;
    public string DisplayId => _display.Id;
    public bool IsDisposed => Volatile.Read(ref _state) == 2;
    public bool IsStarted => _started;
    public long Emitted => Interlocked.Read(ref _emitted);
    public int KeyRequests;
    public bool CursorInPicture;
    public int FpsCalls => _fps.Count;
    public int[] Bitrates { get { lock (_gate) return _bitrates.ToArray(); } }
    public int[] FpsValues { get { lock (_gate) return _fps.ToArray(); } }
    public Exception[] Errors => _errors.ToArray();

    /// <summary>Like the real encoder, take a new frame rate or bitrate on the encoder thread only: the wish is
    /// recorded and the encoder's own Format stays at the old value until AdoptDeferred is called.</summary>
    public bool DeferNegotiation;
    int _pendingFps, _pendingBitrate;

    public event EncodedVideoHandler? Encoded;
    public event Action<VideoFormat>? FormatChanged;
    public event Action<CursorShape>? CursorChanged;
    public event Action<Exception>? Faulted;

    void Loop()
    {
        long next = Clock.Now;
        while (!_stop)
        {
            if (_waiter.Wait(next) && _stop) break;
            long now = Clock.Now;
            if (now < next) continue;
            VideoFormat f = Format;
            long period = Math.Max(1, Clock.Frequency / Math.Max(1, f.Fps));
            next += period;
            if (next < now - period) next = now;
            int size = Math.Max(FakeFrame.HeaderSize, _factory.FrameSize);
            if (_buffer.Length < size) _buffer = new byte[size];
            uint index = _factory.NextFrameIndex();
            int keyEvery = Math.Max(1, _factory.KeyInterval);
            bool key = index == 0 || index % (uint)keyEvery == 0 || Interlocked.Exchange(ref _keyNext, 0) != 0;
            FakeFrame.Fill(_buffer.AsSpan(0, size), index, key, now);
            try { Encoded?.Invoke(new EncodedVideo(_buffer.AsSpan(0, size), key, now)); }
            catch (Exception e) { _errors.Enqueue(e); }
            Interlocked.Increment(ref _emitted);
        }
    }

    public void Start()
    {
        if (Volatile.Read(ref _state) != 0) return;
        if (StartFailuresRemaining > 0)
        {
            StartFailuresRemaining--;
            throw new InvalidOperationException(StartFailureMessage);
        }
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return;
        _stop = false;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Fake video source" };
        _started = true;
        _thread.Start();
    }

    public void RequestKeyFrame() { Interlocked.Exchange(ref _keyNext, 1); Interlocked.Increment(ref KeyRequests); }
    public void SetBitrate(int kbps)
    {
        lock (_gate)
        {
            _bitrates.Add(kbps);
            if (DeferNegotiation) _pendingBitrate = kbps;
            else _format = _format with { BitrateKbps = kbps };
        }
    }

    public void SetFps(int fps)
    {
        lock (_gate)
        {
            _fps.Add(fps);
            if (DeferNegotiation) _pendingFps = fps;
            else _format = _format with { Fps = fps };
        }
    }

    /// <summary>Test control: the encoder has caught up with the frame rate and bitrate it was asked for. No format event, as with the real encoder.</summary>
    public void AdoptDeferred()
    {
        lock (_gate)
        {
            if (_pendingFps > 0) _format = _format with { Fps = _pendingFps };
            if (_pendingBitrate > 0) _format = _format with { BitrateKbps = _pendingBitrate };
            _pendingFps = 0;
            _pendingBitrate = 0;
        }
    }

    public void SetCursorInPicture(bool on) { CursorInPicture = on; }

    /// <summary>Test control: the encoder switches to another format; the next frame is a key frame.</summary>
    public void ChangeFormat(VideoFormat format)
    {
        Interlocked.Exchange(ref _keyNext, 1);
        lock (_gate) _format = format;
        FormatChanged?.Invoke(format);
    }

    public void RaiseCursor(CursorShape shape) => CursorChanged?.Invoke(shape);
    public void RaiseFault(Exception error) => Faulted?.Invoke(error);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state, 2) == 2) return;
        _stop = true;
        _waiter.Set();
        var t = _thread;
        if (t != null && t != Thread.CurrentThread) t.Join(2500);
        _thread = null;
        _waiter.Dispose();
        if (DisposeDelayMs > 0) Thread.Sleep(DisposeDelayMs);
    }
}

public sealed class FakeAudioSource : IAudioSource
{
    readonly FakeMediaFactory _factory;
    readonly PreciseWaiter _waiter = new();
    readonly ConcurrentQueue<Exception> _errors = new();
    Thread? _thread;
    volatile bool _stop;
    int _started;
    long _emitted;

    public FakeAudioSource(FakeMediaFactory factory) { _factory = factory; }
    public long Emitted => Interlocked.Read(ref _emitted);
    public bool IsDisposed { get; private set; }
    public Exception[] Errors => _errors.ToArray();
    public event EncodedAudioHandler? Encoded;

    void Loop()
    {
        long next = Clock.Now;
        uint seq = 0;
        while (!_stop)
        {
            if (_waiter.Wait(next) && _stop) break;
            long now = Clock.Now;
            if (now < next) continue;
            next += Clock.FromMs(10);
            if (next < now - Clock.FromMs(20)) next = now;
            int n = Math.Max(5, _factory.AudioPacketSize);
            byte[] pkt = new byte[n];
            BinaryPrimitives.WriteUInt32BigEndian(pkt, seq);
            for (int i = 4; i < n; i++) pkt[i] = (byte)(seq * 31 + i);
            try { Encoded?.Invoke(pkt, now); }
            catch (Exception e) { _errors.Enqueue(e); }
            seq++;
            Interlocked.Increment(ref _emitted);
        }
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _stop = false;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Fake audio source" };
        _thread.Start();
    }

    public void Dispose()
    {
        _stop = true;
        _waiter.Set();
        var t = _thread;
        if (t != null && t != Thread.CurrentThread) t.Join(2500);
        _thread = null;
        _waiter.Dispose();
        IsDisposed = true;
    }
}

public sealed class FakeAudioSink : IAudioSink
{
    readonly object _gate = new();
    readonly List<(uint Sequence, byte[] Opus, long At)> _packets = new();
    public bool Muted { get; set; }
    public double Volume { get; set; } = 1;
    public double BufferMs => 30;
    public bool IsDisposed { get; private set; }
    public int Count { get { lock (_gate) return _packets.Count; } }
    public (uint Sequence, byte[] Opus, long At)[] Packets() { lock (_gate) return _packets.ToArray(); }
    public void Submit(uint sequence, ReadOnlySpan<byte> opus)
    {
        lock (_gate) _packets.Add((sequence, opus.ToArray(), Clock.Now));
    }
    public void Dispose() { lock (_gate) IsDisposed = true; }
}

public sealed class FakePresenter : IVideoPresenter, IDecodeLoad
{
    readonly object _gate = new();
    readonly List<VideoFormat> _configured = new();
    readonly List<uint> _frames = new();
    readonly List<double> _latencyMs = new();
    double _decodeMs, _renderWait, _fps;
    long _windowStart; int _windowCount; int _lastFrame = -1; bool _sawFrame;
    int _disposed;

    public event Action<int, int>? VideoSizeChanged;
    public event Action? FirstFrame;
    public event Action? NeedKeyFrame;
    public event Action<double>? Overloaded;
    public double QueueMs { get; set; }

    public IntPtr SwapChain => (IntPtr)0x4C554D49;
    public ScaleMode Scale { get; set; } = ScaleMode.Fit;
    public VideoFormat? Format { get; private set; }
    public int VideoWidth { get; private set; }
    public int VideoHeight { get; private set; }
    public long Submitted;
    public long Corrupt;
    public long MissingReference;
    public long AfterDispose;
    public long FirstFrameCount; // submissions seen; the event fires on the first one
    public long ConfigureCount;
    public int NeedKeyEvents;
    public int ResizeCalls;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    // Test hooks: a presenter that is slow, or that refuses every frame, as a broken decoder would.
    public int SubmitDelayMs;
    public int SubmitFailuresRemaining;
    public long FailedSubmits;

    public RenderStats Stats { get { lock (_gate) return new RenderStats(_decodeMs, _renderWait, _fps, 0, false, "Fake decoder"); } }

    public VideoFormat[] Configurations() { lock (_gate) return _configured.ToArray(); }
    public uint[] FrameIndices() { lock (_gate) return _frames.ToArray(); }
    public double[] LatenciesMs() { lock (_gate) return _latencyMs.ToArray(); }

    public void Configure(VideoFormat format)
    {
        bool sizeChanged;
        lock (_gate)
        {
            if (IsDisposed) { AfterDispose++; return; }
            ConfigureCount++;
            _configured.Add(format);
            Format = format;
            sizeChanged = VideoWidth != format.Width || VideoHeight != format.Height;
            VideoWidth = format.Width;
            VideoHeight = format.Height;
        }
        if (sizeChanged) VideoSizeChanged?.Invoke(format.Width, format.Height);
    }

    public void Submit(ReadOnlySpan<byte> frame, bool keyFrame, long receivedTicks)
    {
        if (IsDisposed) { Interlocked.Increment(ref AfterDispose); return; }
        int delay = Volatile.Read(ref SubmitDelayMs);
        if (delay > 0) Thread.Sleep(delay);
        if (Volatile.Read(ref SubmitFailuresRemaining) > 0)
        {
            Interlocked.Decrement(ref SubmitFailuresRemaining);
            Interlocked.Increment(ref FailedSubmits);
            throw new InvalidOperationException("fake decoder failure");
        }
        long start = Clock.Now;
        bool ok = FakeFrame.TryRead(frame, out uint index, out bool embeddedKey, out long captured, out _);
        long after = Clock.Now;
        double wait = Clock.ToMs(after - receivedTicks);
        lock (_gate)
        {
            if (IsDisposed) { AfterDispose++; return; }
            if (!ok || embeddedKey != keyFrame) { Corrupt++; return; }
            if (!keyFrame && (!_sawFrame || index != (uint)(_lastFrame + 1))) MissingReference++;
            _sawFrame = true;
            _lastFrame = (int)index;
            Submitted++;
            _frames.Add(index);
            _latencyMs.Add(Clock.ToMs(Clock.Now - captured));
            _decodeMs = Math.Max(0.001, Clock.ToMs(after - start));
            _renderWait = Math.Max(0, wait);
            long now = Clock.Now;
            if (_windowStart == 0) _windowStart = now;
            _windowCount++;
            long span = now - _windowStart;
            if (span >= Clock.Frequency) { _fps = _windowCount * Clock.Frequency / (double)span; _windowStart = now; _windowCount = 0; }
            else if (_fps == 0) _fps = _windowCount * Clock.Frequency / (double)Math.Max(1, span);
        }
        if (Interlocked.Increment(ref FirstFrameCount) == 1) FirstFrame?.Invoke();
    }

    public void Resize(int pixelWidth, int pixelHeight, float scaleX, float scaleY) => Interlocked.Increment(ref ResizeCalls);

    public bool TryMap(double x, double y, out double u, out double v)
    {
        u = x; v = y;
        return x is >= 0 and <= 1 && y is >= 0 and <= 1;
    }

    public byte[]? Snapshot() => null;

    /// <summary>Test control: the decoder lost its reference and asks for a new key frame.</summary>
    public void RaiseNeedKeyFrame() { Interlocked.Increment(ref NeedKeyEvents); NeedKeyFrame?.Invoke(); }

    /// <summary>Test control: the decoder cannot keep up and says which frame rate it can sustain.</summary>
    public void RaiseOverloaded(double fps) { QueueMs = 100; Overloaded?.Invoke(fps); QueueMs = 0; }

    public void Dispose() { Interlocked.Exchange(ref _disposed, 1); }
}
