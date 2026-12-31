using System.Globalization;
using System.Text;
using System.Text.Json;
using Lumio.Core;

namespace Lumio.Tests;

/// <summary>
/// Deterministic simulator of one host-to-viewer video link and the rate controller.
/// 60 frames per second (120 in scene h), encoded at the bitrate the controller commanded
/// one second earlier, or less while the picture is simple (scenes g, i); shards are paced
/// by VideoSender's rule into a drop-tail bottleneck of capacity(t) and a 100 ms buffer;
/// random/bursty shard loss with FEC repair (a picture is lost when the parity cannot
/// restore its missing data shards), a presenter that shows the newest decoded picture at
/// every vsync, RTT from the base round trip plus bottleneck queueing delay and the scene's
/// interference (scenes g, i, j), smoothed as ControlLink.OnPong smooths it, and one report
/// per second built the way ViewerSession.StatisticsAsync builds it. Scene h reports the
/// 12 ms display wait of a 120 fps stream on a 60 Hz screen.
/// No clock, no threads, no sockets.
/// </summary>
static class RateTests
{
    public static readonly List<TestCase> Cases = new()
    {
        new TestCase("rate", "RateController: manual, floor, FEC, memory and Congested()", RateLaw),
        new TestCase("rate", "Rate simulator: ten scenes, old against new, 5 seeds", RateSimulation, 180000),
        new TestCase("rate", "Rate vectors: docs/rate-vectors.json, C# side", RateVectors, 60000),
    };

    public const int MaxKbps = 60_000;
    const int Fps = 60, Seconds = 180, FramesPerSecond = 60;
    const double Dt = 1.0 / Fps;
    const double BaseRttMs = 12.0, BufferMs = 100.0, DecodeMs = 2.0, OneWayMs = 6.0, RetryMs = 12.0;
    const int MaxDatagram = Datagram.DefaultSize;                 // 1400
    const int ShardHeader = Datagram.Overhead + VideoHeader.Size; // 24 + 22
    const int MaxShard = MaxDatagram - ShardHeader;               // 1354
    // The rate group runs its runs one after another; the other groups measure this process's
    // memory at the same time, so the per-shard samples live in two reusable buffers.
    static readonly float[] QueueSamples = new float[1_600_000];
    static readonly float[] WaitSamples = new float[Seconds * FramesPerSecond + 64];

    internal sealed record ReportIn(long FramesOk, long FramesLost, long ShardsLost, long ShardsTotal, double QueueMs, double RttMs);
    internal sealed record ReportOut(int Kbps, int Fec, bool Changed, int EncoderKbps, int EncoderAudioKbps);

    internal sealed class RunResult
    {
        public List<ReportIn> Reports { get; } = new();
        public List<ReportOut> Outputs { get; } = new();
        public long FramesOk, FramesLost;
        public double LostShare;
        public double QueueMeanMs, QueueP95Ms;
        public double WaitMeanMs, WaitP95Ms;
        public double MeanRateShare;
        public double RecoverySeconds = -1;
        public int RateChanges;
        public int MinKbps = int.MaxValue;
        public int FirstBelow15 = -1; // seconds after 30 s where the rate first sat below 15 Mbit/s
        public int FirstBelow20At60 = -1; // scene i: seconds after 60 s where the rate first sat below 20 Mbit/s
        public int FirstBelow20At120 = -1; // scene i: same after 120 s
    }

    interface IControl
    {
        int BitrateKbps { get; }
        int FecPercent { get; }
        int EncoderKbps(bool audio);
        bool Report(long framesOk, long framesLost, long shardsLost, long shardsTotal, double queueMs, double rttMs, int shardBytes);
        bool Congested();
    }

    sealed class NewControl : IControl
    {
        readonly RateController _c = new(MaxKbps, true);
        public int BitrateKbps => _c.BitrateKbps;
        public int FecPercent => _c.FecPercent;
        public int EncoderKbps(bool audio) => _c.EncoderKbps(audio);
        public bool Report(long framesOk, long framesLost, long shardsLost, long shardsTotal, double queueMs, double rttMs, int shardBytes)
            => _c.Report(framesOk, framesLost, shardsLost, shardsTotal, queueMs, rttMs, shardBytes);
        public bool Congested() => _c.Congested();
    }

    sealed class OldControl : IControl
    {
        readonly OldRate _c = new(MaxKbps, true);
        public int BitrateKbps => _c.BitrateKbps;
        public int FecPercent => _c.FecPercent;
        // Present C# code gave the encoder the whole rate and the sender added FEC on top of it.
        public int EncoderKbps(bool audio) => _c.BitrateKbps;
        public bool Report(long framesOk, long framesLost, long shardsLost, long shardsTotal, double queueMs, double rttMs, int shardBytes)
            => _c.Report(framesOk, framesLost, shardsLost, shardsTotal, queueMs, rttMs);
        public bool Congested() => _c.Congested();
    }

    static double CapacityBps(char scene, double t) => scene switch
    {
        'b' => t < 30.0 ? 80e6 : t >= 90.0 ? 80e6 : 15e6,
        'c' => 25e6,
        'i' => 20e6,
        _ => 100e6,
    };

