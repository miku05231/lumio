using System.Buffers.Binary;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>Annex B access units, MP4 codec configuration records and OBU helpers for the recorder.</summary>
internal static class RecorderFormat
{
    /// <summary>
    /// What a decoder needs to know before the pictures, for comparing two key frames: the parameter sets without the parts that only
    /// describe the stream. NVENC writes the bitrate of the moment into the HRD part of the VUI, so the sets themselves change
    /// with every step of the rate control although one and the same decoder goes on. Level and tier can follow the rate as well.
    /// </summary>
    public static byte[] DecodingKey(VideoCodec codec, ReadOnlySpan<byte> keyFrame)
    {
        var key = new List<byte>(128);
        if (codec == VideoCodec.Av1)
        {
            if (TryFindObu(keyFrame, 1, out var raw, out _)) key.AddRange(raw);
            return key.ToArray();
        }

        var e = new AnnexBNals(keyFrame);
        while (e.MoveNext())
        {
            var nal = e.Current;
            if (nal.Length < 4) continue;
            var type = codec == VideoCodec.H264 ? nal[0] & 0x1F : (nal[0] >> 1) & 0x3F;
            var pps = codec == VideoCodec.H264 ? 8 : 34;
            if (type == pps) { key.Add((byte)type); key.AddRange(nal); }
            if (type != pps - 1) continue;
            var rbsp = RemoveEmulationPrevention(nal[(codec == VideoCodec.H264 ? 1 : 2)..]);
            var bits = rbsp.Length * 8;
            try { bits = codec == VideoCodec.H264 ? ReadH264(rbsp).VuiAt : HevcVuiAt(rbsp); }
            catch (Exception) { /* then every difference counts */ }
            if (codec == VideoCodec.H264) rbsp[2] = 0;
            else if (rbsp.Length > 12) { rbsp[1] &= 0xDF; rbsp[12] = 0; }
            key.Add((byte)type);
            key.AddRange(rbsp.AsSpan(0, bits / 8));
            if (bits % 8 != 0) key.Add((byte)(rbsp[bits / 8] & (0xFF << (8 - bits % 8))));
        }

        return key.ToArray();
    }

    /// <summary>Position of vui_parameters_present_flag in an HEVC sequence parameter set.</summary>
    private static int HevcVuiAt(ReadOnlySpan<byte> rbsp)
    {
        var br = new BitReader(rbsp);
        br.Skip(4);
        var layers = (int)br.ReadBits(3);
        br.Skip(1 + 96); // nesting, profile, tier, level
        Span<bool> profiles = stackalloc bool[8], levels = stackalloc bool[8];
        for (var i = 0; i < layers; i++) (profiles[i], levels[i]) = (br.ReadBit() != 0, br.ReadBit() != 0);
        if (layers > 0) br.Skip((8 - layers) * 2);
        for (var i = 0; i < layers; i++) br.Skip((profiles[i] ? 88 : 0) + (levels[i] ? 8 : 0));
        br.ReadUe();
        if (br.ReadUe() == 3) br.Skip(1);
        br.ReadUe();
        br.ReadUe();
        if (br.ReadBit() != 0) for (var i = 0; i < 4; i++) br.ReadUe();
        br.ReadUe(); // bit depths
        br.ReadUe();
        var pocBits = br.ReadUe() + 4;
        for (var i = br.ReadBit() != 0 ? 0 : layers; i <= layers; i++) for (var k = 0; k < 3; k++) br.ReadUe();
        for (var i = 0; i < 6; i++) br.ReadUe(); // sizes of blocks and transforms
        if (br.ReadBit() != 0 && br.ReadBit() != 0)
        {
            for (var size = 0; size < 4; size++)
            for (var matrix = 0; matrix < 6; matrix += size == 3 ? 3 : 1)
            {
                if (br.ReadBit() == 0) { br.ReadUe(); continue; }
                if (size > 1) br.ReadSe();
                for (var i = 0; i < Math.Min(64, 1 << (4 + (size << 1))); i++) br.ReadSe();
            }
        }

        br.Skip(2); // asymmetric partitions, sample adaptive offset
        if (br.ReadBit() != 0)
        {
            br.Skip(8);
            br.ReadUe();
            br.ReadUe();
            br.Skip(1);
        }

        var sets = br.ReadUe();
        if (sets > 64) throw new InvalidDataException("reference picture sets");
        Span<int> pictures = stackalloc int[64];
        for (var i = 0; i < sets; i++)
        {
            if (i > 0 && br.ReadBit() != 0)
            {
                br.Skip(1);
                br.ReadUe();
                var count = 0;
                for (var k = 0; k <= pictures[i - 1]; k++) if (br.ReadBit() != 0 || br.ReadBit() != 0) count++;
                pictures[i] = count;
                continue;
            }

            pictures[i] = br.ReadUe() + br.ReadUe();
            for (var k = 0; k < pictures[i]; k++) { br.ReadUe(); br.Skip(1); }
        }

        if (br.ReadBit() != 0) for (var n = br.ReadUe(); n > 0; n--) br.Skip(pocBits + 1);
        br.Skip(2); // temporal vectors, strong intra smoothing
        return br.Position;
    }

