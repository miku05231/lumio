using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Lumio.Core;

/// <summary>Arithmetic in GF(2^8) with polynomial 0x11D.</summary>
static class Gf256
{
    static readonly byte[] Table = new byte[65536];
    static readonly byte[] InverseTable = new byte[256];
    // For each factor 16 products of the low nibble, then 16 products of the high nibble.
    static readonly byte[] Nibbles = GC.AllocateArray<byte>(256 * 32, true);

    static Gf256()
    {
        var exp = new byte[510];
        var log = new int[256];
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            exp[i] = exp[i + 255] = (byte)x;
            log[x] = i;
            x <<= 1;
            if (x > 255) x ^= 0x11D;
        }
        for (int a = 1; a < 256; a++)
        {
            InverseTable[a] = exp[255 - log[a]];
            for (int b = 1; b < 256; b++) Table[a << 8 | b] = exp[log[a] + log[b]];
            for (int n = 0; n < 16; n++)
            {
                Nibbles[a * 32 + n] = Table[a << 8 | n];
                Nibbles[a * 32 + 16 + n] = Table[a << 8 | n << 4];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Mul(int a, int b) => Table[a << 8 | b];

    public static byte Inverse(int a) => a != 0 ? InverseTable[a] : throw new DivideByZeroException();

    /// <summary>Parity coefficient of PROTOCOL.md 4.2.</summary>
    public static byte Cauchy(int row, int column) => Inverse(255 - row ^ column);

    /// <summary>target ^= factor * source, over the length of source.</summary>
    public static void MulAdd(ReadOnlySpan<byte> source, Span<byte> target, byte factor)
    {
        if (target.Length < source.Length) throw new ArgumentException("target is too short");
        if (factor == 0) return;
        ref byte s = ref MemoryMarshal.GetReference(source);
        ref byte t = ref MemoryMarshal.GetReference(target);
        int i = 0, n = source.Length;
        if (Avx2.IsSupported && n >= 32)
        {
            ref byte nib = ref Nibbles[factor * 32];
            var lo = Vector256.Create(Vector128.LoadUnsafe(ref nib), Vector128.LoadUnsafe(ref nib));
            var hi = Vector256.Create(Vector128.LoadUnsafe(ref nib, 16), Vector128.LoadUnsafe(ref nib, 16));
            var mask = Vector256.Create((byte)15);
            for (; i <= n - 32; i += 32)
            {
                var v = Vector256.LoadUnsafe(ref s, (nuint)i);
                var p = Avx2.Xor(Avx2.Shuffle(lo, Avx2.And(v, mask)),
                                 Avx2.Shuffle(hi, Avx2.And(Avx2.ShiftRightLogical(v.AsUInt16(), 4).AsByte(), mask)));
                (p ^ Vector256.LoadUnsafe(ref t, (nuint)i)).StoreUnsafe(ref t, (nuint)i);
            }
        }
        if (Ssse3.IsSupported && n - i >= 16)
        {
            ref byte nib = ref Nibbles[factor * 32];
            var lo = Vector128.LoadUnsafe(ref nib);
            var hi = Vector128.LoadUnsafe(ref nib, 16);
            var mask = Vector128.Create((byte)15);
            for (; i <= n - 16; i += 16)
            {
                var v = Vector128.LoadUnsafe(ref s, (nuint)i);
                var p = Sse2.Xor(Ssse3.Shuffle(lo, Sse2.And(v, mask)),
                                 Ssse3.Shuffle(hi, Sse2.And(Sse2.ShiftRightLogical(v.AsUInt16(), 4).AsByte(), mask)));
                (p ^ Vector128.LoadUnsafe(ref t, (nuint)i)).StoreUnsafe(ref t, (nuint)i);
            }
        }
        MulAddScalar(source[i..], target[i..], factor);
    }

    /// <summary>The path without SIMD; also finishes the tail of the SIMD path.</summary>
    public static void MulAddScalar(ReadOnlySpan<byte> source, Span<byte> target, byte factor)
    {
        var row = new ReadOnlySpan<byte>(Table, factor << 8, 256);
        target = target[..source.Length];
        for (int i = 0; i < source.Length; i++) target[i] ^= row[source[i]];
    }
}