    static bool InBurst(double t)
    {
        if (t < 10.0) return false;
        double phase = t - Math.Floor(t / 10.0) * 10.0;
        return phase < 0.2;
    }

    static double LossProb(char scene, double t) => scene switch
    {
        'a' => t >= 30.0 && t < 31.0 ? 0.30 : 0.0,
        'd' => 0.03,
        'e' => InBurst(t) ? 1.0 : 0.0,
        'g' or 'i' => 0.003,
        _ => 0.0,
    };

    // Payload bitrate the picture needs: scenes g and i only send 3 Mbit/s while the picture
    // is simple, and use everything the encoder is allowed during 60-90 s and 120-150 s.
    static int ContentKbps(char scene, double t)
    {
        if (scene != 'g' && scene != 'i') return int.MaxValue;
        bool fullUse = (t >= 60.0 && t < 90.0) || (t >= 120.0 && t < 150.0);
        return fullUse ? int.MaxValue : 3_000;
    }

    static double BaseRttFor(char scene) => scene == 'j' ? 4.0 : BaseRttMs;

    // RTT interference that is not a queue of ours: scenes g and i add 15 ms for 2 s every
    // 7 s; scene j adds 12 ms in a single report once every 8 s.
    static double RttExtra(char scene, double t) => scene switch
    {
        'g' or 'i' => t - Math.Floor(t / 7.0) * 7.0 < 2.0 ? 15.0 : 0.0,
        'j' => t - Math.Floor(t / 8.0) * 8.0 >= 7.0 ? 12.0 : 0.0,
        _ => 0.0,
    };

    static bool SceneBurst(double t) => t >= 10.0 && t - Math.Floor(t / 10.0) * 10.0 < 0.2;

    internal static int EncoderKbps(int budgetKbps, int fecPercent, bool audio)
    {
        long budget = budgetKbps - (audio ? 160 : 0);
        if (budget < 0) budget = 0;
        long e = budget * 100 / (100 + fecPercent);
        if (e < 1000) e = 1000;
        return (int)e;
    }

    static double P95(float[] samples, int count)
    {
        if (count <= 0) return 0;
        Array.Sort(samples, 0, count);
        int i = (int)Math.Ceiling(0.95 * count) - 1;
        if (i < 0) i = 0;
        if (i >= count) i = count - 1;
        return samples[i];
    }

