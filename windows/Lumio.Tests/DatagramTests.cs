using System.Buffers.Binary;
using System.Security.Cryptography;
using Lumio.Core;

namespace Lumio.Tests;

public static class DatagramTests
{
    public static readonly List<TestCase> Cases =
    [
        new("datagram", "replay window: duplicates, reordering, window edge and large jumps", _ => ReplayWindowModel(), 15000),
        new("datagram", "nonce: every sealed datagram uses a fresh sequence and never repeats a nonce", _ => NonceUniqueness(), 15000),
        new("datagram", "datagram auth: each type opens once, forgeries and count reuse are refused", _ => AuthPerType(), 15000),
        new("datagram", "nonce: seal refuses to wrap its counter after 2^32 datagrams", _ => CounterEnd(), 10000),
    ];

    static Task ReplayWindowModel()
    {
        var w = new ReplayWindow();
        Check.True(w.IsFresh(0), "empty window: seq 0 is fresh");
        Check.True(w.Accept(0), "the first accepted datagram is the newest");
        Check.Equal(0u, w.Highest, "highest after zero");
        Check.True(!w.IsFresh(0), "duplicate zero not fresh");
        for (uint s = 1; s <= 100; s++)
        {
            Check.True(w.IsFresh(s), $"in-order seq {s} fresh");
            Check.True(w.Accept(s), $"in-order seq {s} is newest");
            Check.Equal(s, w.Highest, "highest tracks the newest");
            Check.True(!w.IsFresh(s), $"seq {s} not fresh after accept");
            for (uint d = 0; d < s; d++) if (w.IsFresh(d)) throw new Exception($"duplicate {d} still fresh after accepting {s}");
        }
        // Out of order inside the window: fresh until accepted, then never again, and it does not move Highest.
        Check.True(w.IsFresh(3000), "a jump ahead is fresh");
        Check.True(w.Accept(3000), "a jump ahead is newest");
        Check.Equal(3000u, w.Highest, "highest after the jump");
        for (uint s = 2905; s < 3000; s++)
        {
            if (s <= 100) continue;
            Check.True(w.IsFresh(s), $"seq {s} within the window is fresh");
        }
        Check.True(w.IsFresh(2999), "2999 fresh");
        Check.True(!w.Accept(2999), "2999 accepted but not newest");
        Check.True(!w.IsFresh(2999), "2999 is a duplicate now");
        Check.Equal(3000u, w.Highest, "an older datagram does not move Highest");
        Check.True(w.IsFresh(150), "an unseen seq far behind 3000 is still inside the window");
        Check.True(w.IsFresh(0) == false, "zero was seen before");

        // Huge jump: everything before Highest-Size+1 is dead, the rest of the window is still open.
        Check.True(w.Accept(100_000), "a large jump is newest");
        for (uint s = 0; s <= 100; s++) Check.True(!w.IsFresh(s), $"old seq {s} stays dead after a jump");
        Check.True(!w.IsFresh(100_000 - ReplayWindow.Size), "seq Size behind is dead");
        Check.True(w.IsFresh(100_000 - ReplayWindow.Size + 1), "seq Size-1 behind is fresh");
        Check.True(w.IsFresh(99_999), "99_999 fresh");
        Check.True(!w.Accept(100), "dropped way behind: not newest");
        Check.True(!w.IsFresh(100), "dropped way behind: still not fresh");
        Check.True(!w.IsFresh(100_001 - 1 - ReplayWindow.Size), "boundary");

        // Boundary sweep at the window edge.
        var w2 = new ReplayWindow();
        Check.True(w2.Accept(5000), "fresh window accepts 5000");
        for (uint s = 905; s < 5000; s++)
        {
            Check.True(w2.IsFresh(s), $"{s} should be fresh");
            Check.True(!w2.Accept(s), $"{s} is older than 5000");
            Check.True(!w2.IsFresh(s), $"{s} now seen");
        }
        for (uint s = 5000 - ReplayWindow.Size; s < 905; s++) Check.True(!w2.IsFresh(s), $"{s} should be outside the window");

        // Seeded model comparison.
        var rng = new Rng(0xA11CE);
        var w3 = new ReplayWindow();
        var seen = new HashSet<uint>();
        uint highest = 0;
        bool any = false;
        for (int i = 0; i < 40_000; i++)
        {
            uint seq;
            double roll = rng.NextDouble();
            if (!any) seq = 0;
            else if (roll < 0.35) seq = seen.Count > 0 && rng.NextDouble() < 0.4 ? seen.ElementAt(rng.NextInt(Math.Min(seen.Count, 50))) : Math.Max(0, highest - (uint)rng.NextInt(4500));
            else if (roll < 0.8) seq = highest + 1 + (uint)rng.NextInt(5);
            else seq = highest + 1 + (uint)rng.NextInt(10_000);
            bool expectFresh = !any || seq > highest || (highest - seq < ReplayWindow.Size && !seen.Contains(seq));
            if (w3.IsFresh(seq) != expectFresh) throw new Exception($"model mismatch at seq {seq} highest {highest}: IsFresh={w3.IsFresh(seq)} expected {expectFresh}");
            if (!expectFresh) continue;
            bool expectNewest = !any || seq > highest;
            bool got = w3.Accept(seq);
            if (got != expectNewest) throw new Exception($"model mismatch at seq {seq}: Accept newest {got} expected {expectNewest}");
            seen.Add(seq);
            if (expectNewest) { highest = seq; any = true; }
            if (w3.Highest != highest) throw new Exception($"Highest mismatch: {w3.Highest} expected {highest}");
            if (w3.IsFresh(seq)) throw new Exception($"seq {seq} fresh right after Accept");
        }
        Console.WriteLine($"window model matched over 40000 operations; highest {w3.Highest}");
        return Task.CompletedTask;
    }

