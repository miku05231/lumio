namespace Lumio.Core;

/// <summary>Set of shard numbers 0..255.</summary>
unsafe struct ShardSet
{
    fixed ulong _bits[4];

    public readonly bool Has(int i) => (_bits[i >> 6] >> (i & 63) & 1) != 0;
    public void Add(int i) => _bits[i >> 6] |= 1UL << (i & 63);
    public void Clear() { for (int i = 0; i < 4; i++) _bits[i] = 0; }
}

/// <summary>Systematic Reed-Solomon with a Cauchy parity matrix (PROTOCOL.md 4.2). One instance per thread.</summary>
sealed class ReedSolomon
{
    public const int MaxShards = 255;

    readonly byte[] _matrix = new byte[128 * 128];
    readonly byte[] _inverse = new byte[128 * 128];
    readonly int[] _missing = new int[128];
    readonly int[] _rows = new int[128];
    byte[] _work = [];

    /// <summary>Writes one parity shard. Data shards lie at data[c * stride], each with shardSize bytes.</summary>
    public static void EncodeRow(ReadOnlySpan<byte> data, int stride, int dataShards, int shardSize, int row, Span<byte> parity)
    {
        parity = parity[..shardSize];
        parity.Clear();
        for (int c = 0; c < dataShards; c++)
            Gf256.MulAdd(data.Slice(c * stride, shardSize), parity, Gf256.Cauchy(row, c));
    }

    /// <summary>
    /// Restores the missing data shards in place. data holds dataShards * shardSize bytes, parity parityShards * shardSize.
    /// have tells which shards arrived (data first, then parity). Returns the number restored, or -1 when there are too few.
    /// </summary>
    public int Reconstruct(Span<byte> data, ReadOnlySpan<byte> parity, int shardSize, int dataShards, int parityShards, in ShardSet have)
    {
        int lost = 0, rows = 0;
        for (int c = 0; c < dataShards; c++)
        {
            if (have.Has(c)) continue;
            if (lost == parityShards || lost == _missing.Length) return -1;
            _missing[lost++] = c;
        }
        if (lost == 0) return 0;
        for (int r = 0; r < parityShards && rows < lost; r++)
            if (have.Has(dataShards + r)) _rows[rows++] = r;
        if (rows < lost) return -1;

        if (_work.Length < lost * shardSize) _work = GC.AllocateUninitializedArray<byte>(Math.Max(lost * shardSize, 64 * 1400));
        for (int i = 0; i < lost; i++)
        {
            // What the parity says about the missing shards alone.
            var rest = _work.AsSpan(i * shardSize, shardSize);
            parity.Slice(_rows[i] * shardSize, shardSize).CopyTo(rest);
            for (int c = 0; c < dataShards; c++)
                if (have.Has(c)) Gf256.MulAdd(data.Slice(c * shardSize, shardSize), rest, Gf256.Cauchy(_rows[i], c));
            for (int j = 0; j < lost; j++) _matrix[i * lost + j] = Gf256.Cauchy(_rows[i], _missing[j]);
        }
        Invert(lost);
        for (int j = 0; j < lost; j++)
        {
            var target = data.Slice(_missing[j] * shardSize, shardSize);
            target.Clear();
            for (int i = 0; i < lost; i++)
                Gf256.MulAdd(_work.AsSpan(i * shardSize, shardSize), target, _inverse[j * lost + i]);
        }
        return lost;
    }

    /// <summary>Gauss-Jordan. Every square part of a Cauchy matrix is regular, so a pivot always exists.</summary>
    void Invert(int n)
    {
        var m = _matrix;
        var v = _inverse;
        Array.Clear(v, 0, n * n);
        for (int i = 0; i < n; i++) v[i * n + i] = 1;
        for (int c = 0; c < n; c++)
        {
            int p = c;
            while (m[p * n + c] == 0) p++;
            if (p != c)
                for (int k = 0; k < n; k++)
                {
                    (m[p * n + k], m[c * n + k]) = (m[c * n + k], m[p * n + k]);
                    (v[p * n + k], v[c * n + k]) = (v[c * n + k], v[p * n + k]);
                }
            byte f = Gf256.Inverse(m[c * n + c]);
            for (int k = 0; k < n; k++)
            {
                m[c * n + k] = Gf256.Mul(f, m[c * n + k]);
                v[c * n + k] = Gf256.Mul(f, v[c * n + k]);
            }
            for (int r = 0; r < n; r++)
            {
                byte g = m[r * n + c];
                if (r == c || g == 0) continue;
                Gf256.MulAdd(m.AsSpan(c * n, n), m.AsSpan(r * n, n), g);
                Gf256.MulAdd(v.AsSpan(c * n, n), v.AsSpan(r * n, n), g);
            }
        }
    }
}