    public static bool TryBuildExtradata(VideoCodec codec, ReadOnlySpan<byte> keyFrame, out byte[] extradata)
    {
        try
        {
            return codec switch
            {
                VideoCodec.H264 => BuildAvcC(keyFrame, out extradata),
                VideoCodec.Hevc => BuildHvcC(keyFrame, out extradata),
                VideoCodec.Av1 => BuildAv1C(keyFrame, out extradata),
                _ => Fail(out extradata)
            };
        }
        catch (Exception)
        {
            return Fail(out extradata);
        }

        static bool Fail(out byte[] data)
        {
            data = [];
            return false;
        }
    }

    /// <summary>The size of the picture from the parameter sets of a key frame.</summary>
    public static bool TrySize(VideoCodec codec, ReadOnlySpan<byte> keyFrame, out int width, out int height)
    {
        width = height = 0;
        try
        {
            if (codec == VideoCodec.Av1)
            {
                if (TryFindObu(keyFrame, 1, out _, out var payload) && ParseAv1SequenceHeader(payload) is { } av1) (width, height) = (av1.Width, av1.Height);
            }
            else
            {
                var e = new AnnexBNals(keyFrame);
                while (e.MoveNext() && width == 0)
                {
                    var nal = e.Current;
                    if (codec == VideoCodec.Hevc && nal.Length > 2 && ((nal[0] >> 1) & 0x3F) == 33 && ParseHevcSps(nal[2..]) is { } hevc)
                        (width, height) = (hevc.Width, hevc.Height);
                    else if (codec == VideoCodec.H264 && nal.Length > 4 && (nal[0] & 0x1F) == 7) (width, height, _) = ReadH264(RemoveEmulationPrevention(nal[1..]));
                }
            }
        }
        catch (Exception)
        {
            // Then the size told with the stream has to do.
        }

        return width > 0 && height > 0;
    }

    /// <summary>Size of the picture and the position of vui_parameters_present_flag.</summary>
    private static (int Width, int Height, int VuiAt) ReadH264(ReadOnlySpan<byte> rbsp)
    {
        var br = new BitReader(rbsp);
        var profile = (int)br.ReadBits(8);
        br.Skip(16); // constraint flags, level
        br.ReadUe(); // seq_parameter_set_id
        var chroma = 1;
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            chroma = br.ReadUe();
            if (chroma == 3) br.Skip(1);
            br.ReadUe(); // bit depths
            br.ReadUe();
            br.Skip(1);
            if (br.ReadBit() != 0)
            {
                for (var i = 0; i < (chroma == 3 ? 12 : 8); i++)
                {
                    if (br.ReadBit() == 0) continue;
                    int last = 8, next = 8;
                    for (var j = 0; j < (i < 6 ? 16 : 64); j++)
                    {
                        if (next != 0) next = (last + br.ReadSe() + 256) % 256;
                        if (next != 0) last = next;
                    }
                }
            }
        }

        br.ReadUe(); // log2_max_frame_num
        var order = br.ReadUe();
        if (order == 0) br.ReadUe();
        else if (order == 1)
        {
            br.Skip(1);
            br.ReadSe();
            br.ReadSe();
            for (var n = br.ReadUe(); n > 0; n--) br.ReadSe();
        }