    internal static RunResult Run(char scene, int seed, bool newController, StringBuilder? trace = null)
    {
        IControl ctl = newController ? new NewControl() : new OldControl();
        var result = new RunResult();
        var rng = new Random(seed * 7919 + 17 + scene);
        int initial = ctl.BitrateKbps;
        int fps = scene == 'h' ? 120 : 60;
        double frameDt = 1.0 / fps;

        // Bottleneck queue, drained at capacity(t).
        double qBytes = 0, lastT = 0;
        int qCount = 0;
        double qSum = 0;
        void Advance(double t)
        {
            while (lastT < t)
            {
                double c = CapacityBps(scene, lastT);
                double next = t;
                if (scene == 'b')
                {
                    if (lastT < 30.0 && next > 30.0) next = 30.0;
                    else if (lastT < 90.0 && next > 90.0) next = 90.0;
                }
                qBytes -= c / 8.0 * (next - lastT);
                if (qBytes < 0) qBytes = 0;
                lastT = next;
            }
        }
        // Puts one shard into the queue at sender time ts; returns its viewer arrival time or -1 when it was dropped.
        double Enqueue(double ts, int slotBytes, bool sample)
        {
            Advance(ts);
            double c = CapacityBps(scene, ts);
            double limit = BufferMs / 1000.0 * c / 8.0;
            if (qBytes + slotBytes > limit) return -1;
            qBytes += slotBytes;
            double waitMs = qBytes * 8.0 / c * 1000.0;
            if (sample) { QueueSamples[qCount++] = (float)waitMs; qSum += waitMs; }
            return ts + waitMs / 1000.0 + OneWayMs / 1000.0;
        }

        // Link RTT: the base round trip plus the bottleneck queueing delay and the scene's
        // interference at that moment. ControlLink.OnPong lets a lower sample win at once and
        // moves a higher one by a quarter; sampled once per frame, so a growing queue is
        // visible within the same report second.
        double linkRtt = 0;
        void SampleRtt(double t)
        {
            Advance(t);
            double c = CapacityBps(scene, t);
            double qms = qBytes * 8.0 / c * 1000.0;
            double sample = BaseRttFor(scene) + qms + RttExtra(scene, t);
            linkRtt = linkRtt == 0 || sample < linkRtt ? sample : linkRtt + (sample - linkRtt) * 0.25;
        }

        // Presenter, as VideoPresenter.RenderLoop does it: every vsync shows the newest decoded
        // picture that is ready; an older picture still waiting is replaced and dropped (a
        // present-side drop, not a frame the reassembler lost). The wait a shown picture spent
        // between decoding and display is what queueMs reports, blended by 0.1 per picture.
        var decoded = new List<(double Decoded, int Index)>();
        double grid = 0;
        int wCount = 0;
        double wSum = 0;
        double waitEwma = 0;
        void PresentUntil(double limit)
        {
            while (grid < limit - 1e-12)
            {
                int newest = -1;
                for (int i = 0; i < decoded.Count && decoded[i].Decoded <= grid + 1e-12; i++) newest = i;
                if (newest >= 0)
                {
                    double w = (grid - decoded[newest].Decoded) * 1000.0;
                    if (w < 0) w = 0;
                    decoded.RemoveRange(0, newest + 1);
                    WaitSamples[wCount++] = (float)w;
                    wSum += w;
                    waitEwma += (w - waitEwma) * 0.1;
                }
                grid += Dt;
            }
        }

        var kbpsAfter = new int[Seconds + 1]; // kbpsAfter[r]: rate after report r (r = 1..180)
        Array.Fill(kbpsAfter, initial);
        var rttAfter = new double[Seconds + 1];
        int fecNow = ctl.FecPercent;
        int budgetNow = initial;

        long secOk = 0, secLost = 0, secShards = 0, secShardsLost = 0;
        for (int n = 1; n <= Seconds; n++)
        {
            int budget = n <= 2 ? initial : kbpsAfter[n - 2]; // air in second n was commanded two reports ago
            for (int k = 0; k < fps; k++)
            {
                double t = (n - 1) + k * frameDt;
                SampleRtt(t);
                // New: FEC lives inside the wire budget. Old C# put FEC (and sound) on top:
                // the encoder was told the whole budget and the sender added parity to it.
                // Scenes g and i also cap the picture's payload to 3 Mbit/s while it is simple.
                int allowed = newController ? EncoderKbps(budget, fecNow, false) : budget;
                int content = ContentKbps(scene, t);
                int enc = Math.Min(allowed, content);
                int frameBytes = (int)((long)enc * 1000 / (8 * fps));
                if (frameBytes < 1) frameBytes = 1;
                int D = (frameBytes + MaxShard - 1) / MaxShard;
                if (D < 1) D = 1;
                int shard = (frameBytes + D - 1) / D;
                int P = Math.Max(D > 1 ? 2 : 1, (D * fecNow + 99) / 100);
                int total = D + P;
                int slotBytes = ShardHeader + shard;
                long wireBytes = (long)total * slotBytes;
                double pacing = Math.Max(150e6, 4.0 * budget * 1000.0);
                double gap = Math.Min(wireBytes * 8.0 / pacing, 0.6 * frameDt) / total;
                int lostData = 0, lostParity = 0;
                var arrivals = new double[total];
                for (int i = 0; i < total; i++)
                {
                    double ts = t + Math.Max(0, i - 8) * gap;
                    arrivals[i] = -1;
                    double p = LossProb(scene, ts);
                    if (p >= 1.0) { if (i < D) lostData++; else lostParity++; continue; }
                    if (p > 0 && rng.NextDouble() < p) { if (i < D) lostData++; else lostParity++; continue; }
                    double arrive = Enqueue(ts, slotBytes, sample: true);
                    if (arrive < 0) { if (i < D) lostData++; else lostParity++; continue; }
                    arrivals[i] = arrive;
                }
                secShards += total;
                secShardsLost += lostData + lostParity;
                int unrecovered = lostData - (P - lostParity);
                if (unrecovered < 0) unrecovered = 0;
                double last = -1;
                bool delivered = false;
                if (unrecovered == 0)
                {
                    // FEC restored what was missing; the picture is complete once its last shard has arrived.
                    for (int i = 0; i < total; i++) if (arrivals[i] > last) last = arrivals[i];
                    delivered = last >= 0;
                }
                if (delivered)
                {
                    secOk++;
                    double decodedAt = last + DecodeMs / 1000.0;
                    // Insert in decode order.
                    int at = decoded.Count;
                    while (at > 0 && decoded[at - 1].Decoded > decodedAt) at--;
                    decoded.Insert(at, (decodedAt, k));
                }
                else secLost++;
            }
            PresentUntil(n - 1e-9);
            double queueMs = scene == 'h' ? 12.0 : Math.Round(waitEwma, 2);
            double rttMs = Math.Round(linkRtt, 2);
            var report = new ReportIn(secOk, secLost, secShardsLost, secShards, queueMs, rttMs);
            int before = ctl.BitrateKbps;
            bool changed = ctl.Report(report.FramesOk, report.FramesLost, report.ShardsLost, report.ShardsTotal, report.QueueMs, report.RttMs, MaxDatagram);
            int after = ctl.BitrateKbps;
            kbpsAfter[n] = after;
            rttAfter[n] = rttMs;
            result.Reports.Add(report);
            result.Outputs.Add(new ReportOut(after, ctl.FecPercent, changed, ctl.EncoderKbps(false), ctl.EncoderKbps(true)));
            trace?.AppendLine($"  r{n,3} air {budget,5} ok {report.FramesOk,2} lost {report.FramesLost,2} shardLost {report.ShardsLost,4}/{report.ShardsTotal,4} q {report.QueueMs,6} wait {wCount,4} rtt {report.RttMs,6} -> {after,5} fec {ctl.FecPercent,2} enc {ctl.EncoderKbps(false),5}");
            if (after != before) result.RateChanges++;
            if (after < result.MinKbps) result.MinKbps = after;
            if (scene == 'b' && result.FirstBelow15 < 0 && n >= 31 && after < 15_000) result.FirstBelow15 = n - 30;
            if (scene == 'i' && n >= 61 && result.FirstBelow20At60 < 0 && after < 20_000) result.FirstBelow20At60 = n - 60;
            if (scene == 'i' && n >= 121 && result.FirstBelow20At120 < 0 && after < 20_000) result.FirstBelow20At120 = n - 120;
            fecNow = ctl.FecPercent;
            secOk = secLost = secShards = secShardsLost = 0;
        }

        result.FramesOk = result.Reports.Sum(r => r.FramesOk);
        result.FramesLost = result.Reports.Sum(r => r.FramesLost);
        result.LostShare = 100.0 * result.FramesLost / (result.FramesOk + result.FramesLost);
        result.QueueMeanMs = qCount > 0 ? qSum / qCount : 0;
        result.QueueP95Ms = P95(QueueSamples, qCount);
        result.WaitMeanMs = wCount > 0 ? wSum / wCount : 0;
        result.WaitP95Ms = P95(WaitSamples, wCount);

        // Mean commanded wire rate as a share of the rate the link could carry (capacity capped by the maximum).
        double rateSum = 0;
        for (int n = 1; n <= Seconds; n++)
        {
            double possibleKbps = Math.Min(CapacityBps(scene, n - 1 + 1e-9), MaxKbps * 1000.0) / 1000.0;
            int applied = n <= 2 ? initial : kbpsAfter[n - 2];
            rateSum += applied / possibleKbps;
        }
        result.MeanRateShare = 100.0 * rateSum / Seconds;

        // Seconds until the applied rate is back at 90 % of what the link can carry for five seconds in a row.
        double startSec = scene switch { 'a' => 31.0, 'b' => 90.0, 'e' => 11.0, 'c' => 1.0, _ => 0.0 };
        for (int n = 1; n + 4 <= Seconds; n++)
        {
            if (n - 1 < startSec - 1e-9) continue;
            bool ok = true;
            for (int j = 0; j < 5 && ok; j++)
            {
                int m = n + j;
                double possibleKbps = Math.Min(CapacityBps(scene, m - 1 + 1e-9), MaxKbps * 1000.0) / 1000.0;
                int applied = m <= 2 ? initial : kbpsAfter[m - 2];
                if (applied < 0.9 * possibleKbps) ok = false;
            }
            if (ok) { result.RecoverySeconds = (n - 1) - startSec; break; }
        }
        return result;
    }

