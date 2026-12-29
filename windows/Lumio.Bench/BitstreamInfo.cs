using FFmpeg.AutoGen;
using Lumio.Core;

namespace Lumio.Bench;

/// <summary>What the first key frame says about itself: colours, reference and reorder limits.</summary>
internal sealed record BitstreamInfo(string Colour, bool IsBt709Limited, bool HasParameterSets, int? ReferenceFrames, int? DecodedPictures, int? ReorderFrames, string NalTypes)
{
    public static unsafe BitstreamInfo Read(VideoCodec codec, byte[] data)
    {
        var decoder = ffmpeg.avcodec_find_decoder_by_name(codec switch { VideoCodec.H264 => "h264", VideoCodec.Hevc => "hevc", _ => "libdav1d" });
        var context = ffmpeg.avcodec_alloc_context3(decoder);
        var packet = ffmpeg.av_packet_alloc();
        var frame = ffmpeg.av_frame_alloc();
        string colour;
        bool good;
        try
        {
            ffmpeg.avcodec_open2(context, decoder, null);
            fixed (byte* p = data)
            {
                packet->data = p;
                packet->size = data.Length;
                ffmpeg.avcodec_send_packet(context, packet);
                packet->data = null;
                packet->size = 0;
            }

            ffmpeg.avcodec_send_packet(context, null);
            var r = ffmpeg.avcodec_receive_frame(context, frame);
            if (r < 0) throw new InvalidDataException("first frame does not decode");
            colour = $"{frame->colorspace},{frame->color_primaries},{frame->color_trc},{frame->color_range}".Replace("AVCOL_", "");
            good = frame->colorspace == AVColorSpace.AVCOL_SPC_BT709 && frame->color_primaries == AVColorPrimaries.AVCOL_PRI_BT709
                && frame->color_trc == AVColorTransferCharacteristic.AVCOL_TRC_BT709 && frame->color_range == AVColorRange.AVCOL_RANGE_MPEG;
        }
        finally
        {
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.avcodec_free_context(&context);
        }

        if (codec == VideoCodec.Av1) return new BitstreamInfo(colour, good, true, null, null, null, "OBU");
        var types = new List<int>();
        int? references = null, pictures = null, reorder = null;
        foreach (var nal in Split(data))
        {
            var type = codec == VideoCodec.H264 ? nal[0] & 31 : nal[0] >> 1 & 63;
            if (types.Count == 0 || types[^1] != type) types.Add(type);
            if (codec == VideoCodec.H264 && type == 7) (references, pictures, reorder) = H264(Unescape(nal[1..]));
            if (codec == VideoCodec.Hevc && type == 33) (pictures, reorder) = Hevc(Unescape(nal[2..]));
        }

        var sets = codec == VideoCodec.H264 ? types.Contains(7) && types.Contains(8) : types.Contains(32) && types.Contains(33) && types.Contains(34);
        return new BitstreamInfo(colour, good, sets, references, pictures, reorder, string.Join(' ', types));
    }

    private static IEnumerable<byte[]> Split(byte[] d)
    {
        var start = -1;
        for (var i = 0; i + 2 < d.Length; i++)
        {
            if (d[i] != 0 || d[i + 1] != 0 || d[i + 2] != 1) continue;
            if (start >= 0) yield return d[start..i];
            start = i + 3;
            i += 2;
        }

        if (start >= 0) yield return d[start..];
    }

    private static Bits Unescape(byte[] nal)
    {
        var o = new List<byte>(nal.Length);
        for (var i = 0; i < nal.Length; i++)
        {
            if (i >= 2 && nal[i] == 3 && nal[i - 1] == 0 && nal[i - 2] == 0) continue;
            o.Add(nal[i]);
        }

        return new Bits(o.ToArray());
    }

    private static (int, int?, int?) H264(Bits b)
    {
        var profile = b.U(8);
        b.U(16);
        b.Ue();
        if (profile is 100 or 110 or 122 or 244)
        {
            if (b.Ue() == 3) b.U(1);
            b.Ue();
            b.Ue();
            b.U(1);
            if (b.U(1) == 1) throw new NotSupportedException("scaling matrix");
        }

        b.Ue();
        var poc = b.Ue();
        if (poc == 0) b.Ue();
        else if (poc == 1) throw new NotSupportedException("poc type 1");
        var references = b.Ue();
        b.U(1);
        b.Ue();
        b.Ue();
        if (b.U(1) == 0) b.U(1);
        b.U(1);
        if (b.U(1) == 1) { b.Ue(); b.Ue(); b.Ue(); b.Ue(); }
        if (b.U(1) == 0) return (references, null, poc == 2 ? 0 : null);
        if (b.U(1) == 1 && b.U(8) == 255) b.U(32);
        if (b.U(1) == 1) b.U(1);
        if (b.U(1) == 1) { b.U(4); if (b.U(1) == 1) b.U(24); }
        if (b.U(1) == 1) { b.Ue(); b.Ue(); }
        if (b.U(1) == 1) { b.U(32); b.U(32); b.U(1); }
        int nal = b.U(1);
        if (nal == 1) Hrd(b);
        int vcl = b.U(1);
        if (vcl == 1) Hrd(b);
        if (nal + vcl > 0) b.U(1);
        b.U(1);
        // Output order equals decoding order with poc type 2, whatever the restriction says.
        if (b.U(1) == 0) return (references, null, poc == 2 ? 0 : null);
        b.U(1);
        b.Ue(); b.Ue(); b.Ue(); b.Ue();
        var reorder = b.Ue();
        return (references, b.Ue(), reorder);
    }

    private static void Hrd(Bits b)
    {
        var n = b.Ue() + 1;
        b.U(8);
        for (var i = 0; i < n; i++) { b.Ue(); b.Ue(); b.U(1); }
        b.U(20);
    }

    private static (int?, int?) Hevc(Bits b)
    {
        b.U(4);
        var layers = b.U(3);
        b.U(1);
        b.U(88);
        b.U(8);
        if (layers > 0) return (null, null);
        b.Ue();
        if (b.Ue() == 3) b.U(1);
        b.Ue();
        b.Ue();
        if (b.U(1) == 1) { b.Ue(); b.Ue(); b.Ue(); b.Ue(); }
        b.Ue();
        b.Ue();
        b.Ue();
        b.U(1);
        var pictures = b.Ue() + 1;
        return (pictures, b.Ue());
    }

    private sealed class Bits(byte[] data)
    {
        private int _at;
        private int Bit() => _at >= data.Length * 8 ? 0 : data[_at >> 3] >> (7 - (_at++ & 7)) & 1;

        public int U(int n)
        {
            var v = 0;
            while (n-- > 0) v = v << 1 | Bit();
            return v;
        }

        public int Ue()
        {
            var zeros = 0;
            while (zeros < 31 && Bit() == 0) zeros++;
            return (1 << zeros) - 1 + U(zeros);
        }
    }
}
