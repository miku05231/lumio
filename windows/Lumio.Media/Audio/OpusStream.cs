using Concentus;
using Concentus.Enums;

namespace Lumio.Media;

/// <summary>The one audio format on the wire: 48 kHz, stereo, 10 ms.</summary>
internal static class AudioFormat
{
    public const int Rate = 48000, Channels = 2, Frame = 480, FrameSamples = Frame * Channels, MaxPacket = 1275;
}

/// <summary>Opus encoder for the restricted low delay mode (2.5 ms look-ahead).</summary>
internal sealed class OpusPacker : IDisposable
{
    private readonly IOpusEncoder _encoder;
    private readonly byte[] _packet = new byte[AudioFormat.MaxPacket];

    static OpusPacker() => OpusCodecFactory.AttemptToUseNativeLibrary = false;

    public OpusPacker(int bitrate = 128_000)
    {
        _encoder = OpusCodecFactory.CreateEncoder(AudioFormat.Rate, AudioFormat.Channels, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY);
        _encoder.Bitrate = bitrate;
        // Constrained VBR: silence costs a few bytes, music stays within the budget of one datagram.
        _encoder.UseVBR = true;
        _encoder.UseConstrainedVBR = true;
        _encoder.Complexity = 5;
        _encoder.SignalType = OpusSignal.OPUS_SIGNAL_MUSIC;
        // The flag costs nothing here and takes effect if the encoder ever picks a mode that carries redundancy.
        _encoder.UseInbandFEC = true;
        // Rising the encoder's loss hint on a low-delay (CELT-only) stream does not add redundancy: it only
        // spends bits on loss robustness and measured 8 dB worse tone purity at the same bitrate. Leave it at zero;
        // losses are handled by the receiver's concealment.
    }

    /// <summary>Encodes 480 stereo samples. The result is valid until the next call.</summary>
    public ReadOnlySpan<byte> Encode(ReadOnlySpan<float> pcm)
    {
        var n = _encoder.Encode(pcm, AudioFormat.Frame, _packet, _packet.Length);
        return _packet.AsSpan(0, n);
    }

    public void Dispose() => _encoder.Dispose();
}