        br.ReadUe(); // max_num_ref_frames
        br.Skip(1);
        var width = (br.ReadUe() + 1) * 16;
        var units = br.ReadUe() + 1;
        var fields = br.ReadBit() == 0 ? 2 : 1;
        if (fields == 2) br.Skip(1);
        br.Skip(1);
        var height = units * 16 * fields;
        if (br.ReadBit() != 0)
        {
            int x = chroma is 1 or 2 ? 2 : 1, y = (chroma == 1 ? 2 : 1) * fields;
            width -= (br.ReadUe() + br.ReadUe()) * x;
            height -= (br.ReadUe() + br.ReadUe()) * y;
        }

        return (width, height, br.Position);
    }

    /// <summary>Rewrites Annex B NAL units as 4-byte length prefixed NAL units and drops parameter sets.</summary>
    public static int ConvertAccessUnit(VideoCodec codec, ReadOnlySpan<byte> frame, ref byte[] scratch)
    {
        var needed = 0;
        var count = 0;
        var scan = new AnnexBNals(frame);
        while (scan.MoveNext())
        {
            var nal = scan.Current;
            if (IsParameterSet(codec, nal)) continue;
            // avcC/hvcC below declare 4-byte NAL lengths, so large (for example 200 KB key frame) NALs are fine.
            if (nal.Length > int.MaxValue - needed - 4) throw new InvalidDataException("access unit too large");
            needed += 4 + nal.Length;
            count++;
        }

        if (count == 0) return 0;
        if (scratch.Length < needed) scratch = new byte[Math.Max(needed, scratch.Length * 2)];
        var offset = 0;
        var copy = new AnnexBNals(frame);
        while (copy.MoveNext())
        {
            var nal = copy.Current;
            if (IsParameterSet(codec, nal)) continue;
            BinaryPrimitives.WriteUInt32BigEndian(scratch.AsSpan(offset, 4), (uint)nal.Length);
            offset += 4;
            nal.CopyTo(scratch.AsSpan(offset));
            offset += nal.Length;
        }

        return offset;
    }

    private static bool IsParameterSet(VideoCodec codec, ReadOnlySpan<byte> nal)
    {
        if (nal.Length == 0) return true;
        return codec switch
        {
            VideoCodec.H264 => (nal[0] & 0x1F) is 7 or 8,
            VideoCodec.Hevc => ((nal[0] >> 1) & 0x3F) is 32 or 33 or 34,
            _ => false
        };
    }

    private static bool BuildAvcC(ReadOnlySpan<byte> frame, out byte[] extradata)
    {
        extradata = [];
        var sps = new List<byte[]>();
        var pps = new List<byte[]>();
        var e = new AnnexBNals(frame);
        while (e.MoveNext())
        {
            var nal = e.Current;
            if (nal.Length < 1) continue;
            var type = nal[0] & 0x1F;
            if (type == 7 && sps.Count < 31) sps.Add(nal.ToArray());
            else if (type == 8 && pps.Count < 255) pps.Add(nal.ToArray());
        }

        if (sps.Count == 0 || pps.Count == 0 || sps[0].Length < 4) return false;
        var data = new List<byte>(sps.Sum(x => x.Length + 2) + pps.Sum(x => x.Length + 2) + 16);
        data.Add(1);
        data.Add(sps[0][1]);
        data.Add(sps[0][2]);
        data.Add(sps[0][3]);
        data.Add(0xFF);
        data.Add((byte)(0xE0 | sps.Count));
        foreach (var s in sps) AppendNal(data, s);
        data.Add((byte)pps.Count);
        foreach (var p in pps) AppendNal(data, p);
        extradata = data.ToArray();
        return true;
    }

    private static bool BuildHvcC(ReadOnlySpan<byte> frame, out byte[] extradata)
    {
        extradata = [];
        var vps = new List<byte[]>();
        var sps = new List<byte[]>();
        var pps = new List<byte[]>();
        var e = new AnnexBNals(frame);
        while (e.MoveNext())
        {
            var nal = e.Current;
            if (nal.Length < 2) continue;
            switch ((nal[0] >> 1) & 0x3F)
            {
                case 32 when vps.Count < 255: vps.Add(nal.ToArray()); break;
                case 33 when sps.Count < 255: sps.Add(nal.ToArray()); break;
                case 34 when pps.Count < 255: pps.Add(nal.ToArray()); break;
            }
        }

        if (sps.Count == 0 || pps.Count == 0 || sps[0].Length < 4) return false;
        var config = ParseHevcSps(sps[0].AsSpan(2));
        if (config == null) return false;

        var bw = new BitWriter();
        bw.Write(1, 8); // configurationVersion
        bw.Write(config.Value.ProfileSpace, 2);
        bw.Write(config.Value.Tier, 1);
        bw.Write(config.Value.ProfileIdc, 5);
        bw.Write(config.Value.Compatibility, 32);
        for (var i = 0; i < 6; i++) bw.Write(config.Value.Constraint[i], 8);
        bw.Write(config.Value.LevelIdc, 8);
        bw.Write(0xF, 4);
        bw.Write(0, 12); // min_spatial_segmentation_idc
        bw.Write(0x3F, 6);
        bw.Write(0, 2); // parallelismType
        bw.Write(0x3F, 6);
        bw.Write(config.Value.ChromaFormat, 2);
        bw.Write(0x1F, 5);
        bw.Write(config.Value.BitDepthLumaMinus8, 3);
        bw.Write(0x1F, 5);
        bw.Write(config.Value.BitDepthChromaMinus8, 3);
        bw.Write(0, 16); // avgFrameRate
        bw.Write(0, 2); // constantFrameRate
        bw.Write(config.Value.NumTemporalLayers, 3);
        bw.Write(config.Value.TemporalIdNested, 1);
        bw.Write(3, 2); // lengthSizeMinusOne
        var arrays = new List<(int Type, List<byte[]> Nals)>();
        if (vps.Count > 0) arrays.Add((32, vps));
        arrays.Add((33, sps));
        arrays.Add((34, pps));
        bw.Write(arrays.Count, 8);
        foreach (var (type, nals) in arrays)
        {
            bw.Write(0x80 | type, 8); // array_completeness
            bw.Write(nals.Count, 16);
            foreach (var n in nals)
            {
                bw.Write(n.Length, 16);
                bw.WriteBytes(n);
            }
        }

        extradata = bw.ToArray();
        return true;
    }

    private static bool BuildAv1C(ReadOnlySpan<byte> frame, out byte[] extradata)
    {
        extradata = [];
        if (!TryFindObu(frame, 1, out var raw, out var payload)) return false;
        var config = ParseAv1SequenceHeader(payload);
        if (config == null) return false;
        var c = config.Value;
        var data = new byte[4 + raw.Length];
        data[0] = 0x81; // marker, version 1
        data[1] = (byte)((c.Profile << 5) | (c.Level & 0x1F));
        data[2] = (byte)((c.Tier << 7) | (c.HighBitDepth ? 0x40 : 0) | (c.TwelveBit ? 0x20 : 0) | (c.MonoChrome ? 0x10 : 0) |
                         (c.SubsamplingX ? 0x08 : 0) | (c.SubsamplingY ? 0x04 : 0) | (c.ChromaSamplePosition & 3));
        data[3] = 0;
        raw.CopyTo(data.AsSpan(4));
        extradata = data;
        return true;
    }

    private static void AppendNal(List<byte> data, byte[] nal)
    {
        data.Add((byte)(nal.Length >> 8));
        data.Add((byte)nal.Length);
        data.AddRange(nal);
    }

    private static bool TryFindObu(ReadOnlySpan<byte> frame, int wanted, out ReadOnlySpan<byte> raw, out ReadOnlySpan<byte> payload)
    {
        raw = default;
        payload = default;
        var pos = 0;
        while (pos < frame.Length)
        {
            var start = pos;
            var header = frame[pos++];
            var type = (header >> 3) & 0x0F;
            var extension = (header & 0x04) != 0;
            var hasSize = (header & 0x02) != 0;
            if (extension) pos++;
            if (!hasSize) return false;
            long size = 0;
            var shift = 0;
            while (true)
            {
                if (pos >= frame.Length || shift > 56) return false;
                var b = frame[pos++];
                size |= (long)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }

            if (size < 0 || size > frame.Length - pos) return false;
            if (type == wanted)
            {
                raw = frame[start..(pos + (int)size)];
                payload = frame.Slice(pos, (int)size);
                return true;
            }

            pos += (int)size;
        }

        return false;
    }

    private static HevcSps? ParseHevcSps(ReadOnlySpan<byte> payload)
    {
        var rbsp = RemoveEmulationPrevention(payload);
        if (rbsp.Length < 13) return null;
        var br = new BitReader(rbsp);
        br.Skip(4); // sps_video_parameter_set_id
        var maxSubLayers = (int)br.ReadBits(3);
        var nesting = (int)br.ReadBits(1);
        var profileSpace = (int)br.ReadBits(2);
        var tier = (int)br.ReadBits(1);
        var profileIdc = (int)br.ReadBits(5);
        var compatibility = br.ReadBits(32);
        var constraint = new byte[6];
        for (var i = 0; i < 6; i++) constraint[i] = (byte)br.ReadBits(8);
        var levelIdc = (int)br.ReadBits(8);
        var profilePresent = new bool[8];
        var levelPresent = new bool[8];
        for (var i = 0; i < maxSubLayers && i < 8; i++)
        {
            profilePresent[i] = br.ReadBit() != 0;
            levelPresent[i] = br.ReadBit() != 0;
        }

        if (maxSubLayers > 0)
        {
            for (var i = maxSubLayers; i < 8; i++) br.Skip(2);
        }

        for (var i = 0; i < maxSubLayers && i < 8; i++)
        {
            if (profilePresent[i]) br.Skip(88);
            if (levelPresent[i]) br.Skip(8);
        }

        br.ReadUe(); // sps_seq_parameter_set_id
        var chromaFormat = br.ReadUe();
        if (chromaFormat == 3) br.Skip(1); // separate_colour_plane_flag
        var width = br.ReadUe();
        var height = br.ReadUe();
        if (br.ReadBit() != 0)
        {
            width -= (br.ReadUe() + br.ReadUe()) * (chromaFormat is 1 or 2 ? 2 : 1);
            height -= (br.ReadUe() + br.ReadUe()) * (chromaFormat == 1 ? 2 : 1);
        }

        var bitDepthLumaMinus8 = br.ReadUe();
        var bitDepthChromaMinus8 = br.ReadUe();
        if (chromaFormat < 0 || chromaFormat > 3 || bitDepthLumaMinus8 < 0 || bitDepthLumaMinus8 > 7 ||
            bitDepthChromaMinus8 < 0 || bitDepthChromaMinus8 > 7) return null;
        return new HevcSps(profileSpace, tier, profileIdc, compatibility, constraint, levelIdc, chromaFormat, bitDepthLumaMinus8, bitDepthChromaMinus8,
            Math.Clamp(maxSubLayers + 1, 1, 7), nesting, width, height);
    }

    private static Av1Sps? ParseAv1SequenceHeader(ReadOnlySpan<byte> payload)
    {
        var br = new BitReader(payload);
        var profile = (int)br.ReadBits(3);
        br.Skip(1); // still_picture
        var reduced = br.ReadBit() != 0;
        var level = 0;
        var tier = 0;
        if (reduced)
        {
            level = (int)br.ReadBits(5);
        }
        else
        {
            var decoderModelInfo = false; // only in the stream together with timing information
            if (br.ReadBit() != 0)
            {
                br.Skip(32);
                br.Skip(32);
                if (br.ReadBit() != 0) br.ReadUvlc();
                decoderModelInfo = br.ReadBit() != 0;
            }

            var bufferDelayLength = 0;
            if (decoderModelInfo)
            {
                bufferDelayLength = (int)br.ReadBits(5) + 1;
                br.Skip(32);
                br.Skip(5);
                br.Skip(5);
            }

            var initialDisplayDelayPresent = br.ReadBit() != 0;
            var operatingPointsMinus1 = (int)br.ReadBits(5);
            for (var i = 0; i <= operatingPointsMinus1; i++)
            {
                br.Skip(12); // operating_point_idc
                var lvl = (int)br.ReadBits(5);
                var tr = 0;
                if (lvl > 7) tr = (int)br.ReadBits(1);
                if (i == 0)
                {
                    level = lvl;
                    tier = tr;
                }

                if (decoderModelInfo)
                {
                    if (br.ReadBit() != 0)
                    {
                        br.Skip(bufferDelayLength);
                        br.Skip(bufferDelayLength);
                        br.Skip(1);
                    }
                }

                if (initialDisplayDelayPresent && br.ReadBit() != 0) br.Skip(4);
            }
        }

        var widthBits = (int)br.ReadBits(4) + 1;
        var heightBits = (int)br.ReadBits(4) + 1;
        var width = (int)br.ReadBits(widthBits) + 1;
        var height = (int)br.ReadBits(heightBits) + 1;
        if (!reduced)
        {
            if (br.ReadBit() != 0)
            {
                br.Skip(4);
                br.Skip(3);
            }
        }

        br.Skip(1); // use_128x128_superblock
        br.Skip(1); // enable_filter_intra
        br.Skip(1); // enable_intra_edge_filter
        if (!reduced)
        {
            br.Skip(4); // interintra, masked, warped, dual_filter
            var enableOrderHint = br.ReadBit() != 0;
            if (enableOrderHint) br.Skip(2); // enable_jnt_comp, enable_ref_frame_mvs
            var chooseScreenContent = br.ReadBit() != 0;
            var forceScreenContent = chooseScreenContent ? 2 : (int)br.ReadBits(1);
            if (forceScreenContent > 0)
            {
                if (br.ReadBit() == 0) br.Skip(1); // seq_force_integer_mv
            }

            if (enableOrderHint) br.Skip(3); // order_hint_bits_minus_1
            br.Skip(1); // enable_superres
            br.Skip(1); // enable_cdef
            br.Skip(1); // enable_restoration
        }

        var highBitDepth = br.ReadBit() != 0;
        var twelveBit = false;
        if (profile == 2 && highBitDepth) twelveBit = br.ReadBit() != 0;
        var monoChrome = profile != 1 && br.ReadBit() != 0;
        var colorDescriptionPresent = br.ReadBit() != 0;
        var colorPrimaries = 2;
        var transfer = 2;
        var matrix = 2;
        if (colorDescriptionPresent)
        {
            colorPrimaries = (int)br.ReadBits(8);
            transfer = (int)br.ReadBits(8);
            matrix = (int)br.ReadBits(8);
        }

        bool subX, subY;
        var chromaSamplePosition = 0;
        if (monoChrome)
        {
            br.Skip(1); // color_range
            subX = true;
            subY = true;
        }
        else if (colorDescriptionPresent && colorPrimaries == 1 && transfer == 13 && matrix == 0)
        {
            subX = false;
            subY = false;
        }
        else
        {
            br.Skip(1); // color_range
            if (profile == 0)
            {
                subX = true;
                subY = true;
            }
            else if (profile == 1)
            {
                subX = false;
                subY = false;
            }
            else if (twelveBit)
            {
                subX = br.ReadBit() != 0;
                subY = subX && br.ReadBit() != 0;
            }
            else
            {
                subX = true;
                subY = false;
            }

            if (subX && subY) chromaSamplePosition = (int)br.ReadBits(2);
        }

        if (!monoChrome) br.Skip(1); // separate_uv_delta_q
        return new Av1Sps(profile, level, tier, highBitDepth, twelveBit, monoChrome, subX, subY, chromaSamplePosition, width, height);
    }

    private static byte[] RemoveEmulationPrevention(ReadOnlySpan<byte> data)
    {
        var output = new byte[data.Length];
        var count = 0;
        var zeros = 0;
        foreach (var b in data)
        {
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }

            output[count++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }

        return output.AsSpan(0, count).ToArray();
    }

    private readonly record struct HevcSps(int ProfileSpace, int Tier, int ProfileIdc, uint Compatibility, byte[] Constraint, int LevelIdc,
        int ChromaFormat, int BitDepthLumaMinus8, int BitDepthChromaMinus8, int NumTemporalLayers, int TemporalIdNested, int Width, int Height);

    private readonly record struct Av1Sps(int Profile, int Level, int Tier, bool HighBitDepth, bool TwelveBit, bool MonoChrome,
        bool SubsamplingX, bool SubsamplingY, int ChromaSamplePosition, int Width, int Height);
}

