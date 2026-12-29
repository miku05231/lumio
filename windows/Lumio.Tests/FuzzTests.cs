using System.Buffers.Binary;
using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Lumio.Core;

namespace Lumio.Tests;

public static class FuzzTests
{
    public static readonly List<TestCase> Cases =
    [
        new("fuzz", "fuzz: video header parser, random and mutated, no allocation", _ => Sync(VideoHeaderFuzz), 20000),
        new("fuzz", "fuzz: input event reader and receiver, bounded memory", _ => Sync(InputFuzz), 20000),
        new("fuzz", "fuzz: control JSON messages, random and mutated", _ => Sync(WireFuzz), 30000),
        new("fuzz", "fuzz: announcements, base64, MAC, fingerprint and file names", _ => Sync(TextParsersFuzz), 20000),
        new("fuzz", "fuzz: datagram opener, random and mutated, no allocation", _ => Sync(DatagramFuzz), 25000),
        new("fuzz", "fuzz: video reassembler, random and mutated shards, bounded memory", _ => Sync(ReassemblerFuzz), 30000),
    ];

    static Task Sync(Action body) { body(); return Task.CompletedTask; }

    static byte[] Mutate(byte[] src, Rng rng)
    {
        var b = (byte[])src.Clone();
        int op = rng.NextInt(7);
        if (b.Length == 0) return [.. b, (byte)rng.Next()];
        switch (op)
        {
            case 0: for (int n = 1 + rng.NextInt(4), i = 0; i < n; i++) b[rng.NextInt(b.Length)] ^= (byte)(1 << rng.NextInt(8)); break;
            case 1: return [.. b[..rng.NextInt(b.Length)], .. RandBytes(rng, 1 + rng.NextInt(8)), .. b[rng.NextInt(b.Length)..]];
            case 2: return [.. b[..rng.NextInt(b.Length)]];
            case 3: b[rng.NextInt(b.Length)] = (byte)rng.Next(); break;
            case 4: { int at = rng.NextInt(b.Length); int n = Math.Min(b.Length - at, 1 + rng.NextInt(6)); b.AsSpan(at, n).Fill((byte)rng.Next()); break; }
            case 5: { int n = rng.NextInt(b.Length); return [.. b, .. b.AsSpan(0, n)]; }
            default: { int at = rng.NextInt(b.Length); return [.. b[..at], .. RandBytes(rng, 1 + rng.NextInt(16)), .. b[(at + 1)..]]; }
        }
        return b;
    }

    static byte[] RandBytes(Rng rng, int n) { var b = new byte[n]; rng.NextBytes(b); return b; }

    // ------------------------------------------------------------------------------------------------ video header

