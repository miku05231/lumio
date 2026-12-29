using System.Text.Json;
using Lumio.Core;

namespace Lumio.Tests;

/// <summary>Checks the Core against the reference vectors in docs/*-vectors.json.</summary>
public static class VectorsTests
{
    public static readonly List<TestCase> Cases =
    [
        new("vectors", "crypto: finite field vectors (multiply, inverse, cauchy)", GfVectors, 10000),
        new("vectors", "crypto: finite field SIMD MulAdd equals scalar", GfSimd, 15000),
        new("vectors", "crypto: datagram vectors (nonce, aad, seal, open)", DatagramVectors, 10000),
        new("vectors", "crypto: pairing vectors (commit, sas, code) and device ids", PairingVectors, 10000),
        new("vectors", "fec: layout, parity and every erasure case from the vectors", FecVectors, 20000),
    ];

    static JsonDocument Load(string name) => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(TestPaths.RepoRoot, "docs", name)));

    static Task GfVectors(TestContext ctx)
    {
        using var doc = Load("fec-vectors.json");
        var root = doc.RootElement;
        int count = 0;
        foreach (var m in root.GetProperty("multiply").EnumerateArray())
        {
            int a = m.GetProperty("a").GetInt32(), b = m.GetProperty("b").GetInt32(), p = m.GetProperty("product").GetInt32();
            Check.Equal(p, (int)Gf256.Mul(a, b), $"multiply {a} * {b}");
            count++;
        }
        foreach (var inv in root.GetProperty("inverse").EnumerateArray())
        {
            int a = inv.GetProperty("a").GetInt32(), expected = inv.GetProperty("inverse").GetInt32();
            byte got = Gf256.Inverse(a);
            Check.Equal(expected, (int)got, $"inverse of {a}");
            Check.Equal(1, (int)Gf256.Mul(a, got), $"a * inverse(a) for {a}");
        }
        foreach (var c in root.GetProperty("coefficients").EnumerateArray())
        {
            int row = c.GetProperty("row").GetInt32(), col = c.GetProperty("column").GetInt32(), value = c.GetProperty("value").GetInt32();
            Check.Equal(value, (int)Gf256.Cauchy(row, col), $"cauchy({row},{col})");
        }
        // Full table sweep beyond the sample vectors: every product against the polynomial definition.
        for (int a = 0; a < 256; a++)
        {
            for (int b = 0; b < 256; b++)
            {
                int got = Gf256.Mul(a, b);
                int check = SlowMul(a, b);
                if (got != check) throw new Exception($"multiply mismatch {a}*{b}: {got} expected {check}");
            }
            if (a != 0 && Gf256.Mul(a, Gf256.Inverse(a)) != 1) throw new Exception($"inverse check failed for {a}");
        }
        Check.Throws<DivideByZeroException>(() => Gf256.Inverse(0), "inverse of zero");
        ctx.Say($"checked {count} sample products, inverses, coefficients and all 65536 products");
        return Task.CompletedTask;
    }

    static int SlowMul(int a, int b)
    {
        int result = 0;
        while (b != 0)
        {
            if ((b & 1) != 0) result ^= a;
            a <<= 1;
            if ((a & 0x100) != 0) a ^= 0x11D;
            b >>= 1;
        }
        return result;
    }

    static Task GfSimd(TestContext ctx)
    {
        var rng = new Rng(0x51D);
        byte[] factors = [0, 1, 2, 3, 4, 7, 15, 16, 17, 31, 32, 63, 64, 85, 127, 128, 129, 170, 200, 253, 254, 255];
        int[] lengths = [0, 1, 2, 3, 7, 15, 16, 17, 31, 32, 33, 47, 48, 49, 63, 64, 65, 95, 96, 97, 127, 128, 129, 255, 256, 257, 511, 1000, 1354, 4096];
        int checks = 0;
        foreach (byte factor in factors)
        {
            foreach (int len in lengths)
            {
                var source = new byte[len];
                var target = new byte[len];
                var reference = new byte[len];
                rng.NextBytes(source);
                rng.NextBytes(target);
                target.CopyTo(reference, 0);
                Gf256.MulAddScalar(source, reference, factor);
                Gf256.MulAdd(source, target, factor);
                for (int i = 0; i < len; i++)
                {
                    if (target[i] == reference[i]) continue;
                    throw new Exception($"MulAdd factor {factor} length {len}: byte {i} got {target[i]} expected {reference[i]}");
                }
                checks++;
            }
        }
        // Every source byte value against every factor, through the SIMD path.
        for (int factor = 0; factor < 256; factor++)
        {
            var source = new byte[512];
            for (int i = 0; i < 512; i++) source[i] = (byte)i;
            var target = new byte[512];
            Gf256.MulAdd(source, target, (byte)factor);
            for (int i = 0; i < 512; i++)
            {
                byte expected = Gf256.Mul(factor, source[i]);
                if (target[i] != expected) throw new Exception($"MulAdd factor {factor} source byte {source[i]}: got {target[i]} expected {expected}");
            }
            var scalar = new byte[512];
            Gf256.MulAddScalar(source, scalar, (byte)factor);
            if (!scalar.AsSpan().SequenceEqual(target)) throw new Exception($"SIMD and scalar differ for factor {factor}");
        }
        // Accumulation into a non-zero target over several shards equals summing the contributions.
        var accumulated = new byte[333];
        var source2 = new byte[333];
        rng.NextBytes(source2);
        rng.NextBytes(accumulated);
        var expected2 = (byte[])accumulated.Clone();
        foreach (byte f in new byte[] { 3, 77, 200, 1 })
        {
            Gf256.MulAdd(source2, accumulated, f);
            Gf256.MulAddScalar(source2, expected2, f);
        }
        Check.True(accumulated.AsSpan().SequenceEqual(expected2), "accumulated MulAdd equals scalar accumulation");
        Check.Throws<ArgumentException>(() =>
        {
            Span<byte> small = stackalloc byte[9];
            Gf256.MulAdd(new byte[10], small, 3);
        }, "MulAdd with a target shorter than the source");
        ctx.Say($"{checks} factor/length combinations plus all 256 factors over all byte values");
        return Task.CompletedTask;
    }

    static Task DatagramVectors(TestContext ctx)
    {
        using var doc = Load("crypto-vectors.json");
        int count = 0;
        foreach (var d in doc.RootElement.GetProperty("datagrams").EnumerateArray())
        {
            string name = d.GetProperty("name").GetString()!;
            byte[] key = Hex.Bytes(d.GetProperty("key").GetString()!);
            byte[] salt = Hex.Bytes(d.GetProperty("salt").GetString()!);
            byte type = (byte)d.GetProperty("type").GetInt32();
            byte dir = (byte)d.GetProperty("dir").GetInt32();
            int streamId = d.GetProperty("streamId").GetInt32();
            uint seq = d.GetProperty("seq").GetUInt32();
            byte[] expectedNonce = Hex.Bytes(d.GetProperty("nonce").GetString()!);
            byte[] expectedAad = Hex.Bytes(d.GetProperty("aad").GetString()!);
            byte[] payload = Hex.Bytes(d.GetProperty("payload").GetString()!);
            byte[] expected = Hex.Bytes(d.GetProperty("datagram").GetString()!);

            var nonce = new byte[12];
            Datagram.Nonce(salt, type, dir, seq, nonce);
            Check.True(nonce.AsSpan().SequenceEqual(expectedNonce), $"{name}: nonce");
            Check.True(expectedAad.AsSpan().SequenceEqual(expected.AsSpan(0, 8)), $"{name}: aad is the header");
            Check.Equal(payload.Length + Datagram.Overhead, expected.Length, $"{name}: datagram length");

            var keys = new MediaKeys(key, salt, (ushort)streamId);
            var datagram = new byte[expected.Length];
            payload.CopyTo(datagram, Datagram.Header);
            using (var sealer = new DatagramSealer(keys, (MediaType)type, (MediaDir)dir))
            {
                Check.Equal(0u, sealer.Next, $"{name}: fresh sealer starts at zero");
                sealer.SetNextForTest(seq);
                uint used = sealer.Seal(datagram);
                Check.Equal(seq, used, $"{name}: Seal returns the sequence it used");
                Check.Equal(seq + 1, sealer.Next, $"{name}: next sequence after Seal");
            }
            Check.True(datagram.AsSpan().SequenceEqual(expected), $"{name}: sealed datagram equals the vector");

            var copy = (byte[])expected.Clone();
            using var opener = new DatagramOpener(keys, (MediaDir)dir);
            bool ok = opener.TryOpen(copy, out MediaType gotType, out uint gotSeq, out Span<byte> gotPayload, out bool newest);
            Check.True(ok, $"{name}: opener accepts the vector");
            Check.Equal((MediaType)type, gotType, $"{name}: opened type");
            Check.Equal(seq, gotSeq, $"{name}: opened sequence");
            Check.True(newest, $"{name}: first opened datagram is newest");
            Check.True(gotPayload.SequenceEqual(payload), $"{name}: opened payload equals original plaintext");

            var duplicate = (byte[])expected.Clone();
            Check.True(!opener.TryOpen(duplicate, out _, out _, out _, out _), $"{name}: duplicate is refused");

            // Any single bit changed in AAD, ciphertext or tag must fail authentication.
            for (int i = 0; i < expected.Length; i += Math.Max(1, expected.Length / 23))
            {
                var bad = (byte[])expected.Clone();
                bad[i] ^= 0x01;
                using var o = new DatagramOpener(keys, (MediaDir)dir);
                if (o.TryOpen(bad, out _, out _, out _, out _)) throw new Exception($"{name}: tampered byte {i} was accepted");
            }
            var lastBit = (byte[])expected.Clone();
            lastBit[^1] ^= 0x80;
            using (var o = new DatagramOpener(keys, (MediaDir)dir))
                Check.True(!o.TryOpen(lastBit, out _, out _, out _, out _), $"{name}: tampered tag");

            using (var wrongDir = new DatagramOpener(keys, (MediaDir)(1 - dir)))
            {
                var x = (byte[])expected.Clone();
                Check.True(!wrongDir.TryOpen(x, out _, out _, out _, out _), $"{name}: wrong direction refused");
            }
            var wrongKey = (byte[])key.Clone();
            wrongKey[0] ^= 0x40;
            using (var o = new DatagramOpener(new MediaKeys(wrongKey, salt, (ushort)streamId), (MediaDir)dir))
            {
                var x = (byte[])expected.Clone();
                Check.True(!o.TryOpen(x, out _, out _, out _, out _), $"{name}: wrong key refused");
            }
            var wrongStream = (byte[])expected.Clone();
            wrongStream[2] ^= 0x01;
            using (var o = new DatagramOpener(keys, (MediaDir)dir))
                Check.True(!o.TryOpen(wrongStream, out _, out _, out _, out _), $"{name}: wrong stream id refused");
            var truncated = expected.AsSpan(0, expected.Length - 1).ToArray();
            using (var o = new DatagramOpener(keys, (MediaDir)dir))
                Check.True(!o.TryOpen(truncated, out _, out _, out _, out _), $"{name}: truncated datagram refused");
            ctx.Say($"{name}: {expected.Length} bytes");
            count++;
        }
        Check.Equal(6, count, "expected six datagram vectors");
        return Task.CompletedTask;
    }

    static Task PairingVectors(TestContext ctx)
    {
        using var doc = Load("crypto-vectors.json");
        var root = doc.RootElement;
        int pairings = 0;
        foreach (var p in root.GetProperty("pairing").EnumerateArray())
        {
            string name = p.GetProperty("name").GetString()!;
            byte[] vn = Convert.FromBase64String(p.GetProperty("viewerNonceBase64").GetString()!);
            byte[] hn = Convert.FromBase64String(p.GetProperty("hostNonceBase64").GetString()!);
            Check.Equal(32, vn.Length, $"{name}: viewer nonce length");
            Check.Equal(32, hn.Length, $"{name}: host nonce length");
            Check.Equal(p.GetProperty("viewerNonce").GetString(), Hex.Of(vn), $"{name}: viewer nonce hex");
            Check.Equal(p.GetProperty("hostNonce").GetString(), Hex.Of(hn), $"{name}: host nonce hex");
            Check.Equal(p.GetProperty("commitBase64").GetString(), Convert.ToBase64String(PairingCode.Commit(vn)), $"{name}: commitment");
            byte[] vfp = Hex.Bytes(p.GetProperty("viewerFingerprint").GetString()!);
            byte[] hfp = Hex.Bytes(p.GetProperty("hostFingerprint").GetString()!);
            Check.Equal(32, vfp.Length, $"{name}: viewer fingerprint length");
            Check.Equal(32, hfp.Length, $"{name}: host fingerprint length");
            Check.Equal(p.GetProperty("sasSha256").GetString(), Hex.Of(PairingCode.Sas(vfp, hfp, vn, hn)), $"{name}: sas digest");
            string code = PairingCode.Code(vfp, hfp, vn, hn);
            Check.Equal(p.GetProperty("code").GetString(), code, $"{name}: code");
            Check.Equal(6, code.Length, $"{name}: code has six digits");
            ctx.Say($"{name}: code {code}");
            pairings++;
        }
        Check.Equal(4, pairings, "expected four pairing vectors");
        int ids = 0;
        foreach (var d in root.GetProperty("deviceIds").EnumerateArray())
        {
            string fp = d.GetProperty("fingerprint").GetString()!;
            string expected = d.GetProperty("deviceId").GetString()!;
            Check.Equal(expected, DeviceIds.FromFingerprint(Hex.Bytes(fp)), $"device id of {fp[..8]}...");
            Check.True(DeviceIds.ParseFingerprint(fp)!.AsSpan().SequenceEqual(Hex.Bytes(fp)), "parse fingerprint round trip");
            ids++;
        }
        Check.Equal(4, ids, "expected four device id vectors");
        foreach (string bad in new[] { "", "zz", "ABCDEF", new string('a', 63), new string('a', 65), new string('A', 64) })
            Check.True(DeviceIds.ParseFingerprint(bad) == null, $"invalid fingerprint rejected: {bad.Length} chars");
        return Task.CompletedTask;
    }

    static Task FecVectors(TestContext ctx)
    {
        using var doc = Load("fec-vectors.json");
        var root = doc.RootElement;
        Check.Equal("0x11D", root.GetProperty("polynomial").GetString(), "field polynomial");
        var rs = new ReedSolomon();
        int frames = 0, cases = 0;
        foreach (var f in root.GetProperty("frames").EnumerateArray())
        {
            string name = f.GetProperty("name").GetString()!;
            int frameSize = f.GetProperty("frameSize").GetInt32();
            int shardSize = f.GetProperty("shardSize").GetInt32();
            int fec = f.GetProperty("fecPercent").GetInt32();
            int totalShards = f.GetProperty("totalShards").GetInt32();
            int blockCount = f.GetProperty("blockCount").GetInt32();
            byte[] frameBytes = Hex.Bytes(f.GetProperty("frame").GetString()!);
            Check.Equal(frameSize, frameBytes.Length, $"{name}: frame byte length");

            var layout = new VideoLayout(frameSize, shardSize);
            Check.Equal(shardSize, layout.ShardSize, $"{name}: layout shard size");
            Check.Equal(frameSize, layout.FrameSize, $"{name}: layout frame size");
            Check.Equal(totalShards, layout.Total, $"{name}: total data shards");
            Check.Equal(blockCount, layout.Blocks, $"{name}: block count");
            Check.True(layout.Total <= VideoLayout.MaxFrame(shardSize), $"{name}: frame fits the layout limit");

            var blocks = f.GetProperty("blocks").EnumerateArray().ToList();
            Check.Equal(blockCount, blocks.Count, $"{name}: block entries");
            for (int b = 0; b < blockCount; b++)
            {
                var blk = blocks[b];
                int first = blk.GetProperty("firstShard").GetInt32();
                int dataShards = blk.GetProperty("dataShards").GetInt32();
                int parityShards = blk.GetProperty("parityShards").GetInt32();
                Check.Equal(first, layout.FirstShard(b), $"{name}: block {b} first shard");
                Check.Equal(dataShards, layout.DataShards(b), $"{name}: block {b} data shards");
                Check.Equal(parityShards, layout.ParityShards(b, fec), $"{name}: block {b} parity shards");
                Check.True(dataShards + parityShards <= 255, $"{name}: block {b} fits 255 shards");

                // Original data shards of this block, zero padded to shardSize, laid out contiguously.
                var original = new byte[dataShards * shardSize];
                for (int c = 0; c < dataShards; c++)
                {
                    int from = (first + c) * shardSize;
                    int n = Math.Clamp(frameSize - from, 0, shardSize);
                    if (n > 0) frameBytes.AsSpan(from, n).CopyTo(original.AsSpan(c * shardSize));
                }

                // Parity computed with the public encoder.
                var parity = new byte[parityShards * shardSize];
                for (int r = 0; r < parityShards; r++)
                    ReedSolomon.EncodeRow(original, shardSize, dataShards, shardSize, r, parity.AsSpan(r * shardSize, shardSize));
                var expectedParity = blk.GetProperty("parity").EnumerateArray().Select(x => Hex.Bytes(x.GetString()!)).ToList();
                Check.Equal(parityShards, expectedParity.Count, $"{name} block {b}: parity shard count in vector");
                for (int r = 0; r < parityShards; r++)
                {
                    if (!parity.AsSpan(r * shardSize, shardSize).SequenceEqual(expectedParity[r]))
                        throw new Exception($"{name} block {b}: parity {r} does not match the vector");
                }

                foreach (var er in blk.GetProperty("erasures").EnumerateArray())
                {
                    var lostElement = er.GetProperty("lost");
                    // The vectors write "lost" either as a space separated string or as an array of numbers.
                    HashSet<int> lost = lostElement.ValueKind == JsonValueKind.String
                        ? lostElement.GetString()!.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet()
                        : lostElement.EnumerateArray().Select(x => x.GetInt32()).ToHashSet();
                    string lostText = string.Join(" ", lost.OrderBy(x => x));
                    bool recoverable = er.GetProperty("recoverable").GetBoolean();
                    int totalHere = dataShards + parityShards;
                    if (lost.Any(x => x < 0 || x >= totalHere)) throw new Exception($"{name}: erasure index outside the block: {lostText}");
                    var have = new ShardSet();
                    for (int i = 0; i < totalHere; i++) if (!lost.Contains(i)) have.Add(i);
                    var work = (byte[])original.Clone();
                    var haveParity = new byte[parityShards * shardSize];
                    for (int r = 0; r < parityShards; r++)
                        if (!lost.Contains(dataShards + r)) parity.AsSpan(r * shardSize, shardSize).CopyTo(haveParity.AsSpan(r * shardSize));
                    int result = rs.Reconstruct(work, haveParity, shardSize, dataShards, parityShards, have);
                    int lostData = Enumerable.Range(0, dataShards).Count(lost.Contains);
                    if (!recoverable)
                    {
                        // The vector is only unrecoverable when fewer than lostData parity shards remain.
                        Check.True(lostData > parityShards - lost.Count(x => x >= dataShards), $"{name} block {b} lost [{lostText}]: vector claims unrecoverable");
                        if (result != -1) throw new Exception($"{name} block {b} lost [{lostText}]: expected -1, got {result}");
                    }
                    else
                    {
                        Check.Equal(lostData, result, $"{name} block {b} lost [{lostText}]: restored count");
                        if (!work.AsSpan().SequenceEqual(original)) throw new Exception($"{name} block {b} lost [{lostText}]: restored data differs from the original");
                    }
                    cases++;
                }
            }
            ctx.Say($"{name}: {frameSize} bytes, {totalShards} data shards, {blockCount} block(s)");
            frames++;
        }
        Check.Equal(10, frames, "expected ten fec frames");
        ctx.Say($"{cases} erasure cases checked");
        return Task.CompletedTask;
    }
}