    static readonly char[] SceneKeys = { 'a', 'b', 'c', 'd', 'e', 'f', 'g', 'h', 'i', 'j' };
    static readonly string[] SceneTitles =
    {
        "a 100 Mbps, 1 s of 30% loss at t=30",
        "b capacity 80 -> 15 -> 80 Mbps at t=30, t=90",
        "c constant 25 Mbps, max 60",
        "d steady 3% random loss, plenty of capacity",
        "e 200 ms blackout every 10 s",
        "f link without trouble",
        "g 100 Mbps, simple picture 3 Mbps except full use 60-90 and 120-150 s; RTT +15 ms for 2 s every 7 s; 0.3% loss",
        "h 120 fps on a 60 Hz screen, queueMs 12 every report, perfect network",
        "i like g on a 20 Mbps link",
        "j RTT base 4 ms, one +12 ms report every 8 s, full 60 Mbps on a 100 Mbps link",
    };

    static string F(double v, int digits = 1) => v.ToString("0." + new string('0', digits), CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ tests

    static Task RateLaw(TestContext ctx)
    {
        // Manual bitrate stays exactly the chosen value, at any maximum, through bad reports and Congested().
        var m = new RateController(8_000, false);
        Check.Equal(8_000, m.BitrateKbps, "manual starts at its chosen bitrate");
        m.Report(0, 60, 4_000, 6_000, 80, 400);
        Check.Equal(8_000, m.BitrateKbps, "manual ignores reports");
        Check.True(!m.Congested(), "manual ignores Congested");
        Check.Equal(8_000, m.BitrateKbps, "manual after Congested");
        m.SetMaximum(3_500, false);
        Check.Equal(3_500, m.BitrateKbps, "manual follows the chosen value");
        Check.Equal(40, m.FecPercent, "manual still raises FEC on loss");

        // Floor and maximum: repeated overload never goes below 2 Mbit/s or above the automatic maximum.
        var c = new RateController(60_000, true);
        Check.Equal(60_000, c.BitrateKbps, "automatic starts at maximum");
        Check.Equal(10, c.FecPercent, "initial FEC share");
        for (int i = 0; i < 200; i++) c.Report(0, 60, 0, 1000, 1.0, 12.0);
        Check.Equal(RateController.FloorKbps, c.BitrateKbps, "overload stops at the floor");
        Check.Equal(5, c.FecPercent, "frames gone without shard loss: FEC goes back to its floor");
        var f = new RateController(60_000, true);
        for (int i = 0; i < 200; i++) f.Report(60, 0, 0, 1000, 1.0, 12.0);
        Check.Equal(60_000, f.BitrateKbps, "clean reports never exceed the maximum");

        // A single random-loss second: raise FEC and keep the rate; a second one in a row is not forgiven.
        var r = new RateController(60_000, true);
        r.Report(52, 8, 2_000, 6_000, 4.0, 12.0);
        Check.Equal(60_000, r.BitrateKbps, "one lossy second without delay or queue keeps the rate");
        Check.Equal(40, r.FecPercent, "the lossy second raises FEC at once");
        r.Report(60, 0, 0, 6_000, 4.0, 12.0);
        Check.Equal(60_000, r.BitrateKbps, "the next clean second keeps the rate");

        // Overload: fall at once towards what arrived (measured through shard counts and shard size).
        var o = new RateController(60_000, true);
        o.Report(60, 0, 5_580, 5_580, 1.0, 12.0); // quiet baseline RTT before the path fills
        // 60 frames, 93 shards each: 5580 total; 3600 arrived, each counted as 1400 bytes -> 40 320 kbit/s arrived.
        o.Report(0, 60, 1_980, 5_580, 30, 80);
        Check.Equal(40_320 * 88 / 100, o.BitrateKbps, "overload falls to 88 % of what arrived");
        Check.Equal(40_320, o.MeasuredKbps, "measured capacity is remembered");
        Check.Equal(60_000, o.RememberedKbps, "failing rate is remembered");

        // The sender overflow signal cuts by a fifth and is remembered too.
        var s = new RateController(60_000, true);
        Check.True(s.Congested(), "first overflow cuts");
        Check.Equal(48_000, s.BitrateKbps, "overflow cuts by a fifth");
        Check.Equal(60_000, s.RememberedKbps, "overflow remembers the failing rate");
        Check.True(!s.Congested() || s.BitrateKbps == 38_400, "a second overflow cuts again if it arrives while bad");
        Check.True(!s.Congested() || s.BitrateKbps == 30_720, "a third overflow cuts again if it arrives while bad");

        // The viewer's wait for its display is in the report but never moves the rate:
        // 120 fps on a 60 Hz screen reports 12 ms forever on a perfect link.
        var q = new RateController(60_000, true);
        for (int i = 0; i < 40; i++) q.Report(120, 0, 0, 1_200, 12.0, 12.0);
        Check.Equal(60_000, q.BitrateKbps, "queueMs 12 at 120 fps never lowers the rate");
        var q2 = new RateController(60_000, true);
        for (int i = 0; i < 10; i++) q2.Report(60, 0, 5_580, 5_580, 80.0, 12.0);
        Check.Equal(60_000, q2.BitrateKbps, "even a large queueMs alone never lowers the rate");

        // Mostly idle link (3 Mbit/s offered of 60 Mbit/s commanded): an RTT jump alone
        // changes nothing, one lost-frame second is kept, two in a row cut by a fifth and
        // learn no capacity.
        var t = new RateController(60_000, true);
        t.Report(60, 0, 0, 268, 12.0, 12.0);
        t.Report(60, 0, 6, 268, 12.0, 27.0);
        Check.Equal(60_000, t.BitrateKbps, "delay alone changes nothing on a mostly idle link");
        Check.Equal(0, t.MeasuredKbps, "no capacity is learned from a mostly idle link");
        t.Report(56, 4, 10, 268, 12.0, 12.0);
        Check.Equal(60_000, t.BitrateKbps, "one lost-frame second on a mostly idle link keeps the rate");
        t.Report(56, 4, 6, 268, 12.0, 27.0);
        Check.Equal(48_000, t.BitrateKbps, "two lost-frame seconds in a row on a mostly idle link cut by a fifth");
        Check.Equal(0, t.MeasuredKbps, "a mostly idle link learns no capacity");
        Check.Equal(60_000, t.RememberedKbps, "the failing rate is remembered");

        // The thin-link cut never goes below 1.5 times what was offered: 32 995 kbit/s
        // offered of 60 000 commanded; 0.8 * 60 000 = 48 000 but 1.5 * 32 995 = 49 492.
        var t2 = new RateController(60_000, true);
        t2.Report(56, 4, 10, 2_946, 12.0, 12.0);
        t2.Report(56, 4, 10, 2_946, 12.0, 12.0);
        Check.Equal(49_492, t2.BitrateKbps, "a thin-link cut stays at or above 1.5x what was offered");

        // encoders: audio share and FEC stay inside the wire budget, with a 1 Mbit/s payload floor.
        var e = new RateController(20_000, true);
        Check.Equal(20_000 * 100 / 110, e.EncoderKbps(false), "encoder gets the budget minus FEC");
        Check.Equal((20_000 - 160) * 100 / 110, e.EncoderKbps(true), "encoder subtracts the audio share");
        var low = new RateController(500, false);
        Check.Equal(1_000, low.EncoderKbps(false), "encoder payload never below 1 Mbit/s");
        return Task.CompletedTask;
    }

    static Task RateSimulation(TestContext ctx)
    {
        var sb = new StringBuilder();
        // Diagnostic: LUMIO_RATE_TRACE=c1new (or c1old) writes one run's per-second trace to .work/tmp/rate-trace.txt.
        var traceWant = Environment.GetEnvironmentVariable("LUMIO_RATE_TRACE");
        if (!string.IsNullOrEmpty(traceWant) && traceWant.Length >= 5)
        {
            var tr = new StringBuilder();
            Run(traceWant[0], int.Parse(traceWant.Substring(1, traceWant.Length - 4)), traceWant.EndsWith("new"), tr);
            File.WriteAllText(Path.Combine(TestPaths.RepoRoot, ".work", "tmp", "rate-trace.txt"), tr.ToString());
        }
        sb.AppendLine("scene / seed / controller:  lost%  qMean  q95  waitMean wait95  avgRate%  recoverS  changes  minKbps");
        var failures = new List<string>();
        for (int si = 0; si < SceneKeys.Length; si++)
        {
            char scene = SceneKeys[si];
            double oldLost = 0, newLost = 0, oldRec = 0, newRec = 0, oldRate = 0, newRate = 0, oldQ95 = 0, newQ95 = 0, oldQMean = 0, newQMean = 0, oldCh = 0, newCh = 0;
            double oldMin = 0, newMin = 0, oldB60 = 0, newB60 = 0, oldB120 = 0, newB120 = 0;
            for (int seed = 1; seed <= 5; seed++)
            {
                var oldR = Run(scene, seed, false);
                var newR = Run(scene, seed, true);
                oldLost += oldR.LostShare; newLost += newR.LostShare;
                oldRec += oldR.RecoverySeconds; newRec += newR.RecoverySeconds;
                oldRate += oldR.MeanRateShare; newRate += newR.MeanRateShare;
                oldQ95 += oldR.QueueP95Ms; newQ95 += newR.QueueP95Ms;
                oldQMean += oldR.QueueMeanMs; newQMean += newR.QueueMeanMs;
                oldCh += oldR.RateChanges; newCh += newR.RateChanges;
                oldMin += oldR.MinKbps; newMin += newR.MinKbps;
                oldB60 += oldR.FirstBelow20At60; newB60 += newR.FirstBelow20At60;
                oldB120 += oldR.FirstBelow20At120; newB120 += newR.FirstBelow20At120;
                sb.AppendLine($"{scene} s{seed} old: {F(oldR.LostShare, 2),6} {F(oldR.QueueMeanMs),5} {F(oldR.QueueP95Ms),5} {F(oldR.WaitMeanMs),7} {F(oldR.WaitP95Ms),6} {F(oldR.MeanRateShare),7} {F(oldR.RecoverySeconds),8} {oldR.RateChanges,8} {oldR.MinKbps,8}");
                sb.AppendLine($"{scene} s{seed} new: {F(newR.LostShare, 2),6} {F(newR.QueueMeanMs),5} {F(newR.QueueP95Ms),5} {F(newR.WaitMeanMs),7} {F(newR.WaitP95Ms),6} {F(newR.MeanRateShare),7} {F(newR.RecoverySeconds),8} {newR.RateChanges,8} {newR.MinKbps,8}");

                string tag = $"{scene} seed {seed}";
                if (newR.LostShare > oldR.LostShare + 0.2) failures.Add($"{tag}: frames lost {F(newR.LostShare, 2)}% > old {F(oldR.LostShare, 2)}% + 0.2");
                switch (scene)
                {
                    case 'a':
                        if (newR.RecoverySeconds < 0 || newR.RecoverySeconds > 8) failures.Add($"{tag}: recovery {F(newR.RecoverySeconds)} s > 8 s");
                        break;
                    case 'b':
                        if (newR.FirstBelow15 < 0 || newR.FirstBelow15 > 3) failures.Add($"{tag}: below 15 Mbit/s after {newR.FirstBelow15} s > 3 s");
                        if (newR.RecoverySeconds < 0 || newR.RecoverySeconds > 15) failures.Add($"{tag}: recovery {F(newR.RecoverySeconds)} s > 15 s");
                        break;
                    case 'c':
                        if (newR.MeanRateShare < 80.0) failures.Add($"{tag}: mean rate {F(newR.MeanRateShare)}% < 80%");
                        if (newR.QueueP95Ms >= 60.0) failures.Add($"{tag}: p95 queue {F(newR.QueueP95Ms)} ms >= 60 ms");
                        break;
                    case 'd':
                        if (newR.MeanRateShare < 90.0) failures.Add($"{tag}: mean rate {F(newR.MeanRateShare)}% < 90%");
                        break;
                    case 'f':
                        if (newR.MinKbps < MaxKbps) failures.Add($"{tag}: rate fell to {newR.MinKbps} kbit/s on a clean link");
                        break;
                    case 'g':
                        if (newR.MinKbps < 54_000) failures.Add($"{tag}: rate fell to {newR.MinKbps} kbit/s, below 90% of 60 Mbit/s");
                        break;
                    case 'h':
                        if (newR.MinKbps < MaxKbps) failures.Add($"{tag}: rate fell to {newR.MinKbps} kbit/s at 120 fps with queueMs 12");
                        break;
                    case 'i':
                        if (newR.FirstBelow20At60 < 0 || newR.FirstBelow20At60 > 3) failures.Add($"{tag}: below 20 Mbit/s after {newR.FirstBelow20At60} s (> 3 s) at t=60");
                        if (newR.FirstBelow20At120 < 0 || newR.FirstBelow20At120 > 3) failures.Add($"{tag}: below 20 Mbit/s after {newR.FirstBelow20At120} s (> 3 s) at t=120");
                        if (newR.LostShare > oldR.LostShare) failures.Add($"{tag}: frames lost {F(newR.LostShare, 2)}% > old {F(oldR.LostShare, 2)}%");
                        break;
                    case 'j':
                        if (newR.MeanRateShare < 90.0) failures.Add($"{tag}: mean rate {F(newR.MeanRateShare)}% < 90%");
                        break;
                }
            }
            ctx.Say($"{SceneTitles[si]}");
            ctx.Say($"  old avg: lost {F(oldLost / 5, 2)}%  queue mean {F(oldQMean / 5)} p95 {F(oldQ95 / 5)} ms  rate {F(oldRate / 5)}%  recover {F(oldRec / 5)} s  changes {F(oldCh / 5)}  min {F(oldMin / 5, 0)}");
            ctx.Say($"  new avg: lost {F(newLost / 5, 2)}%  queue mean {F(newQMean / 5)} p95 {F(newQ95 / 5)} ms  rate {F(newRate / 5)}%  recover {F(newRec / 5)} s  changes {F(newCh / 5)}  min {F(newMin / 5, 0)}");
            if (scene == 'i') ctx.Say($"  i below 20 Mbit/s: old at +60 {F(oldB60 / 5)} s, +120 {F(oldB120 / 5)} s; new at +60 {F(newB60 / 5)} s, +120 {F(newB120 / 5)} s  (-1 = never)");
        }
        ctx.Say("queue = bottleneck queue delay sampled per shard (100 ms buffer); wait = reported viewer queueMs (render wait); recover measured from t=31 (a), t=90 (b), t=1 (c), t=11 (e), t=0 (d, f); 5 consecutive seconds >= 90% of possible.");
        foreach (var line in sb.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)) ctx.Say(line);
        Check.True(failures.Count == 0, "new controller assertions: " + (failures.Count == 0 ? "all hold" : string.Join("; ", failures.Take(8))));
        return Task.CompletedTask;
    }

