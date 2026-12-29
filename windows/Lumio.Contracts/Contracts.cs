// Public contract of Lumio.Core. Net, Media, Input, Display and the app are written against this file.
// Change it only together with every user of it.
using System.Text.Json.Serialization;

namespace Lumio.Core;

public enum VideoCodec { H264, Hevc, Av1 }
public enum StreamMode { Mirror, Extend }
public enum DeviceKind { Pc, Laptop, Phone, Tablet }
public enum ScaleMode { Fit, Fill, Actual }
public enum PointerMode { Absolute, Relative }

public sealed record DisplayInfo(string Id, string Name, int Width, int Height, int Hz, bool Primary, bool Virtual)
{
    /// <summary>Desktop coordinates in physical pixels. Not sent over the wire.</summary>
    [JsonIgnore] public int Left { get; init; }
    [JsonIgnore] public int Top { get; init; }
}

public sealed record StreamRequest(
    StreamMode Mode, string? DisplayId, int Width, int Height, int Fps, int BitrateKbps,
    IReadOnlyList<VideoCodec> Codecs, bool Audio, int MaxDatagram = 1400);

/// <summary>What is really being sent.</summary>
public sealed record VideoFormat(VideoCodec Codec, int Width, int Height, int Fps, int BitrateKbps);

/// <summary>One encoded picture. Data belongs to the receiver of the callback only until it returns.</summary>
public readonly ref struct EncodedVideo(ReadOnlySpan<byte> data, bool keyFrame, long captureTicks)
{
    public readonly ReadOnlySpan<byte> Data = data;
    public readonly bool KeyFrame = keyFrame;
    /// <summary>Stopwatch timestamp at which the picture was captured.</summary>
    public readonly long CaptureTicks = captureTicks;
}

public delegate void EncodedVideoHandler(in EncodedVideo frame);
/// <summary>One 10 ms Opus packet, 48 kHz stereo.</summary>
public delegate void EncodedAudioHandler(ReadOnlySpan<byte> opus, long captureTicks);

// ---------------------------------------------------------------- host side media

/// <summary>Captures one display and encodes it. Callbacks come from its own thread.</summary>
public interface IVideoSource : IDisposable
{
    VideoFormat Format { get; }
    string EncoderName { get; }
    /// <summary>True when frames never leave the GPU between capture and encoder.</summary>
    bool ZeroCopy { get; }
    event EncodedVideoHandler? Encoded;
    /// <summary>Size, codec or display changed; the next frame is a key frame.</summary>
    event Action<VideoFormat>? FormatChanged;
    event Action<CursorShape>? CursorChanged;
    event Action<Exception>? Faulted;
    void Start();
    void RequestKeyFrame();
    void SetBitrate(int kbps);
    void SetFps(int fps);
    /// <summary>False: the viewer draws its own pointer from CursorChanged, and only a pointer that is moved at this computer is painted.</summary>
    void SetCursorInPicture(bool on);
}

public sealed record CursorShape(bool Visible, int Id, int HotX, int HotY, int Width, int Height, byte[]? Png);

public interface IAudioSource : IDisposable
{
    event EncodedAudioHandler? Encoded;
    void Start();
}

// ---------------------------------------------------------------- viewer side media

public sealed record RenderStats(double DecodeMs, double RenderWaitMs, double Fps, long Dropped, bool HardwareDecode, string DecoderName);

/// <summary>Decodes and shows video in a composition swap chain. Submit is called from the network thread.</summary>
public interface IVideoPresenter : IDisposable
{
    /// <summary>IDXGISwapChain1 for ISwapChainPanelNative.SetSwapChain. Valid from construction on.</summary>
    IntPtr SwapChain { get; }
    RenderStats Stats { get; }
    ScaleMode Scale { get; set; }
    int VideoWidth { get; }
    int VideoHeight { get; }
    event Action<int, int>? VideoSizeChanged;
    event Action? FirstFrame;
    /// <summary>The decoder lost its reference; the session must ask for a key frame.</summary>
    event Action? NeedKeyFrame;
    void Configure(VideoFormat format);
    void Submit(ReadOnlySpan<byte> frame, bool keyFrame, long receivedTicks);
    /// <summary>Panel size in physical pixels and its composition scale.</summary>
    void Resize(int pixelWidth, int pixelHeight, float scaleX, float scaleY);
    /// <summary>Maps a panel point in physical pixels to 0..1 over the picture; false when outside.</summary>
    bool TryMap(double x, double y, out double u, out double v);
    /// <summary>PNG of the picture shown now, or null.</summary>
    byte[]? Snapshot();
}