/// <summary>Iterates over the NAL units of an Annex B buffer without allocating.</summary>
internal ref struct AnnexBNals
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public AnnexBNals(ReadOnlySpan<byte> data)
    {
        _data = data;
        _pos = 0;
        Current = default;
    }

    public ReadOnlySpan<byte> Current { get; private set; }

    public bool MoveNext()
    {
        while (true)
        {
            var startCode = Find(_data, _pos);
            if (startCode < 0)
            {
                _pos = _data.Length;
                return false;
            }

            var start = startCode + 3;
            var next = Find(_data, start);
            var end = next < 0 ? _data.Length : next;
            _pos = next < 0 ? _data.Length : next;
            var length = end - start;
            while (length > 0 && _data[start + length - 1] == 0) length--;
            if (length > 0)
            {
                Current = _data.Slice(start, length);
                return true;
            }
        }
    }

    private static int Find(ReadOnlySpan<byte> data, int from)
    {
        for (var i = from; i + 2 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) return i;
        }

        return -1;
    }
}

internal sealed class BitWriter
{
    private readonly List<byte> _bytes = new();
    private int _current;
    private int _bits;

    public void Write(int value, int bits)
    {
        for (var i = bits - 1; i >= 0; i--)
        {
            _current = (_current << 1) | ((value >> i) & 1);
            _bits++;
            if (_bits == 8)
            {
                _bytes.Add((byte)_current);
                _current = 0;
                _bits = 0;
            }
        }
    }

