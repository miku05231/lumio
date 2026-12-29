using System.Buffers.Binary;

namespace Lumio.Core;

/// <summary>How a frame is cut into shards and blocks. Both sides derive it from frame size and shard size.</summary>
readonly struct VideoLayout
{
    public const int BlockShards = 160;
    public const int MaxFrameBytes = 32 << 20;

    public readonly int FrameSize, ShardSize, Total, Blocks;
    readonly int _base, _rest;

    public VideoLayout(int frameSize, int shardSize)
    {
        FrameSize = frameSize;
        ShardSize = shardSize;
        Total = (int)(((long)frameSize + shardSize - 1) / shardSize);
        Blocks = (Total + BlockShards - 1) / BlockShards;
        _base = Total / Blocks;
        _rest = Total % Blocks;
    }

    /// <summary>The largest frame that fits into 255 blocks of this shard size.</summary>
    public static int MaxFrame(int shardSize) => (int)Math.Min(MaxFrameBytes, 255L * BlockShards * shardSize);

    /// <summary>Shard size for a frame: as few shards as possible, then no larger than needed.</summary>
    public static int ChooseShardSize(int frameSize, int maxShard)
    {
        int count = (frameSize + maxShard - 1) / maxShard;
        return (frameSize + count - 1) / count;
    }

    public int DataShards(int block) => _base + (block < _rest ? 1 : 0);
    public int FirstShard(int block) => block * _base + Math.Min(block, _rest);

    public int ParityShards(int block, int fecPercent)
    {
        int data = DataShards(block);
        return Math.Max(Total > 1 ? 2 : 1, (data * fecPercent + 99) / 100);
    }
}

/// <summary>The 22 bytes before each video shard.</summary>
struct VideoHeader
{
    public const int Size = 22;

    public uint FrameIndex, FrameSize, CaptureUs;
    public ushort EncodeUs10;
    public bool Key;
    public byte Block, BlockCount, Shard, DataShards, ParityShards;
    public ushort ShardSize;

    public readonly void Write(Span<byte> p)
    {
        BinaryPrimitives.WriteUInt32BigEndian(p, FrameIndex);
        BinaryPrimitives.WriteUInt32BigEndian(p[4..], FrameSize);
        BinaryPrimitives.WriteUInt32BigEndian(p[8..], CaptureUs);
        BinaryPrimitives.WriteUInt16BigEndian(p[12..], EncodeUs10);
        p[14] = Key ? (byte)1 : (byte)0;
        p[15] = Block;
        p[16] = BlockCount;
        p[17] = Shard;
        p[18] = DataShards;
        p[19] = ParityShards;
        BinaryPrimitives.WriteUInt16BigEndian(p[20..], ShardSize);
    }

    /// <summary>False unless every field agrees with the others and with the length of the payload.</summary>
    public static bool TryRead(ReadOnlySpan<byte> p, out VideoHeader h, out VideoLayout layout)
    {
        h = default;
        layout = default;
        if (p.Length <= Size) return false;
        h.FrameIndex = BinaryPrimitives.ReadUInt32BigEndian(p);
        h.FrameSize = BinaryPrimitives.ReadUInt32BigEndian(p[4..]);
        h.CaptureUs = BinaryPrimitives.ReadUInt32BigEndian(p[8..]);
        h.EncodeUs10 = BinaryPrimitives.ReadUInt16BigEndian(p[12..]);
        h.Key = (p[14] & 1) != 0;
        h.Block = p[15];
        h.BlockCount = p[16];
        h.Shard = p[17];
        h.DataShards = p[18];
        h.ParityShards = p[19];
        h.ShardSize = BinaryPrimitives.ReadUInt16BigEndian(p[20..]);
        if (h.ShardSize == 0 || h.ShardSize != p.Length - Size) return false;
        if (h.FrameSize == 0 || h.FrameSize > VideoLayout.MaxFrame(h.ShardSize)) return false;
        layout = new VideoLayout((int)h.FrameSize, h.ShardSize);
        return h.BlockCount == layout.Blocks && h.Block < h.BlockCount && h.DataShards == layout.DataShards(h.Block)
            && h.DataShards + h.ParityShards <= ReedSolomon.MaxShards && h.Shard < h.DataShards + h.ParityShards;
    }
}