    internal static string VectorsPath => Path.Combine(TestPaths.RepoRoot, "docs", "rate-vectors.json");

    static Task RateVectors(TestContext ctx)
    {
        if (Environment.GetEnvironmentVariable("LUMIO_WRITE_RATE_VECTORS") == "1")
        {
            WriteVectors(ctx);
            ctx.Say("rate-vectors.json written from the new controller (LUMIO_WRITE_RATE_VECTORS=1)");
        }
        using var doc = JsonDocument.Parse(File.ReadAllBytes(VectorsPath));
        int runs = 0, events = 0;
        foreach (var run in doc.RootElement.GetProperty("runs").EnumerateArray())
        {
            runs++;
            int maximum = run.GetProperty("maximumKbps").GetInt32();
            bool automatic = run.GetProperty("automatic").GetBoolean();
            int shardBytes = run.GetProperty("shardBytes").GetInt32();
            var c = new RateController(maximum, automatic);
            Check.Equal(maximum, c.BitrateKbps, $"run {runs}: starts at maximum");
            int n = 0;
            foreach (var ev in run.GetProperty("events").EnumerateArray())
            {
                n++;
                long ok = ev.GetProperty("framesOk").GetInt64();
                long fl = ev.GetProperty("framesLost").GetInt64();
                long sl = ev.GetProperty("shardsLost").GetInt64();
                long st = ev.GetProperty("shardsTotal").GetInt64();
                double qm = ev.GetProperty("queueMs").GetDouble();
                double rm = ev.GetProperty("rttMs").GetDouble();
                bool changed = c.Report(ok, fl, sl, st, qm, rm, shardBytes);
                string at = $"run {runs} ({run.GetProperty("scene").GetString()} seed {run.GetProperty("seed").GetInt32()}) event {n}";
                Check.Equal(ev.GetProperty("kbps").GetInt32(), c.BitrateKbps, at + ": kbps");
                Check.Equal(ev.GetProperty("fecPercent").GetInt32(), c.FecPercent, at + ": fecPercent");
                Check.Equal(ev.GetProperty("encoderKbps").GetInt32(), c.EncoderKbps(false), at + ": encoderKbps");
                Check.Equal(ev.GetProperty("encoderAudioKbps").GetInt32(), c.EncoderKbps(true), at + ": encoderKbps(audio)");
                Check.Equal(ev.GetProperty("changed").GetBoolean(), changed, at + ": changed");
                events++;
            }
            Check.Equal(Seconds, n, $"run {runs}: whole run has {Seconds} reports");
        }
        Check.True(runs >= 50, $"rate vectors cover at least 50 whole runs (found {runs})");
        ctx.Say($"rate vectors: {runs} runs, {events} reports agree exactly with C#");
        return Task.CompletedTask;
    }

