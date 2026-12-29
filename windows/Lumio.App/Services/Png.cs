using System.Buffers.Binary;
using System.IO.Compression;

namespace Lumio.App.Services;

/// <summary>Writes opaque BGRA pixels as PNG. Used for snapshots and stored device pictures.</summary>
public static class Png
{
    private static readonly uint[] Table = MakeTable();

    public static byte[] Encode(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        using var body = new MemoryStream();
        using (var z = new ZLibStream(body, CompressionLevel.Fastest, true))
        {
            var row = new byte[1 + width * 3];
            for (int y = 0; y < height; y++)
            {
                var src = bgra.Slice(y * stride, width * 4);
                // "Sub" filter: cheap and good for screen pictures.
                row[0] = 1;
                byte pr = 0, pg = 0, pb = 0;
                for (int x = 0, d = 1; x < width; x++, d += 3)
                {
                    byte b = src[x * 4], g = src[x * 4 + 1], r = src[x * 4 + 2];
                    row[d] = (byte)(r - pr); row[d + 1] = (byte)(g - pg); row[d + 2] = (byte)(b - pb);
                    (pr, pg, pb) = (r, g, b);
                }
                z.Write(row);
            }
        }
        using var file = new MemoryStream();
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var head = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, width);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4), height);
        head[8] = 8; head[9] = 2;
        Chunk(file, "IHDR"u8, head);
        Chunk(file, "IDAT"u8, body.GetBuffer().AsSpan(0, (int)body.Length));
        Chunk(file, "IEND"u8, default);
        return file.ToArray();
    }

    private static void Chunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(four, data.Length);
        s.Write(four);
        s.Write(type);
        s.Write(data);
        uint c = Crc(Crc(0xFFFFFFFF, type), data) ^ 0xFFFFFFFF;
        BinaryPrimitives.WriteUInt32BigEndian(four, c);
        s.Write(four);
    }

    private static uint Crc(uint c, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        return c;
    }

    private static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
