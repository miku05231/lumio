using Lumio.Core;

namespace Lumio.Media;

/// <summary>Entry point of the media engine.</summary>
public sealed class LumioMediaFactory : IMediaFactory
{
    private static readonly Lazy<IReadOnlyList<VideoCodec>> Encoders = new(ProbeEncoders);
    private static readonly Lazy<IReadOnlyList<VideoCodec>> Decoders = new(ProbeDecoders);

    /// <summary>Starts the encoder test in the background, so that the first session does not wait for it (about half a second).</summary>
    public LumioMediaFactory() => ThreadPool.QueueUserWorkItem(_ =>
    {
        try { _ = (Encoders.Value, Decoders.Value); }
        catch (Exception ex) { MediaLog.Error("Codec test", ex); }
    });

    /// <summary>Codecs this computer can send, hardware first and the most efficient first among them.</summary>
    public IReadOnlyList<VideoCodec> EncoderCodecs => Encoders.Value;

    /// <summary>Codecs this computer can show, hardware first and the most efficient first among them.</summary>
    public IReadOnlyList<VideoCodec> DecoderCodecs => Decoders.Value;

    /// <summary>Label of the encoder that would be used, e.g. "NVENC HEVC", for the settings page.</summary>
    public static string? EncoderLabel(VideoCodec codec) => Primary(gpu => EncoderCatalog.For(gpu).Find(s => s.Codec == codec)?.Label);

    private static T Primary<T>(Func<GpuDevice, T> use)
    {
        using var gpu = GpuDevice.ForViewer();
        return use(gpu);
    }

    private static IReadOnlyList<VideoCodec> ProbeEncoders() => Primary(gpu =>
        (IReadOnlyList<VideoCodec>)EncoderCatalog.For(gpu).OrderBy(s => s.Path == EncoderPath.Software).ThenBy(s => Rank(s.Codec)).Select(s => s.Codec).Distinct().ToArray());

    private static IReadOnlyList<VideoCodec> ProbeDecoders() => Primary(gpu =>
    {
        var hardware = DecoderCatalog.HardwareCodecs(gpu);
        VideoCodec[] all = [VideoCodec.Hevc, VideoCodec.H264, VideoCodec.Av1];
        // FFmpeg carries software decoders for all three.
        return (IReadOnlyList<VideoCodec>)all.OrderBy(c => !hardware.Contains(c)).ThenBy(Rank).ToArray();
    });

    /// <summary>AV1 saves the most, but HEVC decodes faster on nearly every chip and saves almost as much.</summary>
    private static int Rank(VideoCodec c) => c switch { VideoCodec.Hevc => 0, VideoCodec.Av1 => 1, _ => 2 };

    public IVideoSource CreateVideoSource(DisplayInfo display, VideoFormat wanted) => new VideoSource(display, wanted);
    public IAudioSource CreateAudioSource() => new AudioSource();
    public IVideoPresenter CreatePresenter() => new VideoPresenter();
    public IAudioSink CreateAudioSink() => new AudioSink();
    public IMediaRecorder? CreateRecorder(string file) => new SessionRecorder(file);
}