    static void WriteVectors(TestContext ctx)
    {
        var sb = new StringBuilder(1_200_000);
        using (var stream = new MemoryStream())
        {
            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
            {
                w.WriteStartObject();
                w.WriteString("about", "Whole-run rate control vectors: 10 scenes x 5 seeds x 180 one-second reports of the simulated link (scene definitions in windows/Lumio.Tests/RateTests.cs). Inputs: report fields and shardBytes. Expected: controller state after that report, for the shared C# and Kotlin algorithm.");
                w.WriteStartArray("runs");
                foreach (char scene in SceneKeys)
                {
                    for (int seed = 1; seed <= 5; seed++)
                    {
                        var run = Run(scene, seed, true);
                        w.WriteStartObject();
                        w.WriteString("scene", scene.ToString());
                        w.WriteNumber("seed", seed);
                        w.WriteNumber("maximumKbps", MaxKbps);
                        w.WriteBoolean("automatic", true);
                        w.WriteNumber("shardBytes", MaxDatagram);
                        w.WriteStartArray("events");
                        for (int i = 0; i < run.Reports.Count; i++)
                        {
                            var r = run.Reports[i];
                            var o = run.Outputs[i];
                            w.WriteStartObject();
                            w.WriteNumber("framesOk", r.FramesOk);
                            w.WriteNumber("framesLost", r.FramesLost);
                            w.WriteNumber("shardsLost", r.ShardsLost);
                            w.WriteNumber("shardsTotal", r.ShardsTotal);
                            w.WriteNumber("queueMs", r.QueueMs);
                            w.WriteNumber("rttMs", r.RttMs);
                            w.WriteNumber("kbps", o.Kbps);
                            w.WriteNumber("fecPercent", o.Fec);
                            w.WriteNumber("encoderKbps", o.EncoderKbps);
                            w.WriteNumber("encoderAudioKbps", o.EncoderAudioKbps);
                            w.WriteBoolean("changed", o.Changed);
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                        w.WriteEndObject();
                    }
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            sb.Append(Encoding.UTF8.GetString(stream.ToArray()));
        }
        File.WriteAllText(VectorsPath, sb.ToString(), new UTF8Encoding(false));
    }
}

/// <summary>
/// The controller as it was before this task (verbatim copy, renamed OldRate), kept here
/// so the old and the new behaviour can be run on the same simulated link. Not used by
/// the product.
/// </summary>
sealed class OldRate
{
    public const int FloorKbps = 2000, MinManualKbps = 500, MaxManualKbps = 500_000;

    int _maximum;
    double _bitrate;
    int _fec = 10;
    int _cleanSeconds, _queueGrowth;
    double _lastQueue, _baseRtt = double.MaxValue;

    public bool Automatic { get; private set; }
    public int BitrateKbps => (int)_bitrate;
    public int FecPercent => _fec;
    public double LossPercent { get; private set; }

    public OldRate(int maximumKbps, bool automatic) => SetMaximum(maximumKbps, automatic);

    public void SetMaximum(int kbps, bool automatic)
    {
        Automatic = automatic;
        _maximum = Math.Clamp(kbps, automatic ? FloorKbps : MinManualKbps, MaxManualKbps);
        _bitrate = _maximum;
        _cleanSeconds = 0;
    }

    public bool Report(long framesOk, long framesLost, long shardsLost, long shardsTotal, double queueMs, double rttMs)
    {
        double loss = shardsTotal > 0 ? Math.Clamp((double)shardsLost / shardsTotal, 0, 1) : 0;
        LossPercent = loss * 100;
        long frames = framesOk + framesLost;
        double residual = frames > 0 ? (double)framesLost / frames : 0;

        int wantedFec = Math.Clamp((int)Math.Ceiling(LossPercent * 2.5) + 5, 5, 40);
        int fec = wantedFec > _fec ? wantedFec : Math.Max(wantedFec, _fec - 1);
        bool changed = fec != _fec;
        _fec = fec;

        if (rttMs > 0) _baseRtt = Math.Min(_baseRtt * 1.02, rttMs);
        bool delay = rttMs > 0 && rttMs > 2 * _baseRtt + 20;
        _queueGrowth = queueMs > 20 && queueMs > _lastQueue * 1.1 ? _queueGrowth + 1 : 0;
        _lastQueue = queueMs;
        if (!Automatic) return changed;

        double before = _bitrate;
        if (residual > 0.05 || loss > 0.25 || delay || _queueGrowth >= 2)
        {
            _bitrate = Math.Max(Math.Min(FloorKbps, _maximum), _bitrate * 0.8);
            _cleanSeconds = 0;
            _queueGrowth = 0;
        }
        else if (residual == 0 && ++_cleanSeconds >= 5)
        {
            _bitrate = Math.Min(_maximum, _bitrate * 1.05);
            _cleanSeconds = 0;
        }
        else if (residual > 0) _cleanSeconds = 0;
        return changed || (int)before != (int)_bitrate;
    }

    public bool Congested()
    {
        _cleanSeconds = 0;
        if (!Automatic) return false;
        int before = BitrateKbps;
        _bitrate = Math.Max(Math.Min(FloorKbps, _maximum), _bitrate * 0.8);
        return before != BitrateKbps;
    }
}
