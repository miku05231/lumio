using System.Buffers.Binary;
using System.IO.Compression;

namespace Lumio.Media;

/// <summary>Minimal PNG writer for pointer images and snapshots.</summary>
internal static class Png
{
    private static readonly uint[] CrcTable = BuildCrc();

    /// <param name="bgra">Pixels in B, G, R, A order (straight alpha).</param>
    /// <param name="alpha">False writes an RGB file and ignores the fourth byte.</param>
    public static byte[] Encode(ReadOnlySpan<byte> bgra, int width, int height, int stride, bool alpha)
    {
        var channels = alpha ? 4 : 3;
        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Fastest, true))
        {
            var row = new byte[1 + width * channels];
            var above = new byte[width * channels];
            for (var y = 0; y < height; y++)
            {
                var src = bgra.Slice(y * stride, width * 4);
                row[0] = 2; // "up" filter: flat screens become runs of zero
                for (int x = 0, o = 0; x < width; x++, o += channels)
                {
                    byte r = src[x * 4 + 2], g = src[x * 4 + 1], b = src[x * 4];
                    row[o + 1] = (byte)(r - above[o]); above[o] = r;
                    row[o + 2] = (byte)(g - above[o + 1]); above[o + 1] = g;
                    row[o + 3] = (byte)(b - above[o + 2]); above[o + 2] = b;
                    if (!alpha) continue;
                    var a = src[x * 4 + 3];
                    row[o + 4] = (byte)(a - above[o + 3]); above[o + 3] = a;
                }

                z.Write(row);
            }
        }

        using var file = new MemoryStream();
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        Span<byte> head = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, width);
        BinaryPrimitives.WriteInt32BigEndian(head[4..], height);
        head[8] = 8;
        head[9] = (byte)(alpha ? 6 : 2);
        head[10..].Clear();
        Chunk(file, "IHDR"u8, head);
        Chunk(file, "sRGB"u8, [0]);
        Chunk(file, "IDAT"u8, packed.GetBuffer().AsSpan(0, (int)packed.Length));
        Chunk(file, "IEND"u8, default);
        return file.ToArray();
    }

    private static void Chunk(Stream to, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(n, data.Length);
        to.Write(n);
        to.Write(type);
        to.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(n, ~Crc(Crc(uint.MaxValue, type), data));
        to.Write(n);
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 255] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrc()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[i] = c;
        }

        return t;
    }
}