    static Task NonceUniqueness()
    {
        var rng = new Rng(4242);
        var key = new byte[16]; var salt = new byte[4]; rng.NextBytes(key); rng.NextBytes(salt);
        var seenNonces = new HashSet<string>();
        int sealedCount = 0;
        foreach (MediaDir dir in new[] { MediaDir.HostToViewer, MediaDir.ViewerToHost })
        {
            foreach (MediaType type in new[] { MediaType.Video, MediaType.Audio, MediaType.Input, MediaType.Hello, MediaType.Nack, MediaType.Probe })
            {
                using var sealer = new DatagramSealer(new MediaKeys(key, salt, 0xBEEF), type, dir);
                var payload = new byte[100];
                rng.NextBytes(payload);
                var expectedSeq = 0u;
                for (int i = 0; i < 40; i++)
                {
                    payload[0] = (byte)i;
                    var d = new byte[24 + payload.Length];
                    payload.CopyTo(d, 8);
                    uint seq = sealer.Seal(d);
                    Check.Equal(expectedSeq++, seq, $"seq {i} for {type}/{dir}");
                    var nonce = new byte[12];
                    Datagram.Nonce(salt, (byte)type, (byte)dir, seq, nonce);
                    string nhex = Hex.Of(nonce);
                    if (!seenNonces.Add(nhex)) throw new Exception($"nonce reused: {type}/{dir} seq {seq} nonce {nhex}");
                    Check.Equal(Hex.Of(salt), Hex.Of(nonce.AsSpan(0, 4)), "nonce starts with the salt");
                    Check.Equal((byte)type, nonce[4], "nonce carries the type");
                    Check.Equal((byte)dir, nonce[5], "nonce carries the direction");
                    Check.Equal((byte)0, nonce[6] | nonce[7], "nonce bytes 6..7 are zero");
                    Check.Equal(seq, BinaryPrimitives.ReadUInt32BigEndian(nonce.AsSpan(8)), "nonce ends with the big-endian sequence");
                    sealedCount++;
                }
                // The next nonce after 40 seals is for sequence 40, and differs from everything above by construction.
                Check.Equal(40u, sealer.Next, "next counter");
            }
        }
        // Same payload and same sealer, but sealing twice must never yield the same bytes because the sequence is in the nonce.
        using var a = new DatagramSealer(new MediaKeys(key, salt, 7), MediaType.Video, MediaDir.HostToViewer);
        var first = new byte[24 + 8]; var second = new byte[24 + 8];
        first.AsSpan(8, 8).Fill(0x33); second.AsSpan(8, 8).Fill(0x33);
        a.Seal(first); a.Seal(second);
        Check.True(!first.AsSpan().SequenceEqual(second), "two seals of equal content differ");
        Check.True(!first.AsSpan(8).SequenceEqual(second.AsSpan(8)), "ciphertext differs");
        Console.WriteLine($"{sealedCount} sealed datagrams across 6 types x 2 directions, all nonces distinct");
        return Task.CompletedTask;
    }

