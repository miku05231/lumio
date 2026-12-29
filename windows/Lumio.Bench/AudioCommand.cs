using Lumio.Core;
using Lumio.Media;

namespace Lumio.Bench;

/// <summary>Quality and timing of the audio path. The simulation runs on a virtual clock; --device also uses the real loopback and output, muted.</summary>
internal static class AudioCommand
{
    private sealed record Result(bool Ok, List<string> Failures, object Report) : IChecked;
    private sealed record Case(string Name, double Loss, double JitterMs, double DriftPpm, double StallAtSecond, double StallMs, int DeviceRate);

    public static object Run(Options o)
    {
        var failures = new List<string>();
        var seconds = o.Number("seconds", 30);
        var cases = o.Has("loss") || o.Has("jitter")
            ? [new Case("given", o.Number("loss", 0), o.Number("jitter", 0), o.Number("drift", 0), 0, 0, 48000)]
            : new[]
            {
                new Case("clean", 0, 0.5, 0, 0, 0, 48000), new Case("wifi", 1, 12, 60, 0, 0, 48000), new Case("bad wifi", 4, 35, -80, 0, 0, 48000),
                new Case("stall of 200 ms", 0, 2, 0, 10, 200, 48000), new Case("44.1 kHz device", 0.5, 5, 100, 0, 0, 44100)
            };
        var trace = o.Has("trace");
        if (o.Has("opus-probe")) Probe();
        var simulated = cases.Select(c => Simulate(c, seconds, failures, trace)).ToList();
        var codec = Codec(failures);
        object? device = null;
        if (o.Has("device")) device = Device(failures, Math.Min(seconds, 10));
        return new Result(failures.Count == 0, failures, new { codec, simulated, device });
    }

    private static float Tone(long n, int channel) => (float)(0.05 * Math.Sin(2 * Math.PI * (channel == 0 ? 440 : 660) * n / 48000.0));

    private static void Probe()
    {
        void Try(string name, Concentus.Enums.OpusApplication app, int kbps, bool vbr, bool cvbr, int complexity, Concentus.Enums.OpusSignal? signal, bool fec, int loss)
        {
            try
            {
                using var enc = Concentus.OpusCodecFactory.CreateEncoder(48000, 2, app);
                enc.Bitrate = kbps;
                enc.UseVBR = vbr;
                enc.UseConstrainedVBR = cvbr;
                enc.Complexity = complexity;
                if (signal is { } sg) enc.SignalType = sg;
                enc.UseInbandFEC = fec;
                enc.PacketLossPercent = loss;
                var frame = new float[960];
                var decoded = new List<float>();
                var packets = new List<byte[]>();
                for (uint i = 0; i < 1000; i++)
                {
                    for (var k = 0; k < 480; k++) (frame[2 * k], frame[2 * k + 1]) = (Tone(i * 480 + k, 0), Tone(i * 480 + k, 1));
                    var p = new byte[1275];
                    var n = enc.Encode(frame, 480, p, p.Length);
                    packets.Add(p.AsSpan(0, n).ToArray());
                }

                using var dec = Concentus.OpusCodecFactory.CreateDecoder(48000, 2);
                foreach (var p in packets)
                {
                    dec.Decode(p.AsSpan(), frame, 480, false);
                    for (var k = 0; k < 480; k++) decoded.Add(frame[2 * k]);
                }

                Console.Error.WriteLine($"opus {name}: purity {Purity(decoded, 48000):0.0} dB, {packets.Sum(x => x.Length) * 8 / 10.0 / 1000:0.0} kbps, {packets.Average(x => x.Length):0} bytes");
            }
            catch (Exception ex) { Console.Error.WriteLine($"opus {name}: {ex.GetType().Name} {ex.Message}"); }
        }

        var low = Concentus.Enums.OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY;
        var audio = Concentus.Enums.OpusApplication.OPUS_APPLICATION_AUDIO;
        var voice = Concentus.Enums.OpusApplication.OPUS_APPLICATION_VOIP;
        var music = Concentus.Enums.OpusSignal.OPUS_SIGNAL_MUSIC;
        var auto = Concentus.Enums.OpusSignal.OPUS_SIGNAL_AUTO;
        Try("baseline", low, 128000, true, true, 5, music, true, 5);
        Try("bitrate 96000", low, 96000, true, true, 5, music, true, 5);
        Try("bitrate 192000", low, 192000, true, true, 5, music, true, 5);
        Try("bitrate 256000", low, 256000, true, true, 5, music, true, 5);
        Try("complexity 10", low, 128000, true, true, 10, music, true, 5);
        Try("cbr", low, 128000, false, true, 5, music, true, 5);
        Try("no fec", low, 128000, true, true, 5, music, false, 0);
        Try("signal auto", low, 128000, true, true, 5, auto, true, 5);
        Try("audio 128k", audio, 128000, true, true, 5, music, true, 5);
        Try("voip 128k", voice, 128000, true, true, 5, music, true, 5);
        Try("fec on, loss 0", low, 128000, true, true, 5, music, true, 0);
        Try("fec off, loss 5", low, 128000, true, true, 5, music, false, 5);
        Try("fec off, 112k", low, 112000, true, true, 5, music, false, 5);
        Try("fec off, 160k", low, 160000, true, true, 5, music, false, 5);
    }