/// <summary>Implemented by presenters that can say when the decoder is too slow for the stream.</summary>
public interface IDecodeLoad
{
    /// <summary>Age of the oldest picture that still waits for the decoder.</summary>
    double QueueMs { get; }
    /// <summary>The decoder cannot keep up. The argument is the frame rate it can sustain; the session asks the host for it.</summary>
    event Action<double>? Overloaded;
}

public interface IAudioSink : IDisposable
{
    bool Muted { get; set; }
    double Volume { get; set; }
    double BufferMs { get; }
    void Submit(uint sequence, ReadOnlySpan<byte> opus);
}

public interface IMediaFactory
{
    IReadOnlyList<VideoCodec> EncoderCodecs { get; }
    IReadOnlyList<VideoCodec> DecoderCodecs { get; }
    IVideoSource CreateVideoSource(DisplayInfo display, VideoFormat wanted);
    IAudioSource CreateAudioSource();
    IVideoPresenter CreatePresenter();
    IAudioSink CreateAudioSink();
}

// ---------------------------------------------------------------- displays and input on the host

public interface IDisplayService
{
    IReadOnlyList<DisplayInfo> GetDisplays();
    event Action? Changed;
    VirtualDisplayState VirtualDisplay { get; }
    /// <summary>Creates a virtual display of about this mode. Disposing the lease removes it and restores the layout.</summary>
    Task<IDisplayLease> CreateVirtualAsync(int width, int height, int hz, CancellationToken ct);
}

public enum VirtualDisplayState { Ready, DriverMissing }

public interface IDisplayLease : IDisposable { DisplayInfo Display { get; } }

/// <summary>Applies remote input to one display. Everything still held is released on Dispose.</summary>
public interface IInputSink : IDisposable
{
    void SetTarget(DisplayInfo display);
    void PointerAbsolute(double u, double v);
    void PointerRelative(int dx, int dy);
    void Button(int button, bool down);
    void Wheel(int vertical, int horizontal);
    void Key(ushort virtualKey, ushort scanCode, bool down);
    void Text(string text);
    void Touch(int pointer, TouchPhase phase, double u, double v, double pressure);
    void Gamepad(int pad, in PadState state);
    void ReleaseAll();
    event Action<int, ushort, ushort>? Rumble;
}

public enum TouchPhase : byte { Down, Move, Up, Cancel }
public readonly record struct PadState(ushort Buttons, byte Lt, byte Rt, short Lx, short Ly, short Rx, short Ry);

public interface IPrivacyScreen : IDisposable { bool On { get; set; } }

// ---------------------------------------------------------------- node: what the app talks to

public sealed record RemoteDevice(
    string Id, string Fingerprint, string Name, DeviceKind Kind, string Os, string Address, int Port,
    bool Online, bool AcceptsSessions, bool Trusted, string? Mac, DateTimeOffset LastSeen);

public enum HostPhase { Off, Listening, Active }
public sealed record HostStatus(HostPhase Phase, string? ViewerName, VideoFormat? Format, string? EncoderName,
    double Fps, double SentMbps, double LossPercent, double RttMs, string? Error, int Viewers = 0);

/// <summary>Shown to the person at the host. Complete it with true to allow.</summary>
public sealed record PairingRequest(string DeviceName, DeviceKind Kind, string Address, string Code, TaskCompletionSource<bool> Answer);

public enum SessionPhase { Connecting, Pairing, Starting, Streaming, Reconnecting, Ended }