    static Task AuthPerType()
    {
        var rng = new Rng(0xBEEF);
        var key = new byte[16]; var salt = new byte[4]; rng.NextBytes(key); rng.NextBytes(salt);
        var keys = new MediaKeys(key, salt, 0x1357);
        using var opener = new DatagramOpener(keys, MediaDir.HostToViewer);
        var types = new[] { MediaType.Video, MediaType.Audio, MediaType.Input, MediaType.Hello, MediaType.Nack, MediaType.Probe };
        // Per (type, direction) the sequence counts from zero independently.
        foreach (var type in types)
        {
            using var sealer = new DatagramSealer(keys, type, MediaDir.HostToViewer);
            var sent = new List<(uint Seq, byte[] Payload, byte[] Datagram)>();
            for (int i = 0; i < 20; i++)
            {
                var payload = new byte[10 + i * 3];
                rng.NextBytes(payload);
                payload[0] = (byte)i;
                var d = new byte[24 + payload.Length];
                payload.CopyTo(d, 8);
                uint seq = sealer.Seal(d);
                Check.Equal((uint)i, seq, $"{type}: sequence starts at zero and counts per type");
                sent.Add((seq, payload, d));
            }
            // Deliver in an arbitrary order: all are accepted exactly once.
            var order = Enumerable.Range(0, sent.Count).OrderBy(_ => rng.Next()).ToList();
            long highestSeen = -1;
            foreach (int i in order)
            {
                var copy = (byte[])sent[i].Datagram.Clone();
                bool ok = opener.TryOpen(copy, out var t, out uint seq, out var payload, out bool newest);
                if (!ok) throw new Exception($"{type}: valid datagram seq {sent[i].Seq} refused (order position)");
                Check.Equal(type, t, "opened type");
                Check.Equal(sent[i].Seq, seq, "opened sequence");
                bool expectNewest = sent[i].Seq > highestSeen;
                Check.Equal(expectNewest, newest, $"newest flag for seq {sent[i].Seq} when highest seen was {highestSeen}");
                highestSeen = Math.Max(highestSeen, sent[i].Seq);
                Check.True(payload.SequenceEqual(sent[i].Payload), $"{type}: payload intact after opening out of order");
                var again = (byte[])sent[i].Datagram.Clone();
                Check.True(!opener.TryOpen(again, out _, out _, out _, out _), $"{type}: seq {sent[i].Seq} accepted twice");
            }
            // A valid datagram for a sequence long outside the window is refused as stale after a newer one.
            using var fresh = new DatagramSealer(keys, type, MediaDir.HostToViewer);
            fresh.SetNextForTest(100_000);
            var far = new byte[24 + 5];
            rng.NextBytes(far.AsSpan(8, 5));
            fresh.Seal(far);
            var fc = (byte[])far.Clone();
            Check.True(opener.TryOpen(fc, out _, out uint fseq, out _, out _) && fseq == 100_000, $"{type}: a far ahead valid datagram is accepted");
            // Everything below Highest-4095 is now stale even if it was never seen before.
            using var stale = new DatagramSealer(keys, type, MediaDir.HostToViewer);
            stale.SetNextForTest(10);
            var st = new byte[24 + 5];
            rng.NextBytes(st.AsSpan(8, 5));
            stale.Seal(st);
            var stc = (byte[])st.Clone();
            Check.True(!opener.TryOpen(stc, out _, out _, out _, out _), $"{type}: a valid but long stale datagram is refused");
        }
        // Forgeries: random bytes, valid-looking headers with a random tag, a bit flip in every position.
        for (int i = 0; i < 200; i++)
        {
            var junk = new byte[24 + rng.NextInt(200)];
            rng.NextBytes(junk);
            if (junk.Length >= 8) { junk[0] = (byte)(1 + rng.NextInt(6)); junk[1] = 0; junk[2] = 0x13; junk[3] = 0x57; }
            var copy = (byte[])junk.Clone();
            if (opener.TryOpen(copy, out _, out _, out _, out _)) throw new Exception("a random datagram passed authentication");
        }
        using (var s = new DatagramSealer(keys, MediaType.Video, MediaDir.HostToViewer))
        {
            var payload = new byte[64]; rng.NextBytes(payload);
            var d = new byte[88]; payload.CopyTo(d, 8); s.Seal(d);
            for (int i = 0; i < d.Length; i++)
            {
                var bad = (byte[])d.Clone(); bad[i] ^= (byte)(1 << (i % 8));
                using var o = new DatagramOpener(keys, MediaDir.HostToViewer);
                if (o.TryOpen(bad, out _, out _, out _, out _)) throw new Exception($"a datagram with byte {i} flipped passed authentication");
            }
        }
        Console.WriteLine("6 types x independent counters checked; out-of-order accepted once; stale and forged datagrams refused");
        return Task.CompletedTask;
    }