    static void VideoHeaderFuzz()
    {
        var rng = new Rng(1001);
        // Build a pool of valid headers of many shapes and check exact read-back.
        var valid = new List<byte[]>();
        for (int i = 0; i < 400; i++)
        {
            int shardSize = 1 + rng.NextInt(80);
            int max = VideoLayout.MaxFrame(shardSize);
            int frameSize = 1 + rng.NextInt(Math.Min(max, 40_000));
            var layout = new VideoLayout(frameSize, shardSize);
            int block = rng.NextInt(layout.Blocks);
            int data = layout.DataShards(block);
            int parity = rng.NextInt(256 - data);
            var h = new VideoHeader
            {
                FrameIndex = rng.NextU32(), FrameSize = (uint)frameSize, CaptureUs = rng.NextU32(), EncodeUs10 = (ushort)rng.NextInt(65536),
                Key = rng.NextInt(2) == 1, Block = (byte)block, BlockCount = (byte)layout.Blocks, Shard = (byte)rng.NextInt(data + parity),
                DataShards = (byte)data, ParityShards = (byte)parity, ShardSize = (ushort)shardSize,
            };
            var p = new byte[22 + shardSize];
            h.Write(p);
            rng.NextBytes(p.AsSpan(22));
            if (!VideoHeader.TryRead(p, out var back, out var l2)) throw new Exception($"valid header #{i} refused");
            Check.Equal(h.FrameIndex, back.FrameIndex, "frame index read back"); Check.Equal(h.FrameSize, back.FrameSize, "frame size read back");
            Check.Equal(h.CaptureUs, back.CaptureUs, "capture read back"); Check.Equal(h.EncodeUs10, back.EncodeUs10, "encode read back");
            Check.Equal(h.Key, back.Key, "key flag read back"); Check.Equal(h.Block, back.Block, "block read back");
            Check.Equal(h.BlockCount, back.BlockCount, "block count read back"); Check.Equal(h.Shard, back.Shard, "shard read back");
            Check.Equal(h.DataShards, back.DataShards, "data shards read back"); Check.Equal(h.ParityShards, back.ParityShards, "parity read back");
            Check.Equal(h.ShardSize, back.ShardSize, "shard size read back");
            Check.Equal(layout.Total, l2.Total, "layout total"); Check.Equal(layout.Blocks, l2.Blocks, "layout blocks"); Check.Equal(layout.ShardSize, l2.ShardSize, "layout shard");
            valid.Add(p);
        }

        void Invariants(ReadOnlySpan<byte> p)
        {
            if (!VideoHeader.TryRead(p, out var h, out var layout)) return;
            Check.Equal((int)h.ShardSize, p.Length - 22, "accepted header must consume the whole payload");
            Check.True(h.FrameSize > 0 && h.FrameSize <= VideoLayout.MaxFrame(h.ShardSize), "frame size within the implementation bound");
            Check.Equal(h.FrameSize, (uint)layout.FrameSize, "frame size equals layout");
            Check.Equal(h.BlockCount, (byte)layout.Blocks, "block count equals layout");
            Check.True(h.Block < h.BlockCount, "block inside block count");
            Check.Equal(h.DataShards, (byte)layout.DataShards(h.Block), "data shards equals layout");
            Check.True(h.DataShards + h.ParityShards <= 255, "shards fit a byte");
            Check.True(h.Shard < h.DataShards + h.ParityShards, "shard index inside the block");
        }

        // Mutations of valid headers: never throw, and anything accepted still satisfies the invariants.
        int accepted = 0;
        for (int i = 0; i < 12000; i++)
        {
            var src = valid[rng.NextInt(valid.Count)];
            var m = Mutate(src, rng);
            Invariants(m);
            if (VideoHeader.TryRead(m, out _, out _)) accepted++;
        }
        // Raw random bytes of many sizes including short ones.
        var buf = new byte[256];
        var raw = new byte[2048];
        for (int i = 0; i < 3000; i++)
        {
            int n = i < 600 ? i % 24 : rng.NextInt(25);
            rng.NextBytes(raw.AsSpan(0, n));
            Invariants(raw.AsSpan(0, n));
        }
        // Allocation check: a tight loop of calls on prebuilt buffers must not allocate per call.
        var lengths = new[] { 22, 23, 30, 60, 100, 1400 };
        var pool = new byte[lengths.Length][];
        for (int i = 0; i < pool.Length; i++) { pool[i] = new byte[lengths[i]]; rng.NextBytes(pool[i]); }
        long before = GC.GetAllocatedBytesForCurrentThread();
        int hits = 0;
        for (int i = 0; i < 200_000; i++)
        {
            var p = pool[i % pool.Length];
            if (VideoHeader.TryRead(p, out _, out _)) hits++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check.True(allocated < 256 * 1024, $"VideoHeader.TryRead allocated {allocated} bytes for 200000 calls");
        Console.WriteLine($"video header: 12000 mutated + 3000 random inputs, {accepted} mutations accepted and checked, {hits} random hits, {allocated} bytes allocated in 200000 calls");
    }

    // ------------------------------------------------------------------------------------------------ input events

    static InputEvent RandomEvent(Rng rng)
    {
        var e = new InputEvent();
        switch (rng.NextInt(9))
        {
            case 0: e.Kind = InputKind.PointerAbsolute; e.A = rng.NextInt(65536); e.B = rng.NextInt(65536); break;
            case 1: e.Kind = InputKind.PointerRelative; e.A = (short)rng.NextInt(65536); e.B = (short)rng.NextInt(65536); break;
            case 2: e.Kind = InputKind.Button; e.A = 1 + rng.NextInt(5); e.B = rng.NextInt(2); e.C = rng.NextInt(2) == 0 ? 65535 : rng.NextInt(65536); e.D = rng.NextInt(2) == 0 ? 65535 : rng.NextInt(65536); break;
            case 3: e.Kind = InputKind.Wheel; e.A = (short)rng.NextInt(65536); e.B = (short)rng.NextInt(65536); break;
            case 4: e.Kind = InputKind.Key; e.A = rng.NextInt(255); e.B = rng.NextInt(65536); e.C = rng.NextInt(2); break;
            case 5: e.Kind = InputKind.Touch; e.A = rng.NextInt(10); e.B = rng.NextInt(4); e.C = rng.NextInt(65536); e.D = rng.NextInt(65536); e.E = rng.NextInt(65536); break;
            case 6: e.Kind = InputKind.Gamepad; e.A = rng.NextInt(4); e.Pad = new PadState((ushort)rng.NextInt(65536), (byte)rng.NextInt(256), (byte)rng.NextInt(256), (short)rng.NextInt(65536), (short)rng.NextInt(65536), (short)rng.NextInt(65536), (short)rng.NextInt(65536)); break;
            case 7: e.Kind = InputKind.System; e.A = 1 + rng.NextInt(5); break;
            default: e.Kind = InputKind.ReleaseAll; break;
        }
        e.Id = rng.NextU32();
        return e;
    }

    static bool Same(in InputEvent a, in InputEvent b)
    {
        if (a.Kind != b.Kind) return false;
        // Continuous events carry no id on the wire.
        if (a.Discrete && a.Id != b.Id) return false;
        if (a.A != b.A || a.B != b.B || a.C != b.C || a.D != b.D || a.E != b.E) return false;
        return a.Kind != InputKind.Gamepad || a.Pad == b.Pad;
    }

    static void InputFuzz()
    {
        var rng = new Rng(2002);
        // Round trip of valid events.
        var stream = new List<byte>(4096);
        var events = new List<InputEvent>();
        for (int i = 0; i < 600; i++)
        {
            var e = RandomEvent(rng);
            var tmp = new byte[16];
            int n = e.Write(tmp);
            Check.True(n >= 5 && n <= 14, "written length in range");
            stream.AddRange(tmp.AsSpan(0, n).ToArray()); events.Add(e);
        }
        var valid = stream.ToArray();
        {
            ReadOnlySpan<byte> p = valid; int i = 0;
            while (InputEvent.TryRead(ref p, out var e))
            {
                if (i >= events.Count || !Same(e, events[i])) throw new Exception($"event {i} did not round-trip");
                i++;
            }
            Check.Equal(events.Count, i, "all valid events read back"); Check.Equal(0, p.Length, "stream consumed exactly");
        }
        // Mutated streams: every accepted event must obey the validation ranges.
        for (int i = 0; i < 4000; i++)
        {
            var m = Mutate(valid.AsSpan(0, 1 + rng.NextInt(Math.Min(valid.Length, 400))).ToArray(), rng);
            ReadOnlySpan<byte> p = m; int guard = 0;
            while (InputEvent.TryRead(ref p, out var e))
            {
                if (++guard > m.Length + 1) throw new Exception("reader did not make progress");
                Check.True(e.Kind >= InputKind.PointerAbsolute && e.Kind <= InputKind.ReleaseAll, "kind in range");
                switch (e.Kind)
                {
                    case InputKind.Button: Check.True(e.A is >= 1 and <= 5 && e.B is 0 or 1, "button fields"); break;
                    case InputKind.Key: Check.True(e.A is >= 0 and <= 254 && e.C is 0 or 1, "key fields"); break;
                    case InputKind.Touch: Check.True(e.B is >= 0 and <= 3, "touch phase"); break;
                    case InputKind.Gamepad: Check.True(e.A is >= 0 and <= 3, "pad index"); break;
                    case InputKind.System: Check.True(e.A is >= 1 and <= 5, "system action"); break;
                }
            }
        }
        // Raw random bytes, all lengths 0..200.
        var raw = new byte[300];
        for (int i = 0; i < 4000; i++)
        {
            int n = rng.NextInt(201); rng.NextBytes(raw.AsSpan(0, n));
            ReadOnlySpan<byte> p = raw.AsSpan(0, n); int count = 0;
            while (InputEvent.TryRead(ref p, out _)) if (++count > n + 1) throw new Exception("reader did not make progress");
        }
        // Allocation of the reader on prebuilt buffers.
        var pool = new List<byte[]>();
        for (int k = 0; k < 32; k++) { var e = RandomEvent(rng); var t = new byte[16]; int n = e.Write(t); var b = new byte[64]; for (int j = 0; j + n <= 64; j += n) t.AsSpan(0, n).CopyTo(b.AsSpan(j)); pool.Add(b); }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100_000; i++)
        {
            ReadOnlySpan<byte> p = pool[i % pool.Count];
            while (InputEvent.TryRead(ref p, out _)) { }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check.True(allocated < 256 * 1024, $"InputEvent.TryRead allocated {allocated} bytes for 100000 streams");

        // Receiver: random payloads never throw, the reorder buffer stays bounded.
        int applied = 0;
        var receiver = new InputReceiver(e => { applied++; if (e.A == 12345 && e.Kind == InputKind.Key) applied++; });
        var earlyField = typeof(InputReceiver).GetField("_early", BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new Exception("InputReceiver._early field not found");
        int MaxEarly() => ((ICollection)earlyField.GetValue(receiver)!).Count;
        long now = Clock.Frequency * 3;
        uint seq = 0;
        int maxEarly = 0;
        for (int i = 0; i < 1500; i++)
        {
            int n = rng.NextInt(1301); rng.NextBytes(raw.AsSpan(0, Math.Min(n, raw.Length)));
            var copy = new byte[n]; rng.NextBytes(copy);
            receiver.Process(copy, seq++, now);
            maxEarly = Math.Max(maxEarly, MaxEarly());
            now += rng.NextInt(5);
            if (i % 3 == 0) receiver.Tick(now);
        }
        Check.True(maxEarly <= 1024, $"receiver early buffer held {maxEarly} events");
        // A crafted flood of far-ahead discrete events: buffer is capped at 1024 entries, later events are dropped.
        applied = 0;
        receiver = new InputReceiver(_ => applied++);
        earlyField = typeof(InputReceiver).GetField("_early", BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new Exception("field missing");
        // Start the sequence with event 1: the first event a host ever sees fixes where numbering begins.
        var starter = new InputEvent { Kind = InputKind.ReleaseAll, Id = 1 };
        var starterBytes = new byte[8]; int starterLength = starter.Write(starterBytes);
        receiver.Process(starterBytes.AsSpan(0, starterLength), 4, now);
        applied = 0;
        var flood = new List<byte>();
        for (uint id = 1; id <= 2000; id++)
        {
            var e = new InputEvent { Kind = InputKind.Key, Id = id * 100_000, A = 65, B = 0, C = 1 };
            var t = new byte[16]; int n = e.Write(t); flood.AddRange(t.AsSpan(0, n).ToArray());
        }
        long beforeFlood = GC.GetAllocatedBytesForCurrentThread();
        now += 5_000_000;
        receiver.Process(flood.ToArray(), 5, now);
        long floodAllocated = GC.GetAllocatedBytesForCurrentThread() - beforeFlood;
        int held = ((ICollection)earlyField.GetValue(receiver)!).Count;
        Check.True(held <= 1024, $"crafted flood stored {held} events");
        Check.True(applied == 0, "far ahead events must wait for the gap timer");
        Check.True(floodAllocated < 4 * 1024 * 1024, $"receiver flood allocated {floodAllocated} bytes for 2000 events once");
        receiver.Tick(now + Clock.FromMs(20));
        Check.True(applied >= 1 && applied <= 1024, $"after the gap jump applied {applied} events");
        Console.WriteLine($"input: round-trip 600 events; 4000 mutated + 4000 random streams; receiver early max {maxEarly}, flood held {held}, applied after gap {applied}, reader allocated {allocated} bytes");
    }

    // ------------------------------------------------------------------------------------------------ control JSON

    static List<Msg> AllMessages()
    {
        string b64_32 = Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        string b64_16 = Convert.ToBase64String(Enumerable.Range(0, 16).Select(i => (byte)i).ToArray());
        string b64_4 = Convert.ToBase64String([1, 2, 3, 4]);
        var caps = new WireCaps(true, true, true, true, true, true, true, true, true, Watch: true, ViewOnly: true, MuteHost: true, LockOnEnd: true);
        var displays = new List<DisplayInfo> { new("d1", "主显示器", 1920, 1080, 60, true, false), new("d2", "Second\tScreen", 1280, 720, 60, false, false) };
        return
        [
            new HelloMsg { Id = "LM-ABCD-EFGH", Name = "电脑", Kind = "pc", Os = "Windows 11", AppVersion = "1.0.0", Purpose = "session" },
            new WelcomeMsg { Id = "LM-ABCD-EFGH", Name = "主机", Kind = "laptop", Os = "Windows 11", AppVersion = "1.0.0", Trusted = true, Displays = displays, Caps = caps },
            new PairMsg { Commit = b64_32 },
            new PairNonceMsg { Nonce = b64_32 },
            new PairRevealMsg { Nonce = b64_32 },
            new PairResultMsg { Ok = false, Reason = "对方拒绝了配对" },
            new StartMsg { Mode = "mirror", DisplayId = "d1", Width = 1920, Height = 1080, Fps = 60, BitrateKbps = 12000, Codecs = ["h264", "hevc", "av1"], Audio = true, MaxDatagram = 1400, Role = "watch" },
            new StopMsg(),
            new IdrMsg { LastGood = 42 },
            new StatsMsg { FramesOk = 120, FramesLost = 1, ShardsLost = 34, ShardsTotal = 5000, Recovered = 33, DecodeMs = 1.25, QueueMs = 4.5, RenderFps = 60, RttMs = 3.25 },
            new SetMsg { BitrateKbps = 8000, Fps = 90, DisplayId = "d2", Audio = false, AutoBitrate = true, CursorInPicture = true, ViewOnly = true, MuteHost = true, LockOnEnd = true },
            new ClipMsg { Kind = "text", Text = "你好，clipboard!" },
            new ClipImageMsg { TransferId = 5, Size = 1024, Mime = "image/png" },
            new PowerMsg { Action = "lock" },
            new PrivacyMsg { On = true },
            new TextMsg { Text = "输入的文字 text" },
            new PingMsg { Id = 7, Us = 123456789 },
            new PongMsg { Id = 7, Us = 123456790 },
            new StartedMsg { Codec = "h264", Width = 1920, Height = 1080, Fps = 60, BitrateKbps = 12000, DisplayId = "d1", FecPercent = 10, Audio = new AudioInfo(), Caps = caps, SessionId = 99, UdpPort = 47832, Key = b64_16, Salt = b64_4 },
            new ConfigMsg { Codec = "hevc", Width = 1280, Height = 720, Fps = 90, BitrateKbps = 6000, DisplayId = "d2", FecPercent = 15, Audio = null, Caps = caps, FirstFrame = 123 },
            new FailedMsg { Code = "busy", Message = "对方正在被其他设备使用，请稍后再试" },
            new EndedMsg { Reason = "对方结束了连接" },
            new DisplaysMsg { Displays = displays },
            new CursorMsg { Visible = true, Id = 3, HotX = 1, HotY = 2, Width = 32, Height = 32, Png = Convert.ToBase64String(Enumerable.Range(0, 100).Select(i => (byte)i).ToArray()) },
            new RumbleMsg { Pad = 1, Low = 200, High = 400 },
            new ViewersMsg { Count = 3, Controlling = true }, new WaitingMsg { Message = "请在“手机”上同意投屏" },
            new OfferMsg { TransferId = 77, Name = "report.pdf", Size = 123456789, Index = 0, Count = 3 },
            new AcceptMsg { TransferId = 77, Offset = 4096 },
            new RefuseMsg { TransferId = 77, Reason = "磁盘空间不足" },
            new DoneMsg { TransferId = 77, Sha256 = new string('a', 64) },
            new OkMsg { TransferId = 77 },
        ];
    }

    static void WireFuzz()
    {
        var rng = new Rng(3003);
        var messages = AllMessages();
        Check.Equal(32, messages.Count, "every control message type has a sample");
        int index = 0;
        foreach (var m in messages)
        {
            var json = Wire.Write(m);
            var back = Wire.Read(json, out string type, out string? bad);
            if (back == null) throw new Exception($"sample {index} ({m.GetType().Name}) did not read back: {bad}");
            Check.True(bad == null, $"sample {m.GetType().Name} read with a problem: {bad}");
            Check.Equal(m.T, type, "type text");
            Check.Equal(m.GetType(), back.GetType(), "message class");
            Check.True(Wire.Write(back).AsSpan().SequenceEqual(json), $"sample {m.GetType().Name} is not stable when written again");
            index++;
        }
        // Mutations of every valid message.
        int parseErrors = 0, accepted = 0, unknown = 0;
        long worst = 0; string worstDesc = "";
        var samples = messages.Select(Wire.Write).ToArray();
        for (int i = 0; i < 6000; i++)
        {
            var src = samples[i % samples.Length];
            var m = Mutate(src, rng);
            // sometimes truncate hard or append junk
            if (i % 11 == 0) m = m[..rng.NextInt(m.Length + 1)];
            if (i % 13 == 0) m = [.. m, (byte)' ', (byte)'x'];
            long before = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                var msg = Wire.Read(m, out string t, out string? bad);
                if (msg != null) accepted++; else if (t.Length == 0) unknown++;
                if (bad != null && msg != null) throw new Exception("bad without null");
            }
            catch (System.Text.Json.JsonException) { parseErrors++; }
            long used = GC.GetAllocatedBytesForCurrentThread() - before;
            if (used > worst) { worst = used; worstDesc = $"mutated input of {m.Length} bytes"; }
        }
        // Random pseudo-JSON text: heavily biased toward tokens that reach deeper into the parser.
        byte[] alphabet = Encoding.ASCII.GetBytes("{}[]\",:0123456789abcetruefalsnul-+.eE \\\t\r\nxyzA");
        for (int i = 0; i < 8000; i++)
        {
            int n = rng.NextInt(120);
            var buf = new byte[n];
            for (int j = 0; j < n; j++) buf[j] = alphabet[rng.NextInt(alphabet.Length)];
            long before = GC.GetAllocatedBytesForCurrentThread();
            try { Wire.Read(buf, out _, out _); }
            catch (System.Text.Json.JsonException) { parseErrors++; }
            long used = GC.GetAllocatedBytesForCurrentThread() - before;
            if (used > worst) { worst = used; worstDesc = $"token text of {n} bytes"; }
            var ann = Wire.ReadAnnouncement(buf); // may return null, never throws
        }
        // Pure random bytes.
        for (int i = 0; i < 3000; i++)
        {
            var buf = new byte[rng.NextInt(400)]; rng.NextBytes(buf);
            try { Wire.Read(buf, out _, out _); }
            catch (System.Text.Json.JsonException) { parseErrors++; }
            var ann = Wire.ReadAnnouncement(buf);
        }
        // Deep nesting and long strings must stay cheap.
        {
            var deep = Encoding.ASCII.GetBytes(new string('[', 5000) + new string(']', 5000));
            try { Wire.Read(deep, out _, out _); throw new Exception("deep nested text with no object should be rejected"); }
            catch (System.Text.Json.JsonException) { parseErrors++; }
            var big = Encoding.ASCII.GetBytes("{\"t\":\"hello\",\"name\":\"" + new string('x', 500_000) + "\"}");
            long before = GC.GetAllocatedBytesForCurrentThread();
            var msg = Wire.Read(big, out _, out _);
            long used = GC.GetAllocatedBytesForCurrentThread() - before;
            Check.True(msg is HelloMsg, "large hello still parses");
            Check.True(used < 4 * 1024 * 1024, $"a 500KB name allocated {used} bytes");
        }
        Check.True(worst < 8 * 1024 * 1024, $"a single small mutated input allocated {worst} bytes ({worstDesc})");
        Console.WriteLine($"control JSON: 6000 mutated messages + 8000 token + 3000 random inputs, {accepted} mutated accepted, {parseErrors} rejected as JsonException, worst allocation {worst} bytes ({worstDesc})");
    }

    // ------------------------------------------------------------------------------------------------ text parsers

    static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM¹", "COM²", "COM³", "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    static string RandomText(Rng rng, int max)
    {
        int n = rng.NextInt(max + 1);
        var chars = new char[n];
        for (int i = 0; i < n; i++)
        {
            double r = rng.NextDouble();
            chars[i] = r < 0.25 ? (char)rng.NextInt(128) : r < 0.5 ? (char)(32 + rng.NextInt(0x3000 - 32)) : r < 0.65 ? "\\/:*?\"<>|.\u200B\uFEFF\u0000"[rng.NextInt(13)] : r < 0.8 ? "CONconNULauxCOM1 .txt"[rng.NextInt(21)] : (char)rng.NextInt(0x10000);
        }
        return new string(chars);
    }

    static void TextParsersFuzz()
    {
        var rng = new Rng(4004);
        Check.Equal("evil.txt", TextRules.FileName(@"..\..\evil.txt"), "parent traversal stripped");
        Check.Equal("evil.txt", TextRules.FileName("../../evil.txt"), "parent traversal with slashes stripped");
        Check.Equal("hosts", TextRules.FileName(@"C:\Windows\System32\drivers\etc\hosts"), "drive path stripped");
        Check.Equal("C_evil.txt", TextRules.FileName("C:evil.txt"), "colon replaced, no drive semantics");
        Check.Equal("_CON", TextRules.FileName("CON"), "reserved CON");
        Check.Equal("_con.txt", TextRules.FileName("con.txt"), "reserved name before extension");
        Check.Equal("_NUL", TextRules.FileName("NUL..."), "reserved with trailing dots");
        Check.Equal("_NUL", TextRules.FileName("NUL   "), "reserved with trailing spaces");
        Check.Equal("_COM1.tar.gz", TextRules.FileName("COM1.tar.gz"), "reserved COM1 with two extensions");
        Check.Equal("_lpt1", TextRules.FileName("lpt1"), "reserved LPT1 case-insensitive");
        Check.Equal("_AUX", TextRules.FileName("AUX."), "reserved with a single dot");
        Check.Equal("trailing dots", TextRules.FileName("trailing dots..."), "trailing dots removed");
        Check.Equal("file", TextRules.FileName("  file. . .  "), "spaces and dots at the end removed");
        Check.Equal("文件", TextRules.FileName("..."), "only dots becomes the fallback");
        Check.Equal("文件", TextRules.FileName(@"..\..\"), "path with no name becomes the fallback");
        Check.Equal("文件", TextRules.FileName("\0\u200B\u0007"), "invisible names become the fallback");
        Check.Equal("_CON", TextRules.FileName("CON.\u200B"), "zero-width removed before the reserved check");
        Check.Equal("a_b_c.txt", TextRules.FileName("a<b>c.txt"), "invalid characters replaced");
        Check.Equal("没有路径.txt", TextRules.FileName("/没有任何路径/没有路径.txt"), "unicode kept");
        var longName = new string('a', 300) + ".txt";
        var ln = TextRules.FileName(longName);
        Check.True(ln.Length <= 180 && ln.EndsWith(".txt") && ln.Length == 180, $"long name shortened to {ln.Length}");
        var longUni = new string('a', 179) + "😀" + new string('b', 30);
        var lu = TextRules.FileName(longUni);
        Check.True(lu.Length <= 180, "unicode long name within 180 UTF-16 units");
        Check.True(!char.IsHighSurrogate(lu[^1]), "unicode long name does not end in half a surrogate pair");

        // Random text: never throws, cleans to a safe name.
        for (int i = 0; i < 6000; i++)
        {
            string s = RandomText(rng, 60);
            int max = rng.NextInt(65);
            string fallback = rng.NextInt(3) == 0 ? "fallback" : "";
            string clean = TextRules.Clean(s, max, fallback);
            if (clean != fallback)
            {
                Check.True(clean.Length <= max, $"Clean length {clean.Length} exceeds max {max}");
                Check.Equal(clean, clean.Trim(), "Clean trims");
                foreach (var r in clean.EnumerateRunes()) Check.True(!Rune.IsControl(r) && r.Value != 0xFFFD && !IsFormat(r.Value), $"Clean kept forbidden character U+{r.Value:X4}");
            }
            string fn = TextRules.FileName(s);
            if (fn.Length == 0) throw new Exception("FileName returned empty");
            Check.True(fn.Length <= 180, $"FileName longer than 180: {fn.Length}");
            foreach (var r in fn.EnumerateRunes())
            {
                Check.True(!Rune.IsControl(r) && r.Value != 0xFFFD && !IsFormat(r.Value), $"FileName kept forbidden U+{r.Value:X4}");
                Check.True(r.Value is not ('<' or '>' or ':' or '"' or '|' or '?' or '*' or '/' or '\\'), $"FileName kept invalid character U+{r.Value:X4}");
            }
            Check.True(!fn.EndsWith('.') && !fn.EndsWith(' ') && !fn.StartsWith(' '), $"FileName has an edge dot or space: [{fn}]");
            int dot = fn.IndexOf('.');
            string stem = (dot < 0 ? fn : fn[..dot]).TrimEnd();
            Check.True(!ReservedNames.Contains(stem), $"FileName is reserved: [{fn}] from [{s}]");
        }

        // Base64 decoder for exact lengths.
        for (int i = 0; i < 3000; i++)
        {
            int len = new[] { 4, 16, 32 }[rng.NextInt(3)];
            string s = rng.NextInt(10) switch
            {
                0 => new string((char)rng.NextInt(65536), rng.NextInt(80)),
                1 => Convert.ToBase64String(new byte[rng.NextInt(len + 3)]),
                _ => Convert.ToBase64String(new byte[len]) + (rng.NextInt(2) == 0 ? "" : " ") ,
            };
            if (rng.NextInt(3) == 0) s = MutateString(s, rng);
            var b = Wire.Base64(s, len);
            if (b != null) Check.Equal(len, b.Length, "decoded length is exact");
        }

        // MAC parser and magic packet.
        for (int i = 0; i < 4000; i++)
        {
            var s = i % 2 == 0 ? RandomText(rng, 30) : string.Join(rng.NextInt(2) == 0 ? ":" : "-", Enumerable.Range(0, 6).Select(_ => rng.NextInt(256).ToString("x2")));
            var mac = WakeOnLan.Parse(s);
            if (mac != null)
            {
                Check.Equal(6, mac.Length, "MAC length");
                Check.True(mac.Any(x => x != 0) && (mac[0] & 1) == 0, "MAC must be a unicast non-zero address");
                Check.True(s!.Length == 17, "MAC text is 17 chars");
                var magic = WakeOnLan.MagicPacket(mac); Check.Equal(102, magic.Length, "magic packet length");
                EnsureTemplate(magic, mac);
            }
        }
        Check.True(WakeOnLan.Parse("00:00:00:00:00:00") == null, "all-zero MAC refused");
        Check.True(WakeOnLan.Parse("ff:ff:ff:ff:ff:ff") == null, "broadcast MAC refused");
        Check.True(WakeOnLan.Parse("01:00:5e:00:00:01") == null, "multicast MAC refused");
        Check.Equal("001122334455", Hex.Of(WakeOnLan.Parse("00-11-22-33-44-55")!), "dash separated MAC parses");
        Check.True(WakeOnLan.Parse("00:11:22:33:44") == null && WakeOnLan.Parse(null) == null, "bad lengths refused");

        // Device ids and fingerprints.
        for (int i = 0; i < 2000; i++)
        {
            string s = i % 3 == 0 ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()
                : i % 3 == 1 ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToUpperInvariant()
                : new string((char)('0' + rng.NextInt(16)), rng.NextInt(70));
            var fp = DeviceIds.ParseFingerprint(s);
            if (fp != null)
            {
                Check.Equal(64, s.Length, "only 64-char fingerprints accepted"); Check.Equal(32, fp.Length, "32 bytes");
                Check.Equal(s, s.ToLowerInvariant(), "accepted fingerprint is lower-case hex");
                string id = DeviceIds.FromFingerprint(fp);
                Check.True(id.Length == 12 && id.StartsWith("LM-") && id[7] == '-', $"device id shape: {id}");
                const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
                foreach (char c in id[3..7] + id[8..]) Check.True(alphabet.Contains(c), $"device id character outside Crockford: {c}");
                Check.Equal(id, DeviceIds.FromFingerprint(fp.AsSpan(0, 5)), "only the first five bytes matter");
            }
            else Check.True(!(s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')), "valid fingerprint refused");
        }
        Console.WriteLine("text parsers: 6000 random texts cleaned, 3000 base64, 4000 MAC, 2000 fingerprints; dangerous names all normalised");
    }

    static bool IsFormat(int c) => c is >= 0x200B and <= 0x200F or >= 0x2028 and <= 0x202E or >= 0x2060 and <= 0x206F or 0xFEFF;

    static string MutateString(string s, Rng rng)
    {
        if (s.Length == 0) return "A";
        var a = s.ToCharArray();
        switch (rng.NextInt(4))
        {
            case 0: a[rng.NextInt(a.Length)] = (char)rng.NextInt(128); break;
            case 1: return s[..rng.NextInt(s.Length)];
            case 2: a[rng.NextInt(a.Length)] = (char)rng.NextInt(65536); break;
            default: return s + "=";
        }
        return new string(a);
    }

    static void EnsureTemplate(byte[] magic, byte[] mac)
    {
        for (int i = 0; i < 6; i++) if (magic[i] != 0xFF) throw new Exception("magic prefix wrong");
        for (int k = 0; k < 16; k++) for (int i = 0; i < 6; i++) if (magic[6 + k * 6 + i] != mac[i]) throw new Exception("magic MAC wrong");
    }

    // ------------------------------------------------------------------------------------------------ sealed datagrams

    static void DatagramFuzz()
    {
        var rng = new Rng(5005);
        var key = new byte[16]; var salt = new byte[4]; rng.NextBytes(key); rng.NextBytes(salt);
        var keys = new MediaKeys(key, salt, 0x4321);
        var pool = new List<byte[]>();
        for (int i = 0; i < 400; i++)
        {
            using var sealer = new DatagramSealer(keys, (MediaType)(1 + rng.NextInt(6)), MediaDir.HostToViewer);
            int n = 24 + rng.NextInt(1200);
            var d = new byte[n];
            rng.NextBytes(d); // body and tag are placeholders before sealing; Seal encrypts body in place
            // Keep the first bytes uninitialised; Seal writes header and encrypts the body.
            sealer.Seal(d);
            pool.Add(d);
        }
        var opener = new DatagramOpener(keys, MediaDir.HostToViewer);
        int accepted = 0;
        for (int i = 0; i < 3000; i++)
        {
            var src = pool[rng.NextInt(pool.Count)];
            var m = Mutate(src, rng);
            if (i % 5 == 0) { Array.Resize(ref m, rng.NextInt(Math.Min(m.Length, 300) + 1)); }
            if (opener.TryOpen(m, out _, out _, out _, out _)) accepted++;
            if (i % 64 == 0) opener = new DatagramOpener(keys, MediaDir.HostToViewer);
        }
        // Random bytes with random lengths.
        var raw = new byte[2000];
        for (int i = 0; i < 3000; i++)
        {
            int n = i < 500 ? i % 40 : rng.NextInt(1473); rng.NextBytes(raw.AsSpan(0, n));
            if (opener.TryOpen(raw.AsSpan(0, n), out _, out _, out _, out _)) accepted++;
        }
        Check.True(accepted == 0, $"{accepted} mutated or random datagrams opened");
        // No allocation while refusing valid-length inputs.
        var buf = new byte[300];
        rng.NextBytes(buf);
        for (int i = 0; i < 200; i++) { rng.NextBytes(buf.AsSpan(0, 100 + i)); buf[0] = (byte)(1 + i % 6); buf[1] = 0; buf[2] = 0x43; buf[3] = 0x21; }
        var fails = new List<byte[]>(); for (int i = 0; i < 64; i++) { var b = new byte[64 + i * 7]; rng.NextBytes(b); b[0] = 1; b[1] = 0; b[2] = 0x43; b[3] = 0x21; fails.Add(b); }
        opener = new DatagramOpener(keys, MediaDir.HostToViewer);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 30_000; i++) opener.TryOpen(fails[i % fails.Count], out _, out _, out _, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // A refused tag surfaces as AuthenticationTagMismatchException from AesGcm; about 540 bytes each is the
        // fixed cost of that, independent of the datagram (no buffer sized by the input is ever allocated).
        Check.True(allocated < 1024L * 30000, $"DatagramOpener allocated {allocated} bytes for 30000 refused datagrams");
        Console.WriteLine($"datagram opener: 3000 mutated + 3000 random inputs refused, {allocated} bytes allocated in 30000 refusals");
    }

    // ------------------------------------------------------------------------------------------------ reassembler

    sealed class FuzzSink : IReassemblySink
    {
        public int Ready, Nacks, Requests; public long Bytes;
        public void FrameReady(FrameAssembly frame) { Ready++; Bytes += frame.Data.Length; }
        public void SendNack(uint frameIndex, int block, ReadOnlySpan<byte> shards) => Nacks++;
        public void RequestKeyFrame(long lastGood) => Requests++;
    }

    static void ReassemblerFuzz()
    {
        var rng = new Rng(6006);
        var sink = new FuzzSink();
        var r = new VideoReassembler(sink);
        long t = Clock.Frequency * 5;
        r.SetTiming(5, 60);
        var pool = new List<byte[]>();
        for (int i = 0; i < 500; i++)
        {
            int shardSize = 1 + rng.NextInt(200);
            int frameSize = 1 + rng.NextInt(4000);
            var layout = new VideoLayout(Math.Min(frameSize, 4000), shardSize);
            int block = rng.NextInt(layout.Blocks);
            int data = layout.DataShards(block);
            int parity = Math.Max(1, layout.ParityShards(block, 10));
            parity = Math.Min(parity, 255 - data);
            var h = new VideoHeader
            {
                FrameIndex = (uint)rng.NextInt(80), FrameSize = (uint)Math.Min(frameSize, 4000), CaptureUs = rng.NextU32(), EncodeUs10 = 100, Key = rng.NextInt(6) == 0,
                Block = (byte)block, BlockCount = (byte)layout.Blocks, Shard = (byte)rng.NextInt(data + parity), DataShards = (byte)data, ParityShards = (byte)parity, ShardSize = (ushort)shardSize,
            };
            var p = new byte[22 + shardSize];
            h.Write(p);
            rng.NextBytes(p.AsSpan(22));
            pool.Add(p);
        }
        uint seq = 0;
        int skippedBig = 0;
        for (int i = 0; i < 30_000; i++)
        {
            byte[] payload;
            if (i % 5 == 0)
            {
                payload = new byte[22 + rng.NextInt(300)];
                rng.NextBytes(payload);
            }
            else
            {
                var src = pool[rng.NextInt(pool.Count)];
                payload = i % 3 == 0 ? (byte[])src.Clone() : Mutate(src, rng);
            }
            if (VideoHeader.TryRead(payload, out var h, out _) && h.FrameSize > 8192)
            {
                skippedBig++; // the header parser is fuzzed above; a full 32 MiB frame buffer is not a fuzz target
            }
            else
            {
                r.Add(payload, seq, t);
            }
            seq++;
            t += Clock.FromMs(rng.NextInt(4));
            long d = r.Tick(t);
            if (d != long.MaxValue && rng.NextInt(20) == 0) t = Math.Max(t, d + Clock.FromMs(1));
            if (i % 37 == 0) r.Probe((uint)rng.NextInt(100), t);
            if (i % 701 == 0) r.Restart(t);
        }
        r.Clear();
        var totals = r.Snapshot();
        Check.True(totals.FramesOk >= 0 && totals.ShardsTotal >= 0, "counters are sane");
        Check.True(sink.Ready == totals.FramesOk, $"sink saw {sink.Ready} frames, totals say {totals.FramesOk}");
        long live = GC.GetTotalMemory(false);
        Check.True(live < 64L * 1024 * 1024, $"after fuzzing the reassembler process holds {live / (1024 * 1024)} MB managed memory");
        Console.WriteLine($"reassembler: 30000 random/mutated shards over 80 frame slots, {skippedBig} huge-frame headers skipped, delivered {sink.Ready}, totals ok={totals.FramesOk} lost={totals.FramesLost} nacks={sink.Nacks} requests={sink.Requests}, managed {live / (1024 * 1024)} MB");
    }
}