public sealed record SessionStats(double Fps, double Mbps, double RttMs, double HostMs, double NetworkMs,
    double DecodeMs, double RenderMs, double TotalMs, double LossPercent, long Recovered, VideoFormat Format, string DecoderName);

public sealed record FileProgress(string TransferId, string Name, long Done, long Size, bool Incoming, bool Finished, string? Error, string? Path);

/// <summary>A running connection to a remote host. Events come on any thread.</summary>
public interface IViewerSession : IAsyncDisposable
{
    RemoteDevice Device { get; }
    SessionPhase Phase { get; }
    string? PairingCode { get; }
    string? EndReason { get; }
    IVideoPresenter Presenter { get; }
    IAudioSink Audio { get; }
    IReadOnlyList<DisplayInfo> Displays { get; }
    RemoteCaps Caps { get; }
    VideoFormat? Format { get; }
    event Action? Changed;
    event Action<SessionStats>? StatsUpdated;
    event Action<CursorShape>? CursorChanged;
    event Action<string>? Notice;
    event Action<int, ushort, ushort>? Rumble;
    void PointerAbsolute(double u, double v);
    void PointerRelative(int dx, int dy);
    void Button(int button, bool down, double u = -1, double v = -1);
    void Wheel(int vertical, int horizontal);
    void Key(ushort virtualKey, ushort scanCode, bool down);
    void Gamepad(int pad, in PadState state);
    void SystemAction(byte action);
    void ReleaseAll();
    void SendText(string text);
    void SetBitrate(int kbps);
    void SetFps(int fps);
    void SetAudio(bool on);
    void SelectDisplay(string id);
    void Power(string action);
    void SetPrivacy(bool on);
}

public sealed record RemoteCaps(bool Input, bool Touch, bool Pad, bool Clipboard, bool Files, bool Privacy, bool Extend, bool Power, bool Audio);

public interface ILumioNode : IAsyncDisposable
{
    string DeviceId { get; }
    string DeviceName { get; }
    LumioSettings Settings { get; }
    void SaveSettings();
    IReadOnlyList<RemoteDevice> Devices { get; }
    event Action? DevicesChanged;
    HostStatus Host { get; }
    event Action? HostChanged;
    event Action<PairingRequest>? PairingRequested;
    event Action<FileProgress>? FileProgressed;
    event Action<string>? Notice;
    Task StartAsync();
    /// <summary>Accept sessions. Nothing is captured until a viewer has started one.</summary>
    Task SetHostingAsync(bool on);
    void DisconnectViewer();
    void Refresh();
    /// <summary>target: a device id, or "address[:port]".</summary>
    IViewerSession Connect(string target, StreamRequest request);
    Task SendFilesAsync(string deviceId, IReadOnlyList<string> paths, CancellationToken ct);
    Task WakeAsync(string deviceId);
    void Forget(string deviceId);
    void Rename(string deviceId, string name);
}

public sealed class LumioSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public string Theme { get; set; } = "system";          // system, light, dark
    public bool HostAtStart { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool AllowControl { get; set; } = true;
    public bool AllowClipboard { get; set; } = true;
    public bool AllowFiles { get; set; } = true;
    public bool AllowPower { get; set; } = true;
    public bool ShareAudio { get; set; } = true;
    public string DownloadFolder { get; set; } = "";       // empty: Downloads\Lumio
    public int Fps { get; set; } = 60;                     // 30, 60, 90, 120, 144, 240
    public int BitrateKbps { get; set; }                   // 0 automatic
    public string Resolution { get; set; } = "native";     // native, 1280x720, 1920x1080, 2560x1440, 3840x2160
    public string Codec { get; set; } = "auto";            // auto, h264, hevc, av1
    public string Scale { get; set; } = "fit";             // fit, fill, actual
    public bool ShowStats { get; set; }
    public bool CaptureSystemKeys { get; set; } = true;    // Win, Alt+Tab go to the remote in full screen
    public bool ReduceMotion { get; set; }
    /// <summary>full, system (follows the Windows animation setting) or reduced.</summary>
    public string Motion { get; set; } = "full";
}