    static Task CounterEnd()
    {
        var rng = new Rng(99);
        var key = new byte[16]; var salt = new byte[4]; rng.NextBytes(key); rng.NextBytes(salt);
        var keys = new MediaKeys(key, salt, 1);
        using var sealer = new DatagramSealer(keys, MediaType.Video, MediaDir.HostToViewer);
        var d = new byte[24 + 32];
        sealer.SetNextForTest(uint.MaxValue - 1);
        Check.Equal(uint.MaxValue - 1, sealer.Next, "Next reports the counter about to be used");
        Check.Equal(uint.MaxValue - 1, sealer.Seal(d), "the last usable sequence is issued once");
        Check.Equal(uint.MaxValue, sealer.Next, "counter reaches the guard value");
        Check.Throws<InvalidOperationException>(() => sealer.Seal(d), "sealing at the guard refuses instead of wrapping to zero");
        Check.Equal(uint.MaxValue, sealer.Next, "counter still does not wrap");
        // A fresh sealer at the guard also refuses before touching the datagram.
        using var atGuard = new DatagramSealer(keys, MediaType.Video, MediaDir.HostToViewer);
        atGuard.SetNextForTest(uint.MaxValue);
        Check.Throws<InvalidOperationException>(() => atGuard.Seal(d), "guard sequence is never issued");
        Check.Equal(uint.MaxValue, atGuard.Next, "guard stays in place");
        var nonce = new byte[12];
        Datagram.Nonce(salt, 1, 0, uint.MaxValue, nonce);
        Check.Equal("0000", Hex.Of(nonce.AsSpan(6, 2)), "bytes 6..7 of the nonce are zero");
        Check.Equal("ffffffff", Hex.Of(nonce.AsSpan(8, 4)), "seq is big-endian at bytes 8..11");
        Check.Equal(Hex.Of(salt), Hex.Of(nonce.AsSpan(0, 4)), "salt occupies bytes 0..3");
        Check.Equal((byte)1, nonce[4], "type at byte 4");
        Check.Equal((byte)0, nonce[5], "direction at byte 5");

        Check.Throws<ArgumentException>(() => new MediaKeys(new byte[15], salt, 1), "key shorter than 16 bytes");
        Check.Throws<ArgumentException>(() => new MediaKeys(key, new byte[3], 1), "salt shorter than 4 bytes");
        using var s2 = new DatagramSealer(keys, MediaType.Video, MediaDir.HostToViewer);
        s2.Dispose();
        Check.Throws<ObjectDisposedException>(() => s2.Seal(d), "sealing after Dispose");
        return Task.CompletedTask;
    }
}