    public void Write(uint value, int bits)
    {
        for (var i = bits - 1; i >= 0; i--)
        {
            _current = (_current << 1) | (int)((value >> i) & 1);
            _bits++;
            if (_bits == 8)
            {
                _bytes.Add((byte)_current);
                _current = 0;
                _bits = 0;
            }
        }
    }

    public void WriteBytes(ReadOnlySpan<byte> data)
    {
        if (_bits != 0) throw new InvalidOperationException("not byte aligned");
        foreach (var b in data) _bytes.Add(b);
    }

    public byte[] ToArray()
    {
        if (_bits != 0) throw new InvalidOperationException("not byte aligned");
        return _bytes.ToArray();
    }
}

/// <summary>Reads bits most significant first from RBSP data.</summary>
internal ref struct BitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _bit;

    public BitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _bit = 0;
    }

    private int Remaining => _data.Length * 8 - _bit;
    public int Position => _bit;

    public int ReadBit()
    {
        if (_bit >= _data.Length * 8) throw new InvalidDataException("bitstream ended");
        var b = (_data[_bit >> 3] >> (7 - (_bit & 7))) & 1;
        _bit++;
        return b;
    }

    public uint ReadBits(int count)
    {
        if (count < 0 || count > 32) throw new ArgumentOutOfRangeException(nameof(count));
        uint value = 0;
        for (var i = 0; i < count; i++) value = (value << 1) | (uint)ReadBit();
        return value;
    }

    public void Skip(int count)
    {
        if (count < 0 || count > Remaining) throw new InvalidDataException("bitstream ended");
        _bit += count;
    }

    public int ReadUe()
    {
        var zeros = 0;
        while (ReadBit() == 0)
        {
            zeros++;
            if (zeros > 31) throw new InvalidDataException("bad exp-golomb code");
        }

        if (zeros == 0) return 0;
        var value = (1u << zeros) - 1 + ReadBits(zeros);
        if (value > int.MaxValue) throw new InvalidDataException("bad exp-golomb value");
        return (int)value;
    }

    public int ReadSe()
    {
        var v = ReadUe();
        return (v & 1) != 0 ? (v + 1) / 2 : -(v / 2);
    }

    public uint ReadUvlc()
    {
        var zeros = 0;
        while (ReadBit() == 0)
        {
            zeros++;
            if (zeros >= 32) return uint.MaxValue;
        }

        if (zeros == 0) return 0;
        return (1u << zeros) - 1 + ReadBits(zeros);
    }
}