    private static object Codec(List<string> failures)
    {
        using var packer = new OpusPacker();
        using var jitter = new JitterBuffer();
        var frame = new float[960];
        var encodeMs = new Samples();
        var decodeMs = new Samples();
        var decoded = new List<float>();
        var packets = new List<byte[]>();
        long bytes = 0;
        var silent = 0;
        for (uint i = 0; i < 1000; i++)
        {
            for (var k = 0; k < 480; k++) (frame[2 * k], frame[2 * k + 1]) = (Tone(i * 480 + k, 0), Tone(i * 480 + k, 1));
            var t = Clock.Now;
            var packet = packer.Encode(frame);
            packets.Add(packet.ToArray());
            encodeMs.AddTicks(Clock.Now - t);
            bytes += packet.Length;
            jitter.Submit(i, packet, Clock.FromMs(i * 10));
            if (i < 4) continue;
            t = Clock.Now;
            jitter.Read(frame, 0);
            decodeMs.AddTicks(Clock.Now - t);
        }

        using var rawDecoder = Concentus.OpusCodecFactory.CreateDecoder(48000, 2);
        for (var i = 0; i < packets.Count; i++)
        {
            rawDecoder.Decode(packets[i].AsSpan(), frame, 480, false);
            for (var k = 0; k < 480; k++) decoded.Add(frame[2 * k]);
        }

        Array.Clear(frame);
        for (var i = 0; i < 50; i++) silent = packer.Encode(frame).Length;
        if (encodeMs.Percentile(0.99) > 2) failures.Add($"Opus encoder needs {encodeMs.Percentile(0.99):0.0} ms");
        return new { encodeMs = encodeMs.Report(), decodeMs = decodeMs.Report(), toneKbps = Math.Round(bytes * 8 / 10.0 / 1000, 1), silentPacketBytes = silent, decodedPurityDb = Math.Round(Purity(decoded, 48000), 1) };
    }

    /// <summary>A sender and a device whose clocks differ, a network that loses and delays, and an output that asks every 10 ms.</summary>
    private static object Simulate(Case c, double seconds, List<string> failures, bool trace = false)
    {
        var random = new Random(7);
        using var packer = new OpusPacker();
        using var jitter = new JitterBuffer();
        var engine = new PlayoutEngine(jitter, c.DeviceRate);
        var arrivals = new PriorityQueue<(uint Sequence, byte[] Data), double>();
        var frame = new float[960];
        var total = (int)(seconds * 100);
        var senderStep = 10 * (1 + c.DriftPpm / 1e6);
        double lastArrival = 0;
        for (uint i = 0; i < total; i++)
        {
            for (var k = 0; k < 480; k++) (frame[2 * k], frame[2 * k + 1]) = (Tone(i * 480 + k, 0), Tone(i * 480 + k, 1));
            var data = packer.Encode(frame).ToArray();
            var sent = i * senderStep;
            if (random.NextDouble() * 100 < c.Loss) continue;
            // Delays cluster near the minimum with a tail, and sometimes overtake each other.
            var delay = 1 + c.JitterMs * Math.Pow(random.NextDouble(), 3);
            if (c.StallMs > 0 && sent >= c.StallAtSecond * 1000 && sent < c.StallAtSecond * 1000 + c.StallMs) delay += c.StallAtSecond * 1000 + c.StallMs - sent;
            lastArrival = sent + delay;
            arrivals.Enqueue((i, data), lastArrival);
        }

        var perCall = c.DeviceRate / 100;
        var output = new float[perCall * 2];
        var played = new List<float>((int)(seconds * c.DeviceRate));
        var level = new Samples();
        double speedMin = 2, speedMax = 0, firstSound = -1;
        for (var now = 0.0; now < seconds * 1000 - 200; now += 10)
        {
            while (arrivals.TryPeek(out var p, out var at) && at <= now)
            {
                arrivals.Dequeue();
                jitter.Submit(p.Sequence, p.Data, Clock.FromMs(at) + 1);
            }

            engine.Render(output);
            if (trace && (long)Math.Round(now) % 250 == 0)
                Console.Error.WriteLine($"[{c.Name}] t={now / 1000:0.00} target={jitter.TargetMs:0.0} level={jitter.LevelMs:0.0} engine={engine.LevelMs:0.00} speed={engine.Speed:0.00000} playing={jitter.Playing} under={jitter.Underruns} skip={jitter.Skipped} concealed={jitter.Concealed}");
            for (var i = 0; i < perCall; i++) played.Add(output[2 * i]);
            if (!jitter.Playing) continue;
            if (firstSound < 0) firstSound = now;
            if (now < 3000) continue;
            level.Add(engine.LevelMs);
            speedMin = Math.Min(speedMin, engine.Speed);
            speedMax = Math.Max(speedMax, engine.Speed);
        }

        // Clicks: steps between samples far beyond what the tone can do.
        var limit = 0.05 * 2 * Math.PI * 440 / c.DeviceRate * 3.2 + 0.004;
        var clicks = 0;
        for (var i = c.DeviceRate; i < played.Count; i++)
            if (Math.Abs(played[i] - played[i - 1]) > limit) clicks++;
        var purity = Purity(played, c.DeviceRate);
        var concealed = 100.0 * jitter.Concealed / total;
        if (concealed > c.Loss + (c.StallMs > 0 ? 1 : 0) + 1.5) failures.Add($"{c.Name}: {concealed:0.0} % concealed at {c.Loss} % loss");
        if (clicks > jitter.Concealed / 5 + jitter.Skipped + 2) failures.Add($"{c.Name}: {clicks} clicks");
        if (level.Percentile(0.5) > 120 || c.JitterMs < 1 && level.Percentile(0.5) > 45) failures.Add($"{c.Name}: {level.Percentile(0.5):0} ms buffered");
        if (c is { Loss: 0, JitterMs: < 1 } && purity < 35) failures.Add($"{c.Name}: tone purity {purity:0} dB");
        return new
        {
            c.Name, c.Loss, c.JitterMs, c.DriftPpm, c.DeviceRate, firstSoundMs = firstSound, bufferedMs = level.Report(), targetMs = Math.Round(jitter.TargetMs, 1),
            concealedPercent = Math.Round(concealed, 2), jitter.Underruns, jitter.Late, jitter.Skipped, clicks, tonePurityDb = Math.Round(purity, 1),
            speedMin = Math.Round(speedMin, 5), speedMax = Math.Round(speedMax, 5)
        };
    }

    /// <summary>Energy of the 440 Hz tone against everything else over windows of 100 ms, median. Tracks phase per window.</summary>
    private static double Purity(List<float> s, int rate)
    {
        var n = rate / 10;
        var values = new List<double>();
        for (var start = rate; start + n < s.Count; start += n)
        {
            double a = 0, b = 0, e = 0;
            for (var i = 0; i < n; i++)
            {
                var w = 2 * Math.PI * 440 * i / rate;
                a += s[start + i] * Math.Cos(w);
                b += s[start + i] * Math.Sin(w);
                e += s[start + i] * s[start + i];
            }

            var tone = 2 * (a * a + b * b) / n;
            values.Add(10 * Math.Log10(tone / Math.Max(1e-12, e - tone)));
        }

        values.Sort();
        return values.Count == 0 ? 0 : values[values.Count / 2];
    }

    /// <summary>Real devices: loopback of whatever plays, and the output with volume zero.</summary>
    private static object Device(List<string> failures, double seconds)
    {
        var spacing = new Samples();
        var age = new Samples();
        long packets = 0, bytes = 0, last = 0;
        using var sink = new AudioSink { Volume = 0 };
        using var source = new AudioSource();
        uint sequence = 0;
        source.Encoded += (opus, ticks) =>
        {
            var now = Clock.Now;
            if (last != 0) spacing.AddTicks(now - last);
            last = now;
            age.AddTicks(now - ticks);
            packets++;
            bytes += opus.Length;
            sink.Submit(sequence++, opus);
        };
        source.Start();
        Thread.Sleep(1000);
        var before = packets;
        var cpu = new CpuMeter();
        Thread.Sleep((int)(seconds * 1000));
        var rate = (packets - before) / seconds;
        if (Math.Abs(rate - 100) > 2) failures.Add($"device: {rate:0.0} packets per second");
        if (!sink.Jitter.Playing) failures.Add("device: the output does not play");
        return new
        {
            packetsPerSecond = Math.Round(rate, 2), kbps = Math.Round(bytes * 8.0 / packets * 100 / 1000, 1), packetSpacingMs = spacing.Report(), captureToPacketMs = age.Report(),
            sink.Output, bufferMs = Math.Round(sink.BufferMs, 1), targetMs = Math.Round(sink.Jitter.TargetMs, 1), sink.Jitter.Concealed, sink.Jitter.Underruns, sink.Jitter.Late,
            speed = Math.Round(sink.Speed, 6), cpuPercent = cpu.Percent, allocatedKbPerSecond = cpu.AllocatedKbPerSecond
        };
    }
}
