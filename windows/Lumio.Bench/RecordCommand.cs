using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FFmpeg.AutoGen;
using Lumio.Core;
using Lumio.Media;
using Vortice.DXGI;

namespace Lumio.Bench;

/// <summary>Proves the MP4 session recorder end to end: real encoded pictures and Opus sound, a lossy jittery network and broken disks.</summary>
internal static unsafe class RecordCommand
{
    private const int W = 1920, H = 1080, FPS = 60;
    private const int SW = 1280, SH = 720;
    private const long QueueLimit = 64L * 1024 * 1024;

    private sealed record Result(bool Ok, List<string> Failures, object Details) : IChecked;

    private static readonly VideoCodec[] VideoCodecs = [VideoCodec.H264, VideoCodec.Hevc, VideoCodec.Av1];

    private static string Ext(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + full[2..];
        return @"\\?\" + full;
    }

    private static double Fin(double value, double fallback = -1) => double.IsFinite(value) ? Math.Round(value, 2) : fallback;

    private static string Short(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        return path.Length <= 70 ? path : "…" + path[^60..];
    }

    public static object Run(Options o)
    {
        if (o.Has("child")) return RunChild(o);
        if (o.Text("drift-worker", "") is { Length: > 0 } workerName) return RunDriftWorker(o, workerName);
        var failures = new List<string>();
        var log = new List<string>();
        var details = new Dictionary<string, object?>();
        var outDir = Path.GetFullPath(o.Text("out", Path.Combine(".work", "tmp", "record")));
        var seconds = o.Int("seconds", 10);
        if (seconds < 4) seconds = 10;
        Directory.CreateDirectory(Ext(outDir));
        details["out"] = outDir;
        using var gpu = GpuDevice.ForViewer();
        var specs = EncoderCatalog.For(gpu);
        var selected = new List<(VideoCodec Codec, EncoderSpec Spec)>();
        var skipped = new List<object>();
        foreach (var codec in VideoCodecs)
        {
            if (o.Has("codec") && o.Codec != codec) continue;
            var spec = specs.FirstOrDefault(s => s.Codec == codec);
            if (spec == null)
            {
                skipped.Add(new { codec = CodecName(codec), reason = "这台电脑没有可用的该编码器" });
                continue;
            }

            selected.Add((codec, spec));
        }

        details["skippedCodecs"] = skipped;
        if (selected.Count == 0)
        {
            failures.Add("没有可用的视频编码器");
            return new Result(false, failures, details);
        }

        var sampleSpec = selected[0];
        List<(byte[] Data, bool Key)> samples;
        byte[][] audioSamples;
        var alone = o.Has("only-order") || o.Has("only-drift") || o.Has("only-tail") || o.Has("only-review");
        if (alone)
        {
            try
            {
                samples = EncodeSamples(gpu, sampleSpec.Spec, 640, 360, 30, 30);
                audioSamples = EncodeAudioPackets(2, out _);
                if (samples.Count < 30 || !samples[0].Key || samples[1].Key)
                    failures.Add("样本编码器没有给出预期的关键帧/非关键帧");
            }
            catch (Exception ex)
            {
                failures.Add("无法生成测试样本: " + ex.Message);
                log.Add(ex.ToString());
                return new Result(false, failures, details);
            }

            if (o.Has("only-order"))
            {
                details["order"] = OrderTest(sampleSpec.Spec, sampleSpec.Codec, samples, audioSamples, outDir, failures);
            }

            if (o.Has("only-drift"))
            {
                try
                {
                    var onlyCase = o.Text("drift-case", "");
                    details["drift"] = DriftTest(gpu, sampleSpec.Spec, sampleSpec.Codec, outDir, failures, onlyCase.Length == 0 ? null : onlyCase);
                }
                catch (Exception ex)
                {
                    failures.Add("一小时漂移检查失败: " + ex.Message);
                    log.Add(ex.ToString());
                }
            }

            if (o.Has("only-review")) details["review"] = ReviewTest(gpu, specs, sampleSpec.Spec, samples, audioSamples, outDir, failures);

            if (o.Has("only-tail"))
            {
                try
                {
                    details["tails"] = TailTest(sampleSpec.Spec, sampleSpec.Codec, samples, audioSamples, outDir, failures);
                }
                catch (Exception ex)
                {
                    failures.Add("尾帧检查失败: " + ex.Message);
                    log.Add(ex.ToString());
                }
            }

            if (failures.Count > 0) details["failures"] = failures;
            foreach (var failure in failures) Console.Error.WriteLine("  FAIL: " + failure);
            return new Result(failures.Count == 0, failures, details);
        }

        var table = new List<object>();
        foreach (var (codec, spec) in selected)
        {
            Console.Error.WriteLine($"record: {CodecName(codec)} / {spec.Name}: {seconds} s at {W}x{H}x{FPS}");
            try
            {
                table.Add(RecordMain(gpu, spec, codec, outDir, seconds, failures, log));
            }
            catch (Exception ex)
            {
                failures.Add($"{CodecName(codec)}: 主录制过程失败: {ex.GetType().Name}: {ex.Message}");
                log.Add(ex.ToString());
            }
        }

        details["sessions"] = table;

        try
        {
            samples = EncodeSamples(gpu, sampleSpec.Spec, 640, 360, 30, 30);
            audioSamples = EncodeAudioPackets(2, out _);
            if (samples.Count < 30 || !samples[0].Key || samples[1].Key)
                failures.Add("样本编码器没有给出预期的关键帧/非关键帧");
        }
        catch (Exception ex)
        {
            failures.Add("无法生成测试样本: " + ex.Message);
            log.Add(ex.ToString());
            return new Result(false, failures, details);
        }

        try
        {
            details["order"] = OrderTest(sampleSpec.Spec, sampleSpec.Codec, samples, audioSamples, outDir, failures);
        }
        catch (Exception ex)
        {
            failures.Add("并发顺序检查失败: " + ex.Message);
            log.Add(ex.ToString());
        }

        try
        {
            details["edges"] = EdgeTest(sampleSpec.Spec, sampleSpec.Codec, samples, audioSamples, outDir, failures);
        }
        catch (Exception ex)
        {
            failures.Add("首关键帧/收尾检查失败: " + ex.Message);
            log.Add(ex.ToString());
        }

        try
        {
            details["codecRollover"] = CodecRolloverTest(gpu, specs, sampleSpec.Codec, samples, audioSamples, outDir, failures);
        }
        catch (Exception ex)
        {
            failures.Add("换编码器检查失败: " + ex.Message);
            log.Add(ex.ToString());
        }

        try
        {
            details["slowDisk"] = SlowDiskTest(sampleSpec.Spec, sampleSpec.Codec, samples, outDir, failures);
        }
        catch (Exception ex)
        {
            failures.Add("慢磁盘检查失败: " + ex.Message);
            log.Add(ex.ToString());
        }

        // Three hour-long accelerated feeds run as child processes alongside the remaining checks so that the whole
        // proof stays inside the bench watchdog. Each child feeds ticks (no real-time waiting).
        var driftBudget = 83_000L;
        var driftSw = Stopwatch.StartNew();
        var driftJobs = StartDriftWorkers(outDir);

        try
        {
            details["lowDisk"] = LowDiskTest(sampleSpec.Spec, sampleSpec.Codec, samples, outDir, failures);
        }
        catch (Exception ex)
        {
            failures.Add("磁盘空间检查失败: " + ex.Message);
            log.Add(ex.ToString());
        }

        try
        {
            details["videoQueue"] = VideoQueueTest(sampleSpec.Spec, sampleSpec.Codec, samples, outDir, failures);
        }
        catch (Exception ex)
        {
            failures.Add("Video() 计时失败: " + ex.Message);
            log.Add(ex.ToString());
        }

        try
        {
            details["loop"] = LoopTest(gpu, sampleSpec.Spec, sampleSpec.Codec, samples, audioSamples, outDir, failures);
        }
        catch (Exception ex)
        {
            failures.Add("反复启停检查失败: " + ex.Message);
            log.Add(ex.ToString());
        }

        try
        {
            details["kill"] = KillTest(sampleSpec.Spec, sampleSpec.Codec, outDir, failures);
        }
        catch (Exception ex)
        {
            failures.Add("强杀进程检查失败: " + ex.Message);
            log.Add(ex.ToString());
        }

        try
        {
            details["tails"] = TailTest(sampleSpec.Spec, sampleSpec.Codec, samples, audioSamples, outDir, failures);
        }
        catch (Exception ex)
        {
            failures.Add("尾帧检查失败: " + ex.Message);
            log.Add(ex.ToString());
        }

        try
        {
            details["review"] = ReviewTest(gpu, specs, sampleSpec.Spec, samples, audioSamples, outDir, failures);
        }
        catch (Exception ex)
        {
            failures.Add("断续/换文件检查失败: " + ex.Message);
            log.Add(ex.ToString());
        }

        details["drift"] = FinishDriftWorkers(driftJobs, failures, driftBudget, driftSw);

        if (log.Count > 0) details["log"] = log;
        if (failures.Count > 0) details["failures"] = failures;
        Console.Error.WriteLine($"record: done, {failures.Count} failure(s)");
        foreach (var failure in failures) Console.Error.WriteLine("  FAIL: " + failure);
        return new Result(failures.Count == 0, failures, details);
    }

    private sealed record DriftJob(string Name, Process Process, Task<string> StandardOutput, Task<string> StandardError);

    private static readonly string[] DriftCaseNames = ["plus600", "minus600", "plus600-loss-jitter"];

    private static List<DriftJob> StartDriftWorkers(string outDir)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("cannot locate the bench executable");
        var jobs = new List<DriftJob>();
        foreach (var name in DriftCaseNames)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("record");
            psi.ArgumentList.Add("--drift-worker");
            psi.ArgumentList.Add(name);
            psi.ArgumentList.Add("--out");
            psi.ArgumentList.Add(outDir);
            psi.ArgumentList.Add("--codec");
            psi.ArgumentList.Add("h264");
            var process = Process.Start(psi) ?? throw new InvalidOperationException("cannot start drift worker " + name);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            jobs.Add(new DriftJob(name, process, stdout, stderr));
            Console.Error.WriteLine($"record: drift worker {name} started (pid {process.Id})");
        }

        return jobs;
    }

    private static object RunDriftWorker(Options o, string name)
    {
        var failures = new List<string>();
        var details = new Dictionary<string, object?>();
        var outDir = Path.GetFullPath(o.Text("out", Path.Combine(".work", "tmp", "record")));
        Directory.CreateDirectory(Ext(outDir));
        using var gpu = GpuDevice.ForViewer();
        var spec = EncoderCatalog.For(gpu).FirstOrDefault(s => s.Codec == VideoCodec.H264);
        if (spec == null)
        {
            failures.Add("这台电脑没有可用的 H.264 编码器");
            return new Result(false, failures, details);
        }

        try
        {
            details["drift"] = DriftTest(gpu, spec, VideoCodec.H264, outDir, failures, name);
        }
        catch (Exception ex)
        {
            failures.Add("一小时漂移检查失败: " + ex.Message);
            details["log"] = ex.ToString();
        }

        if (failures.Count > 0) details["failures"] = failures;
        return new Result(failures.Count == 0, failures, details);
    }

    private static object FinishDriftWorkers(List<DriftJob> jobs, List<string> failures, long budgetMs, Stopwatch sw)
    {
        var rows = new List<object>();
        var allOk = true;
        foreach (var job in jobs)
        {
            var remaining = (int)Math.Max(0, budgetMs - sw.ElapsedMilliseconds);
            if (!job.Process.WaitForExit(remaining))
            {
                try { job.Process.Kill(entireProcessTree: true); } catch (Exception ex) { MediaLog.Debug("record: kill drift worker: " + ex.Message); }
                try { job.Process.WaitForExit(2000); } catch (Exception ex) { MediaLog.Debug("record: wait drift worker: " + ex.Message); }
                failures.Add($"一小时漂移 {job.Name}: 未在 {budgetMs / 1000} s 内完成");
                allOk = false;
                rows.Add(new { name = job.Name, ok = false });
                continue;
            }

            var stdout = job.StandardOutput.GetAwaiter().GetResult();
            var stderr = job.StandardError.GetAwaiter().GetResult();
            try
            {
                using var doc = JsonDocument.Parse(stdout);
                var root = doc.RootElement;
                var ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                if (!ok)
                {
                    allOk = false;
                    if (root.TryGetProperty("failures", out var fl))
                        foreach (var f in fl.EnumerateArray()) failures.Add("漂移 " + job.Name + ": " + (f.GetString() ?? ""));
                    var tail = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(4);
                    foreach (var line in tail) Console.Error.WriteLine("  [" + job.Name + "] " + line.Trim());
                }

                if (root.TryGetProperty("details", out var det) && det.TryGetProperty("drift", out var dr)
                    && dr.TryGetProperty("cases", out var cs) && cs.GetArrayLength() > 0)
                {
                    rows.Add(cs[0].Clone());
                }
                else
                {
                    allOk = false;
                    failures.Add($"一小时漂移 {job.Name}: 子进程没有返回结果");
                    rows.Add(new { name = job.Name, ok = false });
                }
            }
            catch (Exception ex)
            {
                allOk = false;
                failures.Add($"一小时漂移 {job.Name}: 子进程输出无法解析: {ex.Message}");
                rows.Add(new { name = job.Name, ok = false });
            }
        }

        return new { ok = allOk && rows.Count == DriftCaseNames.Length, cases = rows };
    }

    private static string CodecName(VideoCodec codec) => codec switch
    {
        VideoCodec.H264 => "h264",
        VideoCodec.Hevc => "hevc",
        _ => "av1"
    };

    private static long PeriodTick(int fps) => (long)Math.Round(Clock.Frequency / (double)fps);

    private static void WaitUntil(long tick)
    {
        while (true)
        {
            var remain = tick - Clock.Now;
            if (remain <= 0) return;
            if (remain > Clock.Frequency / 500) Thread.Sleep(1);
            else Thread.Yield();
        }
    }

    private static uint Hash(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }

    // Arrival jitter of the network: up to 1.5 ms for pictures, 2.5 ms for sound; both always late, never early.
    private static double JitterVideo(int k) => 0.0002 + 0.0013 * ((Hash((uint)k + 0x1111u) & 0xFFFF) / 65535.0);
    private static double JitterAudio(int i) => 0.0005 + 0.0020 * ((Hash((uint)i + 0x9E37u) & 0xFFFF) / 65535.0);

    private static GpuPicture MakeFlat(GpuDevice gpu, int w, int h, byte value)
    {
        var picture = new GpuPicture(gpu, w, h, Format.B8G8R8A8_UNorm);
        var pixels = new byte[w * h * 4];
        Array.Fill(pixels, value);
        gpu.Context.UpdateSubresource<byte>(pixels, picture.Texture, 0, (uint)w * 4, 0);
        return picture;
    }

    private static GpuPicture MakeWhite(GpuDevice gpu, int w, int h) => MakeFlat(gpu, w, h, 255);

    private static List<(byte[] Data, bool Key)> EncodeSamples(GpuDevice gpu, EncoderSpec spec, int width, int height, int fps, int count)
    {
        var format = new VideoFormat(spec.Codec, width, height, fps, VideoSource.AutoBitrate(spec.Codec, width, height, fps));
        var list = new List<(byte[] Data, bool Key)>();
        using var encoder = new VideoEncoder(gpu, spec, format, new EncoderTuning(1));
        using var converter = new PictureConverter(gpu, width, height);
        using var picture = TestPicture.Create(gpu, width, height, 0);
        for (var i = 0; i < count; i++)
        {
            var (luma, chroma) = encoder.NextTarget();
            using (gpu.Exclusive()) converter.Convert(picture, luma, chroma);
            encoder.Submit(i == 0, i, (data, key, ticks) => list.Add((data.ToArray(), key)));
        }

        return list;
    }

    private static byte[][] EncodeAudioPackets(int seconds, out bool[] lost)
    {
        var count = seconds * 100;
        var packets = new byte[count][];
        lost = new bool[count];
        using var packer = new OpusPacker();
        var pcm = new float[960];
        for (var i = 0; i < count; i++)
        {
            // 10% of packets are lost. The click packets (every 100th) are never lost, so start and end can be compared.
            lost[i] = i > 0 && i % 10 == 5;
            var inSecond = i % 100;
            for (var n = 0; n < 480; n++)
            {
                var sample = i * 480 + n;
                var v = (float)(0.04 * Math.Sin(2 * Math.PI * 220 * sample / 48000.0));
                if (inSecond == 0 && n < 250)
                {
                    var env = 0.8 * (1.0 - n / 250.0);
                    v += (float)(env * Math.Sin(2 * Math.PI * 2000 * n / 48000.0));
                }

                pcm[2 * n] = v;
                pcm[2 * n + 1] = v;
            }

            packets[i] = packer.Encode(pcm).ToArray();
        }

        return packets;
    }

    private static byte[] RepeatTo(byte[] source, int length)
    {
        var data = new byte[length];
        for (var off = 0; off < length; off += source.Length)
        {
            var n = Math.Min(source.Length, length - off);
            Buffer.BlockCopy(source, 0, data, off, n);
        }

        return data;
    }

    // One second of quiet with a click at its start: enough to measure the sound clock without heavy encoding.
    private static byte[][] EncodeDriftCycle()
    {
        var packets = new byte[100][];
        using var packer = new OpusPacker();
        var pcm = new float[960];
        for (var i = 0; i < 100; i++)
        {
            Array.Clear(pcm);
            if (i == 0)
            {
                for (var n = 0; n < 250; n++)
                {
                    var v = (float)(0.8 * (1.0 - n / 250.0) * Math.Sin(2 * Math.PI * 2000 * n / 48000.0));
                    pcm[2 * n] = v;
                    pcm[2 * n + 1] = v;
                }
            }
            packets[i] = packer.Encode(pcm).ToArray();
        }
        return packets;
    }

    // ---------------------------------------------------------------- main session

    private static object RecordMain(GpuDevice gpu, EncoderSpec spec, VideoCodec codec, string outDir, int seconds, List<string> failures, List<string> log)
    {
        var totalFrames = seconds * FPS;
        var gapStart = seconds > 7 ? 3 * FPS : -1;
        var gapEnd = seconds > 7 ? 6 * FPS : -1;
        var changeFrame = seconds > 9 ? 8 * FPS : totalFrames;
        var twoFiles = changeFrame < totalFrames;
        var clickCount = seconds;
        var audioCount = seconds * 100;

        var formatA = new VideoFormat(codec, W, H, FPS, VideoSource.AutoBitrate(codec, W, H, FPS));
        var formatB = new VideoFormat(codec, SW, SH, FPS, VideoSource.AutoBitrate(codec, SW, SH, FPS));

        // A long Chinese path (over 260 characters in the output folder).
        var longDir = Path.Combine(outDir, "长路径目录-" + new string('长', 80), new string('录', 40));
        Directory.CreateDirectory(Ext(longDir));
        var baseName = "会话录像-" + new string('像', 80);
        var path = Path.Combine(longDir, baseName + ".mp4");
        if (File.Exists(Ext(path))) File.Delete(Ext(path));
        for (var n = 2; File.Exists(Ext(Path.Combine(longDir, baseName + " (" + n + ").mp4"))); n++)
            File.Delete(Ext(Path.Combine(longDir, baseName + " (" + n + ").mp4")));

        var audioPackets = EncodeAudioPackets(seconds, out var lost);
        var audioLost = lost.Count(x => x);
        var recorder = new LumioMediaFactory().CreateRecorder(path) ?? throw new InvalidOperationException("CreateRecorder returned null");
        var failedMessages = new List<string>();
        recorder.Failed += m =>
        {
            lock (failedMessages) failedMessages.Add(m);
        };

        var videoBase = Clock.Now + Clock.FromMs(1000);
        long VideoTarget(int k) => videoBase + (long)Math.Round((k / (double)FPS + JitterVideo(k)) * Clock.Frequency);
        long AudioTarget(int i) => videoBase + (long)Math.Round((0.01 + i * 0.01 * 1.0002 + JitterAudio(i)) * Clock.Frequency); // sound clock 200 ppm slow

        Exception? videoError = null, audioError = null;
        var encoded = 0;
        var sentAudio = 0;
        IReadOnlyList<string>? duringFiles = null;
        var audioThreadId = 0;
        var videoThreadId = 0;

        var videoThread = new Thread(() =>
        {
            videoThreadId = Environment.CurrentManagedThreadId;
            GpuPicture? whiteA = null, whiteB = null;
            var picsA = new GpuPicture[4];
            var picsB = new GpuPicture[4];
            try
            {
                for (var i = 0; i < 4; i++)
                {
                    picsA[i] = TestPicture.Create(gpu, W, H, i);
                    picsB[i] = TestPicture.Create(gpu, SW, SH, i);
                }

                whiteA = MakeWhite(gpu, W, H);
                whiteB = MakeWhite(gpu, SW, SH);

                using var encA = new VideoEncoder(gpu, spec, formatA, new EncoderTuning(1));
                using var encB = twoFiles ? new VideoEncoder(gpu, spec, formatB, new EncoderTuning(1)) : null;
                using var convA = new PictureConverter(gpu, W, H);
                using var convB = twoFiles ? new PictureConverter(gpu, SW, SH) : null;

                for (var k = 0; k < totalFrames; k++)
                {
                    if (k == gapStart) WaitUntil(VideoTarget(gapEnd));
                    if (k >= gapStart && k < gapEnd) continue;
                    var arrival = VideoTarget(k);
                    WaitUntil(arrival);
                    var useB = twoFiles && k >= changeFrame;
                    var encoder = useB ? encB! : encA;
                    var converter = useB ? convB! : convA;
                    var format = useB ? formatB : formatA;
                    var white = k % FPS == 0;
                    var picture = white
                        ? (useB ? whiteB : whiteA)
                        : (useB ? picsB[k & 3] : picsA[k & 3]);
                    var key = white || k == changeFrame;
                    var (luma, chroma) = encoder.NextTarget();
                    using (gpu.Exclusive()) converter.Convert(picture, luma, chroma);
                    var frameFormat = format;
                    encoder.Submit(key, k, (data, isKey, ticks) =>
                    {
                        // Same order as ViewerMedia: the frame arrives at CompleteTicks and goes to the recorder right here.
                        // The arrival tick carries the modeled network jitter rather than scheduler and encoder delays.
                        recorder.Video(data, isKey, arrival, frameFormat);
                        var n = Interlocked.Increment(ref encoded);
                        if (n % 60 == 0) Console.Error.WriteLine($"record: {CodecName(codec)} {n}/{totalFrames} pictures");
                    });
                }
            }
            catch (Exception ex)
            {
                videoError = ex;
            }
            finally
            {
                foreach (var p in picsA) p?.Dispose();
                foreach (var p in picsB) p?.Dispose();
                whiteA?.Dispose();
                whiteB?.Dispose();
            }
        }) { Name = "record-video", IsBackground = true };

        var audioThread = new Thread(() =>
        {
            audioThreadId = Environment.CurrentManagedThreadId;
            try
            {
                for (var i = 0; i < audioCount; i++)
                {
                    var arrival = AudioTarget(i);
                    WaitUntil(arrival);
                    if (lost[i]) continue;
                    recorder.Audio((uint)(i + 1), audioPackets[i], arrival);
                    Interlocked.Increment(ref sentAudio);
                }
            }
            catch (Exception ex)
            {
                audioError = ex;
            }
        }) { Name = "record-audio", IsBackground = true };

        videoThread.Start();
        audioThread.Start();
        Thread.Sleep(1200);
        duringFiles = recorder.Files;
        videoThread.Join();
        audioThread.Join();

        var finish = recorder.FinishAsync();
        var finished = finish.Wait(20_000);
        var files = finished ? finish.Result : Array.Empty<string>();
        var length = recorder.Length;
        var bytes = recorder.Bytes;
        recorder.Dispose();

        void Check(bool ok, string what)
        {
            if (!ok) failures.Add($"{CodecName(codec)}: {what}");
        }

        Check(videoError == null, "视频线程: " + videoError);
        Check(audioError == null, "音频线程: " + audioError);
        if (videoError != null) log.Add(videoError.ToString());
        if (audioError != null) log.Add(audioError.ToString());
        Check(finished, "FinishAsync 未在 20 s 内完成");
        Check(failedMessages.Count == 0, "录制意外失败: " + string.Join("; ", failedMessages));
        var gapFramesSkipped = gapEnd > gapStart ? gapEnd - gapStart : 0;
        Check(encoded == totalFrames - gapFramesSkipped, $"只收到 {encoded}/{totalFrames - gapFramesSkipped} 帧编码输出");
        Check(sentAudio == audioCount - audioLost, $"只发送 {sentAudio} 个音频包");
        if (duringFiles != null)
            Check(duringFiles.Count == 1 && duringFiles[0] == path, "录制中 Files 应只含正在写的第一个文件");

        var expectedFiles = twoFiles ? 2 : 1;
        Check(files.Count == expectedFiles, $"FinishAsync 返回 {files.Count} 个文件，应为 {expectedFiles}");
        Check(length.TotalSeconds > 0, "Length 为 0");
        Check(bytes > 0, "Bytes 为 0");
        var expectedPath2 = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + " (2)" + Path.GetExtension(path));
        if (files.Count >= 1) Check(files[0] == path, "第一个文件名不对");
        if (twoFiles && files.Count >= 2) Check(files[1] == expectedPath2, "第二个文件名不对（应为 name (2).mp4）");
        Check(Math.Abs((length - TimeSpan.FromSeconds(seconds)).TotalMilliseconds) <= 50, $"Length={length.TotalSeconds:0.000}s 与 {seconds}s 相差超过 50 ms");
        Check(Math.Abs((length - TimeSpan.FromSeconds(seconds)).TotalMilliseconds) <= 50, "Length 不在 50 ms 内");

        var rows = new List<object>();
        var totalWhite = 0;
        var totalClicks = 0;
        double skewStart = double.NaN, skewEnd = double.NaN, maxClickOffset = 0;
        for (var index = 0; index < files.Count; index++)
        {
            var fileStart = index == 0 ? 0.0 : changeFrame / (double)FPS;
            var fileEnd = index == 0 ? (twoFiles ? changeFrame / (double)FPS : seconds) : seconds;
            var prefix = $"{CodecName(codec)}/{Path.GetFileName(files[index])[..8]}…";
            FileProbe p;
            try
            {
                p = ProbeFile(files[index], fullDecode: true);
            }
            catch (Exception ex)
            {
                Check(false, $"{prefix}: 无法用 libavformat 打开/解码: {ex.Message}");
                log.Add(ex.ToString());
                continue;
            }

            var expectedFrames = 0;
            for (var k = 0; k < totalFrames; k++)
            {
                var t = k / (double)FPS;
                if (t < fileStart - 1e-9 || t >= fileEnd - 1e-9) continue;
                if (k >= gapStart && k < gapEnd) continue;
                expectedFrames++;
            }

            var expectedDur = fileEnd - fileStart;
            Check(p.Format.Contains("mp4", StringComparison.Ordinal), $"{prefix}: 容器为 {p.Format}，应为 mp4");
            Check(p.MoovBeforeMdat && !p.HasMoof, $"{prefix}: 不是索引在前面的普通 MP4（boxes: {p.TopLevel}）");
            Check(p.VideoCodec == CodecName(codec), $"{prefix}: 视频编码 {p.VideoCodec}，应为 {CodecName(codec)}");
            var expectedTag = codec == VideoCodec.H264 ? "avc1" : codec == VideoCodec.Hevc ? "hvc1" : "av01";
            Check(p.VideoTag == expectedTag, $"{prefix}: 视频 tag {p.VideoTag}，应为 {expectedTag}");
            Check(p.Width == (index == 0 ? W : SW) && p.Height == (index == 0 ? H : SH), $"{prefix}: 尺寸 {p.Width}x{p.Height}");
            Check(p.ExtradataOk, $"{prefix}: extradata 不完整（{p.ExtradataSize} 字节）");
            Check(p.VideoDecodeError == null, $"{prefix}: 视频解码错误 {p.VideoDecodeError}");
            Check(p.ReadError == null, $"{prefix}: 读包错误 {p.ReadError}");
            Check(p.VideoPackets == expectedFrames, $"{prefix}: 视频包 {p.VideoPackets}，应为 {expectedFrames}");
            Check(p.VideoFrames == expectedFrames, $"{prefix}: 解码出 {p.VideoFrames} 帧，应为 {expectedFrames}");
            Check(p.FrameSizeMismatch == 0, $"{prefix}: {p.FrameSizeMismatch} 帧解码尺寸与轨道不符");
            Check(p.VideoFramesWithoutPts == 0, $"{prefix}: {p.VideoFramesWithoutPts} 帧没有时间戳");
            Check(p.VideoPacketPtsStrict, $"{prefix}: 视频包时间戳不是严格递增");
            Check(p.VideoFramePtsStrict, $"{prefix}: 视频帧时间戳不是严格递增");
            Check(Math.Abs(p.FirstVideoPacketTime) <= 1.0, $"{prefix}: 第一个视频包时间 {p.FirstVideoPacketTime:0.0} ms，应从 0 附近开始");
            Check(Math.Abs(p.DurationSec - expectedDur) * 1000 <= 50, $"{prefix}: 时长 {p.DurationSec * 1000:0.0} ms，应为 {expectedDur * 1000:0.0} ms ± 50 ms");
            Check(p.VideoDurationSec > 0 && Math.Abs(p.VideoDurationSec - expectedDur) * 1000 <= 50, $"{prefix}: 视频轨时长 {p.VideoDurationSec:0.000} s");

            // White pictures and clicks at every second.
            var expectedWhites = new List<double>();
            var expectedClicks = new List<double>();
            for (var s = 0; s < clickCount; s++)
            {
                var t = (double)s;
                if (t < fileStart - 1e-9 || t >= fileEnd - 1e-9) continue;
                expectedClicks.Add(t - fileStart);
                if (s >= gapStart / FPS && s < gapEnd / FPS) continue;
                expectedWhites.Add(t - fileStart);
            }

            var whiteOffsets = new List<double>();
            foreach (var exp in expectedWhites)
            {
                var best = p.WhiteTimes.Count == 0 ? double.NaN : p.WhiteTimes.OrderBy(x => Math.Abs(x - exp)).First();
                whiteOffsets.Add(Math.Abs(best - exp) * 1000);
            }

            Check(p.WhiteTimes.Count == expectedWhites.Count, $"{prefix}: 白画面 {p.WhiteTimes.Count} 帧，应为 {expectedWhites.Count} 帧");
            var maxWhite = whiteOffsets.Where(x => !double.IsNaN(x)).DefaultIfEmpty(0).Max();
            Check(maxWhite <= 30, $"{prefix}: 白画面时间最大偏差 {maxWhite:0.0} ms");

            var clickTimes = new List<double>();
            var clickOffsets = new List<double>();
            foreach (var exp in expectedClicks)
            {
                var onset = FindClick(p, exp);
                if (double.IsNaN(onset))
                {
                    Check(false, $"{prefix}: 在 {exp:0.00}s 附近找不到点击声");
                    clickOffsets.Add(double.NaN);
                    continue;
                }

                clickTimes.Add(onset);
                var off = (onset - exp) * 1000;
                clickOffsets.Add(Math.Abs(off));
                maxClickOffset = Math.Max(maxClickOffset, Math.Abs(off));
            }

            Check(clickOffsets.All(x => !double.IsNaN(x) && x <= 20), $"{prefix}: 点击声最大偏差 {clickOffsets.Where(x => !double.IsNaN(x)).DefaultIfEmpty(0).Max():0.0} ms（应 ≤ 20 ms）");

            // Start and end: the white picture and the click must be together.
            if (fileStart == 0 && expectedClicks.Count > 0 && expectedClicks[0] == 0)
            {
                var white0 = p.WhiteTimes.Count > 0 ? p.WhiteTimes.Min() : double.NaN;
                var click0 = FindClick(p, 0);
                if (!double.IsNaN(white0) && !double.IsNaN(click0))
                {
                    skewStart = (white0 - click0) * 1000;
                    Check(Math.Abs(skewStart) <= 20, $"{prefix}: 开头白画面与点击声相差 {skewStart:0.0} ms（应 ≤ 20 ms）");
                }
            }

            if (fileEnd >= seconds - 1e-9 && expectedClicks.Count > 0)
            {
                var exp = expectedClicks[^1];
                var whiteEnd = p.WhiteTimes.Count > 0 ? p.WhiteTimes.OrderBy(x => Math.Abs(x - exp)).First() : double.NaN;
                var clickEnd = FindClick(p, exp);
                if (!double.IsNaN(whiteEnd) && !double.IsNaN(clickEnd))
                {
                    skewEnd = (whiteEnd - clickEnd) * 1000;
                    Check(Math.Abs(skewEnd) <= 20, $"{prefix}: 结尾白画面与点击声相差 {skewEnd:0.0} ms（应 ≤ 20 ms）");
                }
            }

            var audioOk = p.AudioCodec == "aac" && p.AudioTag == "mp4a";
            Check(audioOk, $"{prefix}: 音频 {p.AudioCodec}/{p.AudioTag}，应为 aac/mp4a");
            Check(p.AudioRate == 48000 && p.AudioChannels == 2, $"{prefix}: 音频 {p.AudioRate} Hz / {p.AudioChannels} 声道，应为 48000/2");
            Check(p.AudioProfile == 1, $"{prefix}: AAC profile {p.AudioProfile}，应为 AAC-LC (1)");
            Check(p.AudioExtradataOk, $"{prefix}: AudioSpecificConfig 不对（{p.AudioExtradataSize} 字节）");
            Check(p.AudioDecodeError == null, $"{prefix}: 音频解码错误 {p.AudioDecodeError}");
            Check(p.AudioFrames > 0, $"{prefix}: 没有解出音频帧");
            Check(p.AudioPtsStrict && p.AudioFramePtsStrict, $"{prefix}: 音频时间戳不是严格递增");
            Check(p.AudioPackets > 0, $"{prefix}: 没有音频包");
            var expectAudioLen = expectedDur - 0.05;
            Check(p.AudioDecodedSeconds >= expectAudioLen && p.AudioDecodedSeconds <= expectedDur + 0.12, $"{prefix}: 解码音频 {p.AudioDecodedSeconds:0.000}s，应约 {expectedDur:0.000}s");
            Check(p.AudioMeasuredKbps >= 100 && p.AudioMeasuredKbps <= 230, $"{prefix}: AAC 平均码率 {p.AudioMeasuredKbps:0.0} kbps，应约 160 kbps");

            // Individual audio frames must start close to their timestamps (first ones may be negative for priming).
            Check(p.MaxAudioFrameJumpMs <= 45, $"{prefix}: 音频帧 pts 相邻跳跃 {p.MaxAudioFrameJumpMs:0.0} ms");

            totalWhite += p.WhiteTimes.Count;
            totalClicks += clickTimes.Count;
            rows.Add(new
            {
                name = Short(files[index]),
                bytes = p.Bytes,
                durationMs = Math.Round(p.DurationSec * 1000, 1),
                expectedDurationMs = Math.Round(expectedDur * 1000, 1),
                videoCodec = p.VideoCodec,
                videoTag = p.VideoTag,
                width = p.Width,
                height = p.Height,
                videoFrames = p.VideoFrames,
                expectedFrames,
                videoPackets = p.VideoPackets,
                keyPackets = p.KeyPackets,
                firstVideoMs = Fin(p.FirstVideoPacketTime, 0),
                videoPtsStrict = p.VideoPacketPtsStrict && p.VideoFramePtsStrict,
                videoDurationMs = Math.Round(p.VideoDurationSec * 1000, 1),
                extradataBytes = p.ExtradataSize,
                extradataOk = p.ExtradataOk,
                audioCodec = p.AudioCodec,
                audioTag = p.AudioTag,
                audioRate = p.AudioRate,
                audioChannels = p.AudioChannels,
                audioProfile = p.AudioProfile,
                audioKbps = Math.Round(p.AudioMeasuredKbps, 1),
                audioPackets = p.AudioPackets,
                audioFrames = p.AudioFrames,
                audioFirstPacketPts = p.FirstAudioPacketPts == long.MinValue ? "none" : p.FirstAudioPacketPts.ToString(CultureInfo.InvariantCulture),
                audioFirstPacketMs = Fin(p.FirstAudioPacketTime, 0),
                audioPacketPtsFirst = string.Join(",", p.FirstAudioPacketPtsList),
                audioFramePtsFirst = string.Join(",", p.FirstAudioFramePtsList),
                firstLoudSample = p.FirstLoudSample,
                firstLoudRawMs = p.FirstLoudSample < 0 ? -1 : Math.Round((p.FirstAudioFramePts + p.FirstLoudSample) * 1000.0 / 48000, 2),
                audioDecodedSeconds = Math.Round(p.AudioDecodedSeconds, 3),
                audioPtsStrict = p.AudioPtsStrict && p.AudioFramePtsStrict,
                audioFirstFramePts = p.FirstAudioFramePts == long.MinValue ? "none" : p.FirstAudioFramePts.ToString(CultureInfo.InvariantCulture),
                audioSkip = p.AudioSkip,
                audioInitialPadding = p.AudioInitialPadding,
                audioEditMs = Fin(p.AudioEditOffset * 1000, 0),
                whiteFrames = p.WhiteTimes.Count,
                expectedWhiteFrames = expectedWhites.Count,
                maxWhiteOffsetMs = Math.Round(maxWhite, 2),
                clicks = clickTimes.Count,
                clickTimesMs = string.Join(",", clickTimes.Select(x => (x * 1000).ToString("0.0", CultureInfo.InvariantCulture))),
                expectedClicks = expectedClicks.Count,
                maxClickOffsetMs = Math.Round(clickOffsets.Where(x => !double.IsNaN(x)).DefaultIfEmpty(0).Max(), 2),
                moovBeforeMdat = p.MoovBeforeMdat,
                hasMoof = p.HasMoof,
                topLevel = p.TopLevel
            });
        }

        if (twoFiles && files.Count == 2)
        {
            Check(skewStart <= 20 && skewEnd <= 20, "首尾同步未测到");
        }

        return new
        {
            codec = CodecName(codec),
            encoder = spec.Name,
            declaredBitrateKbps = formatA.BitrateKbps,
            totalFrames,
            sentAudio,
            lostAudio = audioLost,
            gapFrames = gapEnd - gapStart > 0 ? gapEnd - gapStart : 0,
            seconds,
            files = rows,
            lengthSeconds = Math.Round(length.TotalSeconds, 3),
            bytes,
            startSkewMs = Fin(skewStart),
            endSkewMs = Fin(skewEnd),
            maxClickOffsetMs = Fin(maxClickOffset, 0),
            clickCount = totalClicks,
            whiteCount = totalWhite
        };
    }

    private static double FindClick(FileProbe p, double expected)
    {
        if (p.Pcm.Count == 0) return double.NaN;
        var sr = 48000.0;
        var startTime = expected - 0.08;
        var endTime = expected + 0.22;
        var j0 = Math.Max(0, (int)Math.Floor((startTime - p.AudioTimeOfSampleZero) * sr));
        var j1 = Math.Min(p.Pcm.Count, (int)Math.Ceiling((endTime - p.AudioTimeOfSampleZero) * sr));
        for (var j = j0; j < j1; j++)
        {
            if (Math.Abs(p.Pcm[j]) > 0.25f)
                return p.AudioTimeOfSampleZero + j / sr;
        }

        return double.NaN;
    }

    // ---------------------------------------------------------------- concurrent Audio + Video (ViewerMedia order)

    private static object OrderTest(EncoderSpec spec, VideoCodec codec, List<(byte[] Data, bool Key)> samples, byte[][] audio, string outDir, List<string> failures)
    {
        var dir = Path.Combine(outDir, "order");
        Directory.CreateDirectory(Ext(dir));
        var path = Path.Combine(dir, "concurrent.mp4");
        if (File.Exists(Ext(path))) File.Delete(Ext(path));
        // ViewerMedia starts with the format recorder configured, then Audio and Video are called from different threads.
        var format = new VideoFormat(codec, 640, 360, 30, 1000);
        var recorder = new LumioMediaFactory().CreateRecorder(path)!;
        var failed = new List<string>();
        recorder.Failed += m => { lock (failed) failed.Add(m); };
        var barrier = new Barrier(2);
        var baseTick = Clock.Now + Clock.FromMs(100);
        var videoCalls = 90;
        var audioCalls = 150;
        var errors = new List<string>();
        var vt = new Thread(() =>
        {
            try
            {
                barrier.SignalAndWait(5000);
                for (var i = 0; i < videoCalls; i++)
                {
                    var s = samples[i % 30];
                    var key = i % 30 == 0;
                    recorder.Video(s.Data, key, baseTick + (long)Math.Round(i * 1000.0 / 30 * Clock.Frequency / 1000), format);
                    if (i % 3 == 0) Thread.Yield();
                }
            }
            catch (Exception ex) { lock (errors) errors.Add("video: " + ex.Message); }
        });
        var at = new Thread(() =>
        {
            try
            {
                barrier.SignalAndWait(5000);
                for (var i = 0; i < audioCalls; i++)
                {
                    recorder.Audio((uint)(i + 1), audio[i % audio.Length], baseTick + (long)Math.Round((0.01 + i * 0.01) * Clock.Frequency));
                    if (i % 3 == 0) Thread.Yield();
                }
            }
            catch (Exception ex) { lock (errors) errors.Add("audio: " + ex.Message); }
        });
        // Warm up the file, then let both threads call at the same time.
        vt.Start();
        at.Start();
        vt.Join();
        at.Join();
        var finish = recorder.FinishAsync();
        var done = finish.Wait(10_000);
        var files = done ? finish.Result : Array.Empty<string>();
        recorder.Dispose();
        var ok = true;
        void Check(bool cond, string what)
        {
            if (!cond) { failures.Add("并发顺序: " + what); ok = false; }
        }

        Check(errors.Count == 0, string.Join("; ", errors));
        Check(failed.Count == 0, "录制失败: " + string.Join("; ", failed));
        Check(done && files.Count == 1, $"完成 {done}，文件数 {files.Count}");
        FileProbe? p = null;
        if (files.Count == 1)
        {
            p = ProbeFile(files[0], fullDecode: true);
            Check(p.VideoFrames == videoCalls, $"视频帧 {p.VideoFrames}，应为 {videoCalls}");
            Check(p.AudioPackets > 0, "没有音频");
            Check(p.ReadError == null, "读错: " + p.ReadError);
            Check(p.VideoDecodeError == null, "解码错: " + p.VideoDecodeError);
        }

        return new
        {
            ok,
            videoCalls,
            audioCalls,
            files = files.Count,
            videoFrames = p?.VideoFrames ?? 0,
            videoPackets = p?.VideoPackets ?? 0,
            keyPackets = p?.KeyPackets ?? 0,
            durationMs = Math.Round((p?.DurationSec ?? 0) * 1000, 1),
            videoBytes = p?.Bytes ?? 0,
            width = p?.Width ?? 0,
            height = p?.Height ?? 0,
            audioPackets = p?.AudioPackets ?? 0,
            audioDecodedMs = Math.Round((p?.AudioDecodedSeconds ?? 0) * 1000, 1),
            audioSkip = p?.AudioSkip ?? 0,
            audioInitialPadding = p?.AudioInitialPadding ?? 0
        };
    }

    // ---------------------------------------------------------------- slow stream

    // Leading non-key pictures, sound before the first key, files without any key, and Dispose without FinishAsync.
    private static object EdgeTest(EncoderSpec spec, VideoCodec codec, List<(byte[] Data, bool Key)> samples, byte[][] audio, string outDir, List<string> failures)
    {
        var dir = Path.Combine(outDir, "edges");
        Directory.CreateDirectory(Ext(dir));
        var format = new VideoFormat(codec, 640, 360, 30, 1000);
        var period = PeriodTick(30);
        var tenMs = (long)Math.Round(Clock.Frequency * 0.01);
        var baseTick = Clock.Now + Clock.FromMs(100);
        var ok = true;
        void Check(bool cond, string what)
        {
            if (!cond)
            {
                failures.Add("首关键帧/收尾: " + what);
                ok = false;
            }
        }

        // A: non-key pictures and a click before the first key must be dropped; the file starts at the key frame.
        var pathA = Path.Combine(dir, "leading.mp4");
        if (File.Exists(Ext(pathA))) File.Delete(Ext(pathA));
        IReadOnlyList<string> filesA = Array.Empty<string>();
        try
        {
            var rec = new LumioMediaFactory().CreateRecorder(pathA)!;
            rec.Audio(1, audio[0], baseTick);
            rec.Audio(2, audio[1], baseTick + tenMs);
            rec.Audio(3, audio[2], baseTick + 2 * tenMs);
            rec.Video(samples[1].Data, false, baseTick, format);
            rec.Video(samples[2].Data, false, baseTick + period, format);
            var keyTick = baseTick + 3 * period;
            rec.Video(samples[0].Data, true, keyTick, format);
            for (var s = 0; s < 20; s++) rec.Audio((uint)(4 + s), audio[3 + s], keyTick + s * tenMs);
            for (var i = 1; i <= 9; i++) rec.Video(samples[i % 30].Data, false, keyTick + i * period, format);
            filesA = rec.FinishAsync().GetAwaiter().GetResult();
            rec.Dispose();
        }
        catch (Exception ex)
        {
            Check(false, "前导检查录制失败: " + ex.Message);
        }

        FileProbe? pA = null;
        if (filesA.Count == 1 && File.Exists(Ext(filesA[0])))
        {
            try { pA = ProbeFile(filesA[0], fullDecode: true); }
            catch (Exception ex) { Check(false, "前导文件探测失败: " + ex.Message); }
        }

        Check(filesA.Count == 1 && filesA.Count == 1 && filesA[0] == pathA, $"文件数 {filesA.Count}");
        if (pA != null)
        {
            Check(pA.KeyPackets == 1 && pA.VideoPackets == 10 && pA.VideoFrames == 10, $"视频包 {pA.VideoPackets} 关键帧 {pA.KeyPackets} 解码帧 {pA.VideoFrames}，应为 10/1/10");
            Check(pA.FirstLoudSample < 0, $"关键帧之前的点击声被保留（样本 {pA.FirstLoudSample}）");
            Check(pA.AudioPackets > 0 && pA.AudioDecodedSeconds > 0.15 && pA.AudioDecodedSeconds < 0.35, $"音频时长 {pA.AudioDecodedSeconds:0.000} s，应约 0.2 s");
            Check(pA.ReadError == null && pA.VideoDecodeError == null && pA.AudioDecodeError == null, "解码错: " + (pA.ReadError ?? pA.VideoDecodeError ?? pA.AudioDecodeError));
            Check(pA.MoovBeforeMdat && !pA.HasMoof, "不是索引在前的普通 MP4");
        }

        // B: a recording with no key frame leaves no file and returns none.
        var pathB = Path.Combine(dir, "no-key.mp4");
        if (File.Exists(Ext(pathB))) File.Delete(Ext(pathB));
        IReadOnlyList<string> filesB = Array.Empty<string>();
        var doneB = false;
        try
        {
            var recB = new LumioMediaFactory().CreateRecorder(pathB)!;
            recB.Video(samples[1].Data, false, baseTick, format);
            recB.Audio(1, audio[0], baseTick);
            var finishB = recB.FinishAsync();
            doneB = finishB.Wait(10_000);
            if (doneB) filesB = finishB.Result;
            recB.Dispose();
        }
        catch (Exception ex)
        {
            Check(false, "无关键帧检查失败: " + ex.Message);
        }

        Check(doneB && filesB.Count == 0, $"无关键帧返回了 {filesB.Count} 个文件");
        Check(!File.Exists(Ext(pathB)), "无关键帧文件没有被删除");

        // C: Dispose without FinishAsync finishes the file and returns within two seconds.
        var pathC = Path.Combine(dir, "dispose.mp4");
        if (File.Exists(Ext(pathC))) File.Delete(Ext(pathC));
        var disposeMs = -1L;
        FileProbe? pC = null;
        try
        {
            var recC = new LumioMediaFactory().CreateRecorder(pathC)!;
            recC.Video(samples[0].Data, true, baseTick, format);
            recC.Video(samples[1].Data, false, baseTick + period, format);
            recC.Video(samples[2].Data, false, baseTick + 2 * period, format);
            recC.Audio(1, audio[1], baseTick);
            recC.Audio(2, audio[2], baseTick + tenMs);
            recC.Audio(3, audio[3], baseTick + 2 * tenMs);
            var sw = Stopwatch.StartNew();
            recC.Dispose();
            sw.Stop();
            disposeMs = sw.ElapsedMilliseconds;
            if (File.Exists(Ext(pathC))) pC = ProbeFile(pathC, fullDecode: true);
        }
        catch (Exception ex)
        {
            Check(false, "Dispose 检查失败: " + ex.Message);
        }

        Check(disposeMs >= 0 && disposeMs <= 2000, $"Dispose 用时 {disposeMs} ms");
        if (pC != null)
        {
            Check(pC.Format.Contains("mp4", StringComparison.Ordinal) && pC.MoovBeforeMdat && !pC.HasMoof, "没有写成索引在前的 MP4");
            Check(pC.VideoFrames == 3 && pC.AudioPackets > 0, $"解码帧 {pC.VideoFrames}，音频包 {pC.AudioPackets}");
            Check(pC.ReadError == null && pC.VideoDecodeError == null && pC.AudioDecodeError == null, "解码错: " + (pC.ReadError ?? pC.VideoDecodeError ?? pC.AudioDecodeError));
        }
        else
        {
            Check(false, "Dispose 后没有可读文件");
        }

        return new
        {
            ok,
            leading = new
            {
                files = filesA.Count,
                videoPackets = pA?.VideoPackets ?? 0,
                keyPackets = pA?.KeyPackets ?? 0,
                videoFrames = pA?.VideoFrames ?? 0,
                audioPackets = pA?.AudioPackets ?? 0,
                audioDecodedMs = Math.Round((pA?.AudioDecodedSeconds ?? 0) * 1000, 1),
                firstLoudSample = pA?.FirstLoudSample ?? -1
            },
            noKey = new { done = doneB, files = filesB.Count, deleted = !File.Exists(Ext(pathB)) },
            dispose = new
            {
                ms = disposeMs,
                format = pC?.Format ?? "",
                hasMoof = pC?.HasMoof ?? true,
                moovBeforeMdat = pC?.MoovBeforeMdat ?? false,
                videoFrames = pC?.VideoFrames ?? 0,
                audioPackets = pC?.AudioPackets ?? 0,
                decodeError = pC?.ReadError ?? pC?.VideoDecodeError ?? pC?.AudioDecodeError ?? ""
            }
        };
    }

    // Sound that stops and comes back, numbers that begin again, a new encoder at the same size, and what happens to finished files.
    private static object ReviewTest(GpuDevice gpu, List<EncoderSpec> specs, EncoderSpec spec, List<(byte[] Data, bool Key)> samples, byte[][] audio, string outDir, List<string> failures)
    {
        var dir = Path.Combine(outDir, "review");
        if (Directory.Exists(Ext(dir))) Directory.Delete(Ext(dir), true);
        Directory.CreateDirectory(Ext(dir));
        var format = new VideoFormat(spec.Codec, 640, 360, 30, 1000);
        var before = failures.Count;
        void Check(bool cond, string what) { if (!cond) failures.Add("断续/换文件: " + what); }
        long At(long start, double sec) => start + (long)Math.Round(sec * Clock.Frequency);

        // Sound for the given seconds after the first picture. Packet k holds [k, k + 1) hundredths, a click begins each full second.
        uint Sound(SessionRecorder rec, long start, double from, double to, uint number, Action<double>? video = null)
        {
            for (var k = (int)Math.Round(from * 100); k < (int)Math.Round(to * 100); k++)
            {
                video?.Invoke((k + 1) / 100.0);
                rec.Audio(number++, audio[((k % 100) + 100) % 100], At(start, (k + 1) / 100.0 + (Hash((uint)k + 77) % 1000) / 125000.0));
            }

            return number;
        }

        (double Worst, FileProbe P) Clicks(string file, IReadOnlyList<double> expected, string name)
        {
            var p = ProbeFile(file, fullDecode: true, keepPcm: false);
            Check(p.ReadError == null && p.VideoDecodeError == null && p.AudioDecodeError == null, $"{name} 解码错误 读={p.ReadError} 画={p.VideoDecodeError} 声={p.AudioDecodeError}，{p.AudioPackets} 包");
            Check(p.ClickOnsets.Count == expected.Count, $"{name}: 点击声 {p.ClickOnsets.Count} 次，应为 {expected.Count}: {string.Join(" ", p.ClickOnsets.Select(x => x.ToString("0.000")))}");
            var worst = 0.0;
            foreach (var e in expected) worst = Math.Max(worst, p.ClickOnsets.Count == 0 ? 9999 : p.ClickOnsets.Min(x => Math.Abs(x - e)) * 1000);
            Check(worst <= 20, $"{name}: 声音偏 {worst:0.0} ms");
            Check(p.MaxAudioStepDeviationMs <= 0.001, $"{name}: 声音轨有 {p.MaxAudioStepDeviationMs:0.0} ms 的空洞");
            return (worst, p);
        }

        // Sound from before the first picture, muted for 20 s, then a new session after 5 s whose numbers begin at 1.
        var path = Path.Combine(dir, "gaps.mp4");
        double gapsWorst;
        long gapsSamples;
        using (var rec = new SessionRecorder(path))
        {
            var start = Clock.Now + Clock.FromMs(100);
            var frame = 0;
            void VideoTo(double sec)
            {
                for (; frame / 30.0 <= sec && sec >= 0; frame++) rec.Video(samples[frame % 30].Data, samples[frame % 30].Key, At(start, frame / 30.0), format);
            }

            var number = Sound(rec, start, -0.25, 5, 500, VideoTo);
            VideoTo(25);
            Sound(rec, start, 25, 30, number, VideoTo);
            Sound(rec, start, 35, 40, 1, VideoTo);
            Check(rec.FinishAsync().GetAwaiter().GetResult().Count == 1, "断续声音: 文件数不对");
        }

        var gapsProbe = Clicks(path, [0, 1, 2, 3, 4, 25, 26, 27, 28, 29, 35, 36, 37, 38, 39], "断续声音");
        gapsWorst = gapsProbe.Worst;
        gapsSamples = gapsProbe.P.AudioDecodedSamples;
        Check(gapsSamples >= 40L * 48000 && gapsSamples <= 40L * 48000 + 1024, $"断续声音: 按采样计数 {gapsSamples}，应为 {40L * 48000}（最多多一个收尾帧）");

        // Sound that has already been running for five seconds when the first picture arrives: it is cut at the picture.
        path = Path.Combine(dir, "early.mp4");
        using (var rec = new SessionRecorder(path))
        {
            var start = Clock.Now + Clock.FromMs(100);
            var frame = 0;
            void VideoTo(double sec)
            {
                for (; frame / 30.0 <= sec && sec >= 0; frame++) rec.Video(samples[frame % 30].Data, samples[frame % 30].Key, At(start, frame / 30.0), format);
            }

            Sound(rec, start, -5, 8, 500, VideoTo);
            VideoTo(8);
            Check(rec.FinishAsync().GetAwaiter().GetResult().Count == 1, "预先有声: 文件数不对");
        }

        var earlyProbe = Clicks(path, [0, 1, 2, 3, 4, 5, 6, 7], "预先有声");
        var earlySamples = earlyProbe.P.AudioDecodedSamples;
        Check(earlySamples >= 8L * 48000 && earlySamples <= 8L * 48000 + 1024, $"预先有声: 按采样计数 {earlySamples}，应为 {8L * 48000}（最多多一个收尾帧）");

        // Ten minutes without sound: real AAC frames of silence, counted by samples from the start.
        path = Path.Combine(dir, "ten-min-muted.mp4");
        var clock = Stopwatch.StartNew();
        using (var rec = new SessionRecorder(path))
        {
            var start = Clock.Now + Clock.FromMs(100);
            rec.Video(samples[0].Data, true, start, format);
            var number = Sound(rec, start, 0, 4, 1);
            rec.Video(samples[0].Data, true, At(start, 600), format);
            Sound(rec, start, 600, 608, number);
            Check(rec.FinishAsync().GetAwaiter().GetResult().Count == 1, "十分钟静音: 文件数不对");
        }

        var tenMinMs = clock.ElapsedMilliseconds;
        Check(tenMinMs < 5000, $"十分钟静音用了 {tenMinMs} ms");
        var tenMinProbe = Clicks(path, [0, 1, 2, 3, 600, 601, 602, 603, 604, 605, 606, 607], "十分钟静音");
        var tenMinSamples = tenMinProbe.P.AudioDecodedSamples;
        Check(tenMinSamples == 608L * 48000, $"十分钟静音: 按采样计数 {tenMinSamples}，应为 {608L * 48000}");
        var tenMinWorst = tenMinProbe.Worst;

        // An hour without anything at all: filling it must not keep the writer busy.
        path = Path.Combine(dir, "hour-muted-fragments.mp4");
                using (var rec = new SessionRecorder(path, null, () => SessionRecorder.MinFreeBytes + 100))
        {
            var start = Clock.Now + Clock.FromMs(100);
            rec.Video(samples[0].Data, true, start, format);
            var number = Sound(rec, start, 0, 3, 1);
            rec.Video(samples[0].Data, true, At(start, 3600), format);
            Sound(rec, start, 3600, 3603, number);
            rec.FinishAsync().GetAwaiter().GetResult();
        }

        path = Path.Combine(dir, "hour-muted.mp4");
        clock.Restart();
        using (var rec = new SessionRecorder(path))
        {
            var start = Clock.Now + Clock.FromMs(100);
            rec.Video(samples[0].Data, true, start, format);
            var number = Sound(rec, start, 0, 3, 1);
            rec.Video(samples[0].Data, true, At(start, 3600), format);
            Sound(rec, start, 3600, 3603, number);
            rec.FinishAsync().GetAwaiter().GetResult();
        }

        var hourMs = clock.ElapsedMilliseconds;
        Check(hourMs < 8000, $"一小时静音用了 {hourMs} ms");
        var hourWorst = Clicks(path, [0, 1, 2, 3600, 3601, 3602], "一小时静音").Worst;

        // The network holds sound back for 800 ms and then delivers it at once: nothing may move.
        path = Path.Combine(dir, "stall.mp4");
        using (var rec = new SessionRecorder(path))
        {
            var start = Clock.Now + Clock.FromMs(100);
            rec.Video(samples[0].Data, true, start, format);
            for (var k = 0; k < 800; k++) rec.Audio((uint)(k + 1), audio[k % 100], At(start, k is >= 350 and < 430 ? 4.30 + k / 1e6 : (k + 1) / 100.0));
            rec.FinishAsync().GetAwaiter().GetResult();
        }

        var stallWorst = Clicks(path, [0, 1, 2, 3, 4, 5, 6, 7], "网络停顿").Worst;

        // Another encoder, same codec and size: a second file. The first is being rewritten meanwhile and must not hold it up.
        // Then no space for a copy: the file stays as it is. And a copy left by a crash goes away.
        path = Path.Combine(dir, "encoder.mp4");
        var second = Path.Combine(dir, "encoder (2).mp4");
        var leftover = Path.Combine(dir, "old.mp4.remux.tmp");
        File.WriteAllText(Ext(leftover), "x");
        var parallel = false;
        var remuxPriority = ThreadPriority.Normal;
        var failedMessages = new List<string>();
        {
            // Another encoder for the same codec, as after choosing a monitor on another graphics card.
            List<(byte[] Data, bool Key)> others = [];
            var otherName = "";
            foreach (var other in EncoderSpec.For(gpu.Vendor).Where(x => x.Codec == spec.Codec && x.Name != spec.Name))
            {
                try { others = EncodeSamples(gpu, other, 640, 360, 30, 30); }
                catch (Exception ex) { Console.Error.WriteLine($"record: {other.Name} does not work here: {ex.Message}"); continue; }
                if (others.Count == 30) { otherName = other.Name; break; }
            }

            Console.Error.WriteLine($"record: another encoder: {spec.Name} and {otherName}");
            Check(others.Count == 30 && !RecorderFormat.DecodingKey(spec.Codec, samples[0].Data).AsSpan().SequenceEqual(RecorderFormat.DecodingKey(spec.Codec, others[0].Data)), "没有参数不同的第二个编码器，换编码器没有测到");
            // Only another frame rate: described differently, decoded the same way.
            var faster = EncodeSamples(gpu, spec, 640, 360, 60, 1)[0].Data;
            Check(RecorderFormat.DecodingKey(spec.Codec, samples[0].Data).AsSpan().SequenceEqual(RecorderFormat.DecodingKey(spec.Codec, faster)), "只换帧率也被当成另一个编码器");
            using var hold = new ManualResetEventSlim();
            using var rec = new SessionRecorder(path, null, () =>
            {
                if (Thread.CurrentThread.Name != "Lumio.SessionRecorder")
                {
                    remuxPriority = Thread.CurrentThread.Priority;
                    hold.Wait(8000);
                }

                return long.MaxValue / 4;
            });
            rec.Failed += message => { lock (failedMessages) failedMessages.Add(message); };
            var start = Clock.Now;
            for (var i = 0; i < 30; i++) rec.Video(samples[i].Data, samples[i].Key, At(start, i / 30.0), format);
            // The same parameter sets again (same bytes): this key frame must stay in the first file.
            rec.Video(samples[0].Data, true, At(start, 1.0), format);
            for (var i = 1; i < 10; i++) rec.Video(samples[i].Data, samples[i].Key, At(start, 1 + i / 30.0), format);
            for (var i = 0; i < 30; i++) rec.Video(others[i].Data, others[i].Key, At(start, 2 + i / 30.0), format);
            for (var i = 0; i < 200 && rec.PendingBytes > 0; i++) Thread.Sleep(10);
            parallel = rec.PendingBytes == 0 && rec.Files.Count == 2 && !hold.IsSet;
            Check(parallel, "第一个文件整理时，第二个文件没有继续写");
            Check(remuxPriority == ThreadPriority.BelowNormal, $"整理线程优先级为 {remuxPriority}，应为 BelowNormal");
            hold.Set();
            var files = rec.FinishAsync().GetAwaiter().GetResult();
            Check(files.Count == 2 && files[1] == second, $"换编码器后有 {files.Count} 个文件，应为 2");
            var want = new[] { 40, 30 };
            for (var i = 0; i < files.Count; i++)
            {
                var p = ProbeFile(files[i], fullDecode: true);
                Check(i < want.Length && p.VideoFrames == want[i] && p.VideoDecodeError == null && p.MoovBeforeMdat && !p.HasMoof, $"{Path.GetFileName(files[i])}: {p.VideoFrames} 帧，{p.VideoDecodeError}");
            }
        }

        Check(failedMessages.Count == 0, $"换编码器: 收到了 Failed: {string.Join(" | ", failedMessages)}");
        Check(!File.Exists(Ext(leftover)), "上次没写完的副本还在");

        // The message about a new size comes after the picture: the file takes its size from the picture and is not divided again.
        path = Path.Combine(dir, "late-size.mp4");
        using (var rec = new SessionRecorder(path))
        {
            var start = Clock.Now;
            var wrong = format with { Width = 1280, Height = 720 };
            for (var i = 0; i < 30; i++) rec.Video(samples[i].Data, samples[i].Key, At(start, i / 30.0), i < 5 ? wrong : format);
            Check(rec.FinishAsync().GetAwaiter().GetResult().Count == 1, "迟到的尺寸: 文件被多分了一次");
        }

        var late = ProbeFile(path, fullDecode: true);
        Check(late.Width == 640 && late.Height == 360 && late.VideoFrames == 30, $"迟到的尺寸: {late.Width}x{late.Height}，{late.VideoFrames} 帧");
        foreach (var other in specs.Where(x => x.Codec != spec.Codec).Append(spec))
        {
            // 1080 lines are coded as 1088 and cropped.
            var big = EncodeSamples(gpu, other, 1920, 1080, 30, 1)[0].Data;
            var known = RecorderFormat.TrySize(other.Codec, big, out var w, out var h);
            Check(known && w == 1920 && h == 1080, $"{CodecName(other.Codec)} 的尺寸读成 {w}x{h}");
        }

        // The rate control at work: the same encoder with another bitrate each half second, and a key frame each time.
        foreach (var other in specs)
        {
            var steps = new List<(byte[] Data, bool Key)>();
            using (var encoder = new VideoEncoder(gpu, other, new VideoFormat(other.Codec, 1280, 720, 60, 6000)))
            using (var converter = new PictureConverter(gpu, 1280, 720))
            using (var picture = TestPicture.Create(gpu, 1280, 720, 0))
            {
                for (var i = 0; i < 180; i++)
                {
                    if (i > 0 && i % 30 == 0) encoder.TryRetune(60, 6000 + i * 400);
                    var (luma, chroma) = encoder.NextTarget();
                    using (gpu.Exclusive()) converter.Convert(picture, luma, chroma);
                    encoder.Submit(i % 30 == 0, 0, (data, isKey, _) => steps.Add((data.ToArray(), isKey)));
                }
            }

            path = Path.Combine(dir, "rate-" + CodecName(other.Codec) + ".mp4");
            using var rec = new SessionRecorder(path);
            var start = Clock.Now;
            for (var i = 0; i < steps.Count; i++) rec.Video(steps[i].Data, steps[i].Key, At(start, i / 60.0), new VideoFormat(other.Codec, 1280, 720, 60, 6000));
            var files = rec.FinishAsync().GetAwaiter().GetResult();
            var sets = steps.Where(x => x.Key).Select(x => RecorderFormat.TryBuildExtradata(other.Codec, x.Data, out var d) ? Convert.ToHexString(d) : "").Distinct().Count();
            Console.Error.WriteLine($"record: {CodecName(other.Codec)}: {steps.Count(x => x.Key)} key frames with {sets} different parameter sets, {files.Count} file(s)");
            Check(files.Count == 1, $"调码率后 {CodecName(other.Codec)} 录像被分成 {files.Count} 个文件（参数说明有 {sets} 种）");
            var p = ProbeFile(files[0], fullDecode: true);
            Check(p.VideoFrames == steps.Count && p.VideoDecodeError == null, $"调码率后 {CodecName(other.Codec)}: {p.VideoFrames}/{steps.Count} 帧 {p.VideoDecodeError}");
        }

        // A still picture without sound: nothing arrives for a minute, only the sign that the stream runs.
        path = Path.Combine(dir, "still-silent.mp4");
        using (var rec = new SessionRecorder(path))
        {
            var start = Clock.Now;
            for (var i = 0; i < 30; i++) rec.Video(samples[i].Data, samples[i].Key, At(start, i / 30.0), format);
            for (var i = 2; i <= 60; i++) rec.Alive(At(start, i));
            for (var i = 0; i < 200 && rec.Length.TotalSeconds < 59.9; i++) Thread.Sleep(5);
            Check(Math.Abs(rec.Length.TotalSeconds - 60) < 0.1, $"静止无声: 计时停在 {rec.Length.TotalSeconds:0.0} s");
            rec.FinishAsync().GetAwaiter().GetResult();
        }

        var still = ProbeFile(path, fullDecode: true);
        Check(Math.Abs(still.VideoDurationSec - 60) < 0.1 && still.VideoFrames == 30, $"静止无声: 画面只到 {still.VideoDurationSec:0.0} s");

        // Little space: the copy of the first file waits until the recording is over.
        path = Path.Combine(dir, "little-space.mp4");
        using (var rec = new SessionRecorder(path, null, () => SessionRecorder.MinFreeBytes + (1L << 30)))
        {
            var start = Clock.Now;
            var turned = EncodeSamples(gpu, spec, 360, 640, 30, 30);
            for (var i = 0; i < 30; i++) rec.Video(samples[i].Data, samples[i].Key, At(start, i / 30.0), format);
            for (var i = 0; i < 30; i++) rec.Video(turned[i].Data, turned[i].Key, At(start, 1 + i / 30.0), format with { Width = 360, Height = 640 });
            for (var i = 0; i < 200 && rec.PendingBytes > 0; i++) Thread.Sleep(5);
            Thread.Sleep(300);
            Check(ProbeFile(path, fullDecode: false).HasMoof, "空间不多时，录像还在进行就开始整理前一个文件");
            var files = rec.FinishAsync().GetAwaiter().GetResult();
            Check(files.Count == 2 && files.All(f => !ProbeFile(f, fullDecode: false).HasMoof), "录像结束后没有整理");
        }

        // At start only our own leftovers go, and only when nobody holds them open.
        var leftoverDir = Path.Combine(dir, "leftover");
        Directory.CreateDirectory(Ext(leftoverDir));
        var ownOld = Path.Combine(leftoverDir, "old.mp4.remux.tmp");
        var ownOpen = Path.Combine(leftoverDir, "open.mp4.remux.tmp");
        var otherTmp = Path.Combine(leftoverDir, "keep.remux.tmp");
        var otherNote = Path.Combine(leftoverDir, "notes.txt");
        foreach (var f in new[] { ownOld, ownOpen, otherTmp, otherNote }) File.WriteAllText(Ext(f), "x");
        using (var held = new FileStream(Ext(ownOpen), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using (var rec = new SessionRecorder(Path.Combine(leftoverDir, "new.mp4")))
            {
                rec.Video(samples[0].Data, true, Clock.Now + Clock.FromMs(100), format);
                rec.FinishAsync().GetAwaiter().GetResult();
                for (var i = 0; i < 200 && File.Exists(Ext(ownOld)); i++) Thread.Sleep(10);
                Check(!File.Exists(Ext(ownOld)), "启动时没有清掉上次的副本");
                Check(File.Exists(Ext(otherTmp)) && File.Exists(Ext(otherNote)), "启动时删了别的文件");
                Check(File.Exists(Ext(ownOpen)), "启动时删了别人正打开的副本");
            }
        }
        path = Path.Combine(dir, "no-space.mp4");
        using (var rec = new SessionRecorder(path, null, () => SessionRecorder.MinFreeBytes + 100))
        {
            var start = Clock.Now;
            for (var i = 0; i < 30; i++) rec.Video(samples[i].Data, samples[i].Key, At(start, i / 30.0), format);
            Check(rec.FinishAsync().GetAwaiter().GetResult().Count == 1, "空间不够放副本: 文件数不对");
        }

        var kept = ProbeFile(path, fullDecode: true);
        Check(kept.HasMoof && kept.VideoFrames == 30, "空间不够放副本: 原文件没有保留");
        Check(Directory.GetFiles(Ext(dir), "*.tmp").Length == 0, "留下了临时文件");

        // AV1 sequence headers written by hand: with and without timing information and decoder model, 8 and 10 bit.
        string Av1Check(string label, int profile, int level, int tier, bool timing, bool model, bool highBit, bool twelveBit, bool mono, int chroma, string expected)
        {
            var bits = new BitWriter();
            bits.Write((uint)profile, 3);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(timing ? 1u : 0u, 1);
            if (timing)
            {
                bits.Write(123456, 32);
                bits.Write(1000000, 32);
                bits.Write(0, 1);
                bits.Write(model ? 1u : 0u, 1);
            }

            var bufferDelayLength = 0;
            if (model)
            {
                bits.Write(7, 5);
                bufferDelayLength = 8;
                bits.Write(1, 32);
                bits.Write(3, 5);
                bits.Write(4, 5);
            }

            bits.Write(0, 1);
            bits.Write(0, 5);
            bits.Write(0, 12);
            bits.Write((uint)level, 5);
            if (level > 7) bits.Write((uint)tier, 1);
            if (model)
            {
                bits.Write(1, 1);
                bits.Write(123, bufferDelayLength);
                bits.Write(45, bufferDelayLength);
                bits.Write(0, 1);
            }

            bits.Write(10, 4);
            bits.Write(10, 4);
            bits.Write(1919, 11);
            bits.Write(1079, 11);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(1, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            bits.Write(highBit ? 1u : 0u, 1);
            if (profile == 2 && highBit) bits.Write(twelveBit ? 1u : 0u, 1);
            if (profile != 1) bits.Write(mono ? 1u : 0u, 1);
            bits.Write(0, 1);
            bits.Write(0, 1);
            var subX = true;
            var subY = true;
            if (mono || profile == 0)
            {
                subX = true;
                subY = true;
            }
            else if (profile == 1)
            {
                subX = false;
                subY = false;
            }
            else if (twelveBit)
            {
                subX = true;
                subY = false;
                bits.Write(1, 1);
                bits.Write(0, 1);
            }
            else
            {
                subX = true;
                subY = false;
            }

            if (subX && subY) bits.Write((uint)chroma, 2);
            if (!mono) bits.Write(0, 1);
            bits.Write(0, 1);
            while (true)
            {
                try { bits.ToArray(); break; }
                catch (InvalidOperationException) { bits.Write(0, 1); }
            }

            var payload = bits.ToArray();
            byte[] obu = [0x0A, (byte)payload.Length, .. payload];
            var record = RecorderFormat.TryBuildExtradata(VideoCodec.Av1, obu, out var config) ? config : [];
            var got = record.Length >= 4 ? Convert.ToHexString(record.AsSpan(0, 4)) : "没有";
            var same = record.Length == 4 + obu.Length && record.AsSpan(4).SequenceEqual(obu);
            Check(got == expected && same, $"AV1 {label}: {got}，应为 {expected}，原文{(same ? "一致" : "不一致")}");
            return got;
        }

        var av1Cases = new List<string>();
        av1Cases.Add(Av1Check("无 timing 8 位", 0, 9, 0, false, false, false, false, false, 1, "81090D00"));
        av1Cases.Add(Av1Check("无 timing 10 位", 0, 9, 0, false, false, true, false, false, 2, "81094E00"));
        av1Cases.Add(Av1Check("有 timing 无模型 8 位", 0, 13, 0, true, false, false, false, false, 1, "810D0D00"));
        av1Cases.Add(Av1Check("有 timing 有模型 8 位 高 tier", 0, 15, 1, true, true, false, false, false, 1, "810F8D00"));
        av1Cases.Add(Av1Check("有 timing 有模型 10 位", 0, 9, 0, true, true, true, false, false, 3, "81094F00"));
        av1Cases.Add(Av1Check("profile 2 10 位 4:2:2", 2, 9, 0, true, false, true, false, false, 0, "81494800"));
        av1Cases.Add(Av1Check("profile 2 12 位 4:2:0", 2, 9, 0, false, false, true, true, false, 3, "81496800"));

        return new
        {
            ok = failures.Count == before, gapsWorstMs = Fin(gapsWorst), gapsSamples, earlyWorstMs = Fin(earlyProbe.Worst), earlySamples,
            tenMinMs, tenMinWorstMs = Fin(tenMinWorst), tenMinSamples, hourMs, hourWorstMs = Fin(hourWorst), stallWorstMs = Fin(stallWorst),
            parallel, remuxPriority = remuxPriority.ToString(), av1 = av1Cases[0], av1Cases
        };
    }

    // Switching to another codec must close the current file and continue in "name (2).mp4" at the next key frame.
    private static object CodecRolloverTest(GpuDevice gpu, List<EncoderSpec> specs, VideoCodec codec, List<(byte[] Data, bool Key)> samples, byte[][] audio, string outDir, List<string> failures)
    {
        var other = VideoCodecs.FirstOrDefault(c => c != codec && specs.Any(s => s.Codec == c));
        if (other == codec || !specs.Any(s => s.Codec == other)) return new { skipped = "没有第二种编码器" };
        var otherSpec = specs.First(s => s.Codec == other);
        var dir = Path.Combine(outDir, "rollover");
        Directory.CreateDirectory(Ext(dir));
        var path = Path.Combine(dir, "codec.mp4");
        var second = Path.Combine(dir, "codec (2).mp4");
        foreach (var f in new[] { path, second })
            if (File.Exists(Ext(f))) File.Delete(Ext(f));
        var ok = true;
        void Check(bool cond, string what)
        {
            if (!cond)
            {
                failures.Add("换编码器: " + what);
                ok = false;
            }
        }

        var formatA = new VideoFormat(codec, 640, 360, 30, 1000);
        var formatB = new VideoFormat(other, 640, 360, 30, 1000);
        var period = PeriodTick(30);
        var tenMs = (long)Math.Round(Clock.Frequency * 0.01);
        var baseTick = Clock.Now + Clock.FromMs(100);
        IReadOnlyList<string> files = Array.Empty<string>();
        List<(byte[] Data, bool Key)> otherSamples = new();
        try
        {
            otherSamples = EncodeSamples(gpu, otherSpec, 640, 360, 30, 30);
            Check(otherSamples.Count >= 10 && otherSamples[0].Key && !otherSamples[1].Key, "第二编码器样本不对");
            using var rec = new LumioMediaFactory().CreateRecorder(path)!;
            for (var s = 0; s < 6; s++) rec.Audio((uint)(s + 1), audio[s], baseTick + tenMs + s * tenMs);
            for (var i = 0; i < 6; i++) rec.Video(samples[i].Data, i == 0, baseTick + i * period, formatA);
            var keyTick = baseTick + 6 * period;
            rec.Video(otherSamples[0].Data, true, keyTick, formatB);
            for (var s = 0; s < 6; s++) rec.Audio((uint)(7 + s), audio[s], keyTick + tenMs + s * tenMs);
            for (var i = 1; i < 6; i++) rec.Video(otherSamples[i].Data, false, keyTick + i * period, formatB);
            files = rec.FinishAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Check(false, "录制失败: " + ex.Message);
        }

        Check(files.Count == 2 && files[0] == path && files[1] == second, $"文件数 {files.Count} 或名称不对");
        FileProbe? p1 = null, p2 = null;
        try { if (files.Count == 2 && File.Exists(Ext(files[0]))) p1 = ProbeFile(files[0], fullDecode: true); }
        catch (Exception ex) { Check(false, "第一文件探测失败: " + ex.Message); }
        try { if (files.Count == 2 && File.Exists(Ext(files[1]))) p2 = ProbeFile(files[1], fullDecode: true); }
        catch (Exception ex) { Check(false, "第二文件探测失败: " + ex.Message); }
        Check(p1 != null && p2 != null, "没有可探测的两个文件");
        if (p1 != null)
        {
            Check(p1.VideoCodec == CodecName(codec) && p1.VideoTag == (codec == VideoCodec.H264 ? "avc1" : "hvc1"), $"第一文件编码 {p1.VideoCodec}/{p1.VideoTag}");
            Check(p1.VideoFrames == 6 && p1.KeyPackets == 1 && p1.AudioPackets > 0, $"第一文件帧 {p1.VideoFrames} 关键帧 {p1.KeyPackets} 音频包 {p1.AudioPackets}");
            Check(p1.MoovBeforeMdat && !p1.HasMoof && p1.ReadError == null && p1.VideoDecodeError == null && p1.AudioDecodeError == null, "第一文件结构或解码错误");
        }
        if (p2 != null)
        {
            Check(p2.VideoCodec == CodecName(other) && p2.VideoTag == (other == VideoCodec.H264 ? "avc1" : "hvc1"), $"第二文件编码 {p2.VideoCodec}/{p2.VideoTag}");
            Check(p2.VideoFrames == 6 && p2.KeyPackets == 1 && p2.AudioPackets > 0, $"第二文件帧 {p2.VideoFrames} 关键帧 {p2.KeyPackets} 音频包 {p2.AudioPackets}");
            Check(p2.MoovBeforeMdat && !p2.HasMoof && p2.ReadError == null && p2.VideoDecodeError == null && p2.AudioDecodeError == null, "第二文件结构或解码错误");
        }

        return new
        {
            ok,
            from = CodecName(codec),
            to = CodecName(other),
            files = files.Count,
            names = files.Select(f => Path.GetFileName(f)).ToArray(),
            first = p1 == null ? null : new { codec = p1.VideoCodec, tag = p1.VideoTag, frames = p1.VideoFrames, keys = p1.KeyPackets, audioPackets = p1.AudioPackets, bytes = new FileInfo(Ext(files[0])).Length },
            second = p2 == null ? null : new { codec = p2.VideoCodec, tag = p2.VideoTag, frames = p2.VideoFrames, keys = p2.KeyPackets, audioPackets = p2.AudioPackets, bytes = new FileInfo(Ext(files[1])).Length }
        };
    }

    private static (byte[] Data, bool Key) EncodeKeyPicture(GpuDevice gpu, EncoderSpec spec, int width, int height, int fps, GpuPicture picture, int bitrateKbps = 0)
    {
        var bitrate = bitrateKbps > 0 ? bitrateKbps : VideoSource.AutoBitrate(spec.Codec, width, height, fps);
        var format = new VideoFormat(spec.Codec, width, height, fps, bitrate);
        var got = new List<(byte[] Data, bool Key)>();
        using (var encoder = new VideoEncoder(gpu, spec, format, new EncoderTuning(1)))
        using (var converter = new PictureConverter(gpu, width, height))
        {
            var (luma, chroma) = encoder.NextTarget();
            using (gpu.Exclusive()) converter.Convert(picture, luma, chroma);
            encoder.Submit(true, 0, (data, key, ticks) => got.Add((data.ToArray(), key)));
        }

        if (got.Count == 0 || !got[0].Key) throw new InvalidOperationException("编码器没有给出关键帧");
        return got[0];
    }

    private static string ExpectedTag(VideoCodec codec) => codec switch
    {
        VideoCodec.H264 => "avc1",
        VideoCodec.Hevc => "hvc1",
        _ => "av01"
    };

    // Twenty minutes in accelerated time (ticks are only parameters) with a sound clock that is 600 ppm off, which adds up
    // to the same 0.72 s as an hour at 200 ppm and asks three times as much of the correction. White key frames at
    // 0/5/10/15/20 minutes. An hour does not fit into the time limit with the encoder settings of the product.
    private static object DriftTest(GpuDevice gpu, EncoderSpec spec, VideoCodec codec, string outDir, List<string> failures, string? only = null)
    {
        const int FrameCount = 601;        // every 2 s, 0..1200 s
        const int WhiteEvery = 150;        // 300 s
        const int TotalPackets = 120010;   // 0..1200.1 s content, packet end ticks
        const double FrameStepSec = 2.0;
        var dir = Path.Combine(outDir, "drift");
        Directory.CreateDirectory(Ext(dir));
        var format = new VideoFormat(codec, 640, 360, 10, VideoSource.AutoBitrate(codec, 640, 360, 10));
        byte[] dark, white;
        using (var darkPic = MakeFlat(gpu, 640, 360, 16))
        using (var whitePic = MakeWhite(gpu, 640, 360))
        {
            dark = EncodeKeyPicture(gpu, spec, 640, 360, 10, darkPic, 250).Data;
            white = EncodeKeyPicture(gpu, spec, 640, 360, 10, whitePic, 250).Data;
        }

        // One second of quiet with a click at its start.
        var cycle = EncodeDriftCycle();

        var cases = new (string Name, int Ppm, bool Loss, double JitterMs)[]
        {
            ("plus600", 600, false, 0),
            ("minus600", -600, false, 0),
            ("plus600-loss-jitter", 600, true, 40),
        };
        var rows = new List<object>();
        var allOk = true;
        foreach (var c in cases)
        {
            if (only != null && only != c.Name) continue;
            Console.Error.WriteLine($"record: drift {c.Name} ...");
            var caseFailures = new List<string>();
            void Check(bool ok, string what) { if (!ok) caseFailures.Add(what); }
            var path = Path.Combine(dir, c.Name + ".mp4");
            if (File.Exists(Ext(path))) File.Delete(Ext(path));
            var offsets = new double[5];
            Array.Fill(offsets, double.NaN);
            double feedMs = 0, probeMs = 0, durationMs = 0, audioDurationSec = 0, maxAbs = 0, maxMinuteStep = 0, maxStepDev = 0;
            long bytes = 0;
            long audioBytes = 0;
            double audioKbps = 0;
            int videoFrames = 0, videoPackets = 0, audioPackets = 0, clicks = 0, whites = 0;
            var rising = false;
            var moovFront = false;
            try
            {
                var failed = new List<string>();
                var recorder = new SessionRecorder(path, null, null);
                recorder.Failed += m => { lock (failed) failed.Add(m); };
                try
                {
                    var baseTick = Clock.Now + Clock.FromMs(1000);
                    var freq = Clock.Frequency;
                    var drift = c.Ppm / 1_000_000.0;
                    long FrameTick(int k) => baseTick + (long)Math.Round(k * FrameStepSec * (1.0 + drift) * freq);
                    long AudioTick(int i)
                    {
                        var sec = (i + 1) * 0.01 * (1.0 + drift);
                        var jitter = c.JitterMs > 0 ? Hash((uint)i + 0x5EEDu) / 4294967295.0 * c.JitterMs / 1000.0 : 0;
                        return baseTick + (long)Math.Round((sec + jitter) * freq);
                    }

                    void Pace()
                    {
                        while (recorder.PendingBytes > 4 * 1024 * 1024)
                        {
                            if (recorder.PendingBytes > 16 * 1024 * 1024) Thread.Sleep(1);
                            else Thread.Yield();
                        }
                    }

                    var nextFrame = 0;
                    void SendFramesUntil(long tick)
                    {
                        while (nextFrame < FrameCount && FrameTick(nextFrame) <= tick)
                        {
                            Pace();
                            recorder.Video(nextFrame % WhiteEvery == 0 ? white : dark, true, FrameTick(nextFrame), format);
                            nextFrame++;
                        }
                    }

                    var sw = Stopwatch.StartNew();
                    for (var i = 0; i < TotalPackets; i++)
                    {
                        var at = AudioTick(i);
                        SendFramesUntil(at);
                        if (c.Loss && i > 0 && i % 10 == 5) continue;
                        Pace();
                        recorder.Audio((uint)(i + 1), cycle[i % 100], at);
                        if (i > 0 && i % 60000 == 0)
                            Console.Error.WriteLine($"record: drift {c.Name} packets={i} feed={sw.Elapsed.TotalSeconds:0.0}s");
                    }

                    SendFramesUntil(long.MaxValue);
                    feedMs = sw.Elapsed.TotalMilliseconds;
                    var finish = recorder.FinishAsync();
                    if (!finish.Wait(40_000)) caseFailures.Add("FinishAsync 未在 40 s 内完成");
                    var files = finish.Result;
                    lock (failed) Check(failed.Count == 0, "录制失败: " + string.Join("; ", failed));
                    Check(files.Count == 1 && files[0] == path, $"文件数 {files.Count}，应为 1");
                }
                finally
                {
                    recorder.Dispose();
                }

                var psw = Stopwatch.StartNew();
                var stretch = 1.0 + c.Ppm / 1_000_000.0;
                var p = ProbeDrift(path, 300.0 * stretch);
                probeMs = psw.Elapsed.TotalMilliseconds;
                bytes = p.Bytes;
                audioBytes = p.AudioBytes;
                audioKbps = p.DurationSec > 0 ? Math.Round(p.AudioBytes * 8 / p.DurationSec / 1000.0, 1) : 0;
                videoFrames = p.VideoFrames;
                videoPackets = p.VideoPackets;
                audioPackets = p.AudioPackets;
                durationMs = p.DurationSec * 1000;
                audioDurationSec = p.AudioDurationSec;
                clicks = p.ClickOnsets.Count;
                whites = p.WhiteTimes.Count;
                rising = p.VideoPacketPtsStrict && p.VideoFramePtsStrict && p.AudioPtsStrict;
                moovFront = p.MoovBeforeMdat;
                maxStepDev = p.MaxAudioStepDeviationMs;
                Check(p.Format.Contains("mp4", StringComparison.Ordinal), "容器为 " + p.Format);
                Check(p.MoovBeforeMdat && !p.HasMoof, "不是索引在前面的普通 MP4");
                Check(p.VideoCodec == CodecName(codec) && p.VideoTag == ExpectedTag(codec), $"编码 {p.VideoCodec}/{p.VideoTag}");
                Check(p.Width == 640 && p.Height == 360, $"尺寸 {p.Width}x{p.Height}");
                Check(p.ExtradataOk, "视频 extradata 无效");
                Check(p.VideoPackets == FrameCount && p.KeyPackets == FrameCount, $"视频包 {p.VideoPackets}/{p.KeyPackets}，应为 {FrameCount}");
                Check(p.VideoFrames == FrameCount, $"解码视频帧 {p.VideoFrames}，应为 {FrameCount}");
                Check(whites == 5, $"白画面 {whites} 帧，应为 5 帧");
                // ProbeDrift decodes sound only around the five measured minutes, so it sees the five clicks there.
                Check(clicks == 5, $"点击声 {clicks} 次，应为 5 次");
                // Lost Opus packets become silence, so the AAC stream always spans the full hour.
                var expectedAac = (long)Math.Ceiling(TotalPackets * 480 * stretch / 1024);
                Check(p.AudioPackets >= expectedAac - 2 && p.AudioPackets <= expectedAac + 3, $"AAC 帧 {p.AudioPackets}，应约为 {expectedAac}");
                Check((p.LastAudioPacketPts + 1024) / 48000.0 >= 1199.95 * stretch, $"最后音频包 {p.LastAudioPacketPts}");
                Check(p.VideoDurationSec >= 1199.9 * stretch && p.AudioDurationSec >= 1199.9 * stretch && p.DurationSec >= 1199.9 * stretch, $"时长 文件 {p.DurationSec:0.000}s 视频 {p.VideoDurationSec:0.000}s 音频 {p.AudioDurationSec:0.000}s");
                Check(rising, "时间戳不是严格递增");
                Check(p.VideoDecodeError == null && p.AudioDecodeError == null && p.ReadError == null, $"解码/读取错误 视频={p.VideoDecodeError} 音频={p.AudioDecodeError} 读={p.ReadError}");
                Check(maxStepDev <= 0.001, $"音频帧步长变化 {maxStepDev:0.000} ms");
                for (var m = 0; m < 5; m++)
                {
                    var expected = m * 300.0 * stretch;
                    var whiteAt = p.WhiteTimes.Count > 0 ? p.WhiteTimes.OrderBy(x => Math.Abs(x - expected)).First() : double.NaN;
                    var clickAt = p.ClickOnsets.Count > 0 ? p.ClickOnsets.OrderBy(x => Math.Abs(x - expected)).First() : double.NaN;
                    offsets[m] = (clickAt - whiteAt) * 1000;
                    Check(Math.Abs(clickAt - expected) < 0.5, $"{expected:0}s 的点击声不在");
                    Check(Math.Abs(whiteAt - expected) < 0.01, $"{expected:0}s 的白画面不在");
                    Check(Math.Abs(offsets[m]) <= 20, $"{expected:0}s 点击与白画面差 {offsets[m]:0.0} ms");
                }

                for (var m = 0; m < 5; m++)
                {
                    if (!double.IsFinite(offsets[m])) continue;
                    maxAbs = Math.Max(maxAbs, Math.Abs(offsets[m]));
                    if (m > 0 && double.IsFinite(offsets[m - 1])) maxMinuteStep = Math.Max(maxMinuteStep, Math.Abs(offsets[m] - offsets[m - 1]));
                }

                Check(maxMinuteStep <= 5, $"相邻 5 分钟修正 {maxMinuteStep:0.0} ms，应 <5 ms");
                Check(Math.Abs(offsets[4] - offsets[0]) <= 5, $"首尾修正增长 {Math.Abs(offsets[4] - offsets[0]):0.0} ms");
            }
            catch (Exception ex)
            {
                caseFailures.Add("异常: " + ex.GetType().Name + ": " + ex.Message);
            }

            foreach (var f in caseFailures) failures.Add("漂移 " + c.Name + ": " + f);
            if (caseFailures.Count > 0) allOk = false;
            rows.Add(new
            {
                name = c.Name,
                ppm = c.Ppm,
                lossPercent = c.Loss ? 10 : 0,
                jitterMs = (int)c.JitterMs,
                ok = caseFailures.Count == 0,
                feedMs = Math.Round(feedMs, 1),
                probeMs = Math.Round(probeMs, 1),
                bytes,
                audioBytes,
                videoBytes = bytes - audioBytes,
                audioKbps,
                durationMs = Math.Round(durationMs, 1),
                videoFrames,
                videoPackets,
                audioPackets,
                audioDurationMs = Math.Round(audioDurationSec * 1000, 1),
                clicks,
                whites,
                offsetsMs = offsets.Select(x => Fin(x, -999)).ToArray(),
                maxAbsOffsetMs = Fin(maxAbs),
                maxMinuteStepMs = Fin(maxMinuteStep),
                maxAudioStepDeviationMs = Fin(maxStepDev, 0),
                rising,
                moovBeforeMdat = moovFront,
                failures = caseFailures
            });
        }

        return new { ok = allOk, cases = rows };
    }

    // A last picture with no following picture for 30 s, and a still screen with sound for 10 minutes.
    private static object TailTest(EncoderSpec spec, VideoCodec codec, List<(byte[] Data, bool Key)> samples, byte[][] audio, string outDir, List<string> failures)
    {
        var dir = Path.Combine(outDir, "tail");
        Directory.CreateDirectory(Ext(dir));
        var longAudio = EncodeAudioPackets(31, out _);

        object RunTail(string name)
        {
            var local = new List<string>();
            void Check(bool ok, string what) { if (!ok) local.Add(what); }
            var path = Path.Combine(dir, name + ".mp4");
            if (File.Exists(Ext(path))) File.Delete(Ext(path));
            var format = new VideoFormat(codec, 640, 360, 30, VideoSource.AutoBitrate(codec, 640, 360, 30));
            var failed = new List<string>();
            var baseTick = Clock.Now + Clock.FromMs(1000);
            var freq = Clock.Frequency;
            var period = (long)Math.Round(freq / 30.0);
            var recorder = new SessionRecorder(path, null, null);
            recorder.Failed += m => { lock (failed) failed.Add(m); };
            try
            {
                void Pace()
                {
                    while (recorder.PendingBytes > 4 * 1024 * 1024)
                    {
                        if (recorder.PendingBytes > 16 * 1024 * 1024) Thread.Sleep(1);
                        else Thread.Yield();
                    }
                }

                var nextFrame = 0;
                const int FrameCount = 3;
                for (var i = 0; i < longAudio.Length; i++)
                {
                    var at = baseTick + (long)Math.Round((i + 1) * 0.01 * freq);
                    while (nextFrame < FrameCount && baseTick + nextFrame * period <= at)
                    {
                        Pace();
                        var s = samples[nextFrame];
                        recorder.Video(s.Data, s.Key, baseTick + nextFrame * period, format);
                        nextFrame++;
                    }

                    Pace();
                    recorder.Audio((uint)(i + 1), longAudio[i], at);
                }

                var finish = recorder.FinishAsync();
                Check(finish.Wait(30_000), "FinishAsync 未在 30 s 内完成");
                var files = finish.Result;
                lock (failed) Check(failed.Count == 0, "录制失败: " + string.Join("; ", failed));
                Check(files.Count == 1 && files[0] == path, $"文件数 {files.Count}");
            }
            finally
            {
                recorder.Dispose();
            }

            var p = ProbeFile(path, fullDecode: true, keepPcm: false);
            Check(p.Format.Contains("mp4", StringComparison.Ordinal), "容器为 " + p.Format);
            Check(p.MoovBeforeMdat && !p.HasMoof, "不是索引在前面的普通 MP4");
            Check(p.VideoFrames == 3 && p.VideoPackets == 3, $"视频帧/包 {p.VideoFrames}/{p.VideoPackets}，应为 3");
            Check(p.AudioDecodedSeconds >= 30.95 && p.AudioDecodedSeconds <= 31.1, $"解码音频 {p.AudioDecodedSeconds:0.000}s");
            Check(p.VideoDurationSec >= 30.95, $"视频轨时长 {p.VideoDurationSec:0.000}s，最后一帧应持续到 31 s");
            Check(p.DurationSec >= 30.95, $"文件时长 {p.DurationSec:0.000}s");
            Check(p.AudioDurationSec >= 30.95, $"音频轨时长 {p.AudioDurationSec:0.000}s");
            Check(p.VideoDurationSec >= p.DurationSec - 0.05, $"视频轨 {p.VideoDurationSec:0.000}s 未到文件结尾 {p.DurationSec:0.000}s");
            Check(p.ClickOnsets.Count >= 29, $"点击声 {p.ClickOnsets.Count} 次");
            Check(p.VideoPacketPtsStrict && p.VideoFramePtsStrict && p.AudioPtsStrict && p.AudioFramePtsStrict, "时间戳不是严格递增");
            Check(p.VideoDecodeError == null && p.AudioDecodeError == null && p.ReadError == null, $"解码/读取错误 视频={p.VideoDecodeError} 音频={p.AudioDecodeError} 读={p.ReadError}");
            var lastFrameSec = p.LastVideoFramePts / 90000.0;
            Check(lastFrameSec < 0.2, $"最后一帧在 {lastFrameSec:0.000}s，应在前 0.2 s 内");
            foreach (var f in local) failures.Add("尾帧 " + name + ": " + f);
            return new
            {
                ok = local.Count == 0,
                videoFrames = p.VideoFrames,
                videoPackets = p.VideoPackets,
                lastFrameMs = Math.Round(lastFrameSec * 1000, 1),
                videoDurationMs = Math.Round(p.VideoDurationSec * 1000, 1),
                audioDurationMs = Math.Round(p.AudioDurationSec * 1000, 1),
                durationMs = Math.Round(p.DurationSec * 1000, 1),
                audioDecodedMs = Math.Round(p.AudioDecodedSeconds * 1000, 1),
                clicks = p.ClickOnsets.Count,
                moovBeforeMdat = p.MoovBeforeMdat,
                hasMoof = p.HasMoof,
                failures = local
            };
        }

        object RunStill()
        {
            var local = new List<string>();
            void Check(bool ok, string what) { if (!ok) local.Add(what); }
            var path = Path.Combine(dir, "still-10min.mp4");
            if (File.Exists(Ext(path))) File.Delete(Ext(path));
            var format = new VideoFormat(codec, 640, 360, 30, VideoSource.AutoBitrate(codec, 640, 360, 30));
            var failed = new List<string>();
            var baseTick = Clock.Now + Clock.FromMs(1000);
            var freq = Clock.Frequency;
            var recorder = new SessionRecorder(path, null, null);
            recorder.Failed += m => { lock (failed) failed.Add(m); };
            try
            {
                void Pace()
                {
                    while (recorder.PendingBytes > 4 * 1024 * 1024)
                    {
                        if (recorder.PendingBytes > 16 * 1024 * 1024) Thread.Sleep(1);
                        else Thread.Yield();
                    }
                }

                recorder.Video(samples[0].Data, samples[0].Key, baseTick, format);
                const int Packets = 60000;
                for (var i = 0; i < Packets; i++)
                {
                    Pace();
                    var at = baseTick + (long)Math.Round((i + 1) * 0.01 * freq);
                    recorder.Audio((uint)(i + 1), audio[i % 100], at);
                }

                var finish = recorder.FinishAsync();
                Check(finish.Wait(40_000), "FinishAsync 未在 40 s 内完成");
                var files = finish.Result;
                lock (failed) Check(failed.Count == 0, "录制失败: " + string.Join("; ", failed));
                Check(files.Count == 1 && files[0] == path, $"文件数 {files.Count}");
            }
            finally
            {
                recorder.Dispose();
            }

            var p = ProbeFile(path, fullDecode: true, keepPcm: false);
            Check(p.Format.Contains("mp4", StringComparison.Ordinal), "容器为 " + p.Format);
            Check(p.MoovBeforeMdat && !p.HasMoof, "不是索引在前面的普通 MP4");
            Check(p.VideoFrames == 1 && p.VideoPackets == 1, $"视频帧/包 {p.VideoFrames}/{p.VideoPackets}，应为 1");
            Check(p.AudioDecodedSeconds >= 599.95 && p.AudioDecodedSeconds <= 600.15, $"解码音频 {p.AudioDecodedSeconds:0.000}s");
            Check(p.VideoDurationSec >= 599.9, $"视频轨时长 {p.VideoDurationSec:0.000}s，静画面应持续 600 s");
            Check(p.DurationSec >= 599.9, $"文件时长 {p.DurationSec:0.000}s");
            Check(p.AudioDurationSec >= 599.9, $"音频轨时长 {p.AudioDurationSec:0.000}s");
            Check(p.VideoDurationSec >= p.DurationSec - 0.05, $"视频轨 {p.VideoDurationSec:0.000}s 未到文件结尾 {p.DurationSec:0.000}s");
            Check(p.ClickOnsets.Count >= 598 && p.ClickOnsets.Count <= 602, $"点击声 {p.ClickOnsets.Count} 次，应约 600 次");
            Check(p.VideoPacketPtsStrict && p.VideoFramePtsStrict && p.AudioPtsStrict && p.AudioFramePtsStrict, "时间戳不是严格递增");
            Check(p.VideoDecodeError == null && p.AudioDecodeError == null && p.ReadError == null, $"解码/读取错误 视频={p.VideoDecodeError} 音频={p.AudioDecodeError} 读={p.ReadError}");
            foreach (var f in local) failures.Add("静止 10 分钟: " + f);
            return new
            {
                ok = local.Count == 0,
                bytes = p.Bytes,
                videoFrames = p.VideoFrames,
                videoPackets = p.VideoPackets,
                videoDurationMs = Math.Round(p.VideoDurationSec * 1000, 1),
                audioDurationMs = Math.Round(p.AudioDurationSec * 1000, 1),
                audioDecodedMs = Math.Round(p.AudioDecodedSeconds * 1000, 1),
                durationMs = Math.Round(p.DurationSec * 1000, 1),
                clicks = p.ClickOnsets.Count,
                moovBeforeMdat = p.MoovBeforeMdat,
                hasMoof = p.HasMoof,
                failures = local
            };
        }

        return new { tail30s = RunTail("tail-30s"), still10min = RunStill() };
    }

    private sealed class BlockingStream : Stream
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private long _written;
        public long Written => Interlocked.Read(ref _written);
        public void Release() => _gate.Set();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Interlocked.Read(ref _written);
        public override long Position { get => Interlocked.Read(ref _written); set => throw new NotSupportedException(); }
        public override void Flush() => _gate.Wait();
        public override Task FlushAsync(CancellationToken cancellationToken) { _gate.Wait(); return Task.CompletedTask; }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { _gate.Wait(); Interlocked.Add(ref _written, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { _gate.Wait(); Interlocked.Add(ref _written, buffer.Length); }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _gate.Set();
            base.Dispose(disposing);
        }
    }

    private static object SlowDiskTest(EncoderSpec spec, VideoCodec codec, List<(byte[] Data, bool Key)> samples, string outDir, List<string> failures)
    {
        var dir = Path.Combine(outDir, "slow");
        Directory.CreateDirectory(Ext(dir));
        var path = Path.Combine(dir, "slow.mp4");
        if (File.Exists(Ext(path))) File.Delete(Ext(path));
        var format = new VideoFormat(codec, 1920, 1080, 60, 8000);
        var block = new BlockingStream();
        using var recorder = new SessionRecorder(path, _ => block);
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.Failed += m => failed.TrySetResult(m);
        var payload = RepeatTo(samples[1].Data, 200 * 1024);
        var key = samples[0].Data;
        var baseTick = Clock.Now;
        var period = (long)Math.Round(Clock.Frequency / 60.0);
        var calls = new List<double>();
        var sw = new Stopwatch();
        var stopAt = 0;
        recorder.Video(key, samples[0].Key, baseTick, format);
        var start = Clock.Now;
        // Push frames until the byte bound is hit; every call is timed.
        for (var i = 1; i <= 360; i++)
        {
            sw.Restart();
            recorder.Video(payload, false, baseTick + i * period, format);
            sw.Stop();
            calls.Add(sw.Elapsed.TotalMilliseconds);
            if (failed.Task.IsCompleted && stopAt == 0)
            {
                stopAt = i;
                // Keep calling briefly: after the failure the caller must still return immediately.
                for (var j = 0; j < 10; j++)
                {
                    sw.Restart();
                    recorder.Video(payload, false, baseTick + (i + j + 1) * period, format);
                    sw.Stop();
                    calls.Add(sw.Elapsed.TotalMilliseconds);
                }

                break;
            }
        }

        var got = failed.Task.Wait(4000);
        var reason = got ? failed.Task.Result : null;
        // The key frame was already taken by the writer (it is blocked writing the header), so the queue holds the payload frames only.
        var queuedMb = recorder.PeakQueuedBytes / (1024.0 * 1024.0);
        var acceptedMb = (key.Length + (stopAt > 0 ? (stopAt - 1) * payload.Length : 0)) / (1024.0 * 1024.0);
        var elapsedToFailureMs = Clock.Ms(Clock.Now - start);
        block.Release();
        var finish = recorder.FinishAsync();
        var done = finish.Wait(5000);
        var files = done ? finish.Result : Array.Empty<string>();
        recorder.Dispose();

        void Check(bool ok, string what)
        {
            if (!ok) failures.Add("慢磁盘: " + what);
        }

        var maxMs = calls.Count > 0 ? calls.Max() : 0;
        var medianMs = calls.Count > 0 ? calls.OrderBy(x => x).ElementAt(calls.Count / 2) : 0;
        Check(got, "阻塞的磁盘没有触发 Failed");
        Check(reason == "磁盘写入太慢，录像已停止", $"Failed 原因为 {reason ?? "(无)"}");
        // 64 MB within 25 ms make the garbage collector run once in between, about 2 ms. Half a picture at 60 Hz is the limit
        // for a single call; nearly all of them must be far below.
        var p95Ms = calls.Count > 0 ? calls.OrderBy(x => x).ElementAt(calls.Count * 95 / 100) : 0;
        Check(calls.Count > 0 && maxMs <= 8.0 && p95Ms <= 0.5, $"调用方等待最久 {maxMs:0.00} ms（应 ≤ 8 ms），95% 在 {p95Ms:0.00} ms 内（应 ≤ 0.5 ms）");
        Check(done, "FinishAsync 未完成");
        Check(files.Count == 0, $"File.Exists={File.Exists(Ext(path))}，应删除未写成的文件");
        Check(!File.Exists(Ext(path)), "失败的文件仍在磁盘上");
        Check(queuedMb <= 64.0 + 0.001, $"排队 {queuedMb:0.000} MB 超过 64 MB");
        return new
        {
            reason,
            calls = calls.Count,
            medianCallMs = Math.Round(medianMs, 4),
            maxCallMs = Math.Round(maxMs, 4),
            queuedMb = Math.Round(queuedMb, 1),
            acceptedMb = Math.Round(acceptedMb, 1),
            bytesReachedQueueAt = (stopAt - 1),
            elapsedToFailureMs = Math.Round(elapsedToFailureMs, 1),
            files = files.Count,
            deleted = !File.Exists(Ext(path))
        };
    }

    private static object LowDiskTest(EncoderSpec spec, VideoCodec codec, List<(byte[] Data, bool Key)> samples, string outDir, List<string> failures)
    {
        var dir = Path.Combine(outDir, "lowdisk");
        Directory.CreateDirectory(Ext(dir));
        var path = Path.Combine(dir, "lowdisk.mp4");
        if (File.Exists(Ext(path))) File.Delete(Ext(path));
        var format = new VideoFormat(codec, 1920, 1080, 60, 8000);
        using var recorder = new SessionRecorder(path, null, () => 100L * 1024 * 1024);
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        recorder.Failed += m => failed.TrySetResult(m);
        var baseTick = Clock.Now;
        recorder.Video(samples[0].Data, samples[0].Key, baseTick, format);
        recorder.Video(samples[1].Data, false, baseTick + PeriodTick(60), format);
        var got = failed.Task.Wait(4000);
        var reason = got ? failed.Task.Result : null;
        var finish = recorder.FinishAsync();
        var done = finish.Wait(4000);
        var files = done ? finish.Result : Array.Empty<string>();
        recorder.Dispose();
        var exists = File.Exists(Ext(path));
        var ok = got && reason == "磁盘空间不足，录像已停止" && done && files.Count == 0 && !exists;
        if (!got) failures.Add("低磁盘空间: 没有触发 Failed");
        else if (reason != "磁盘空间不足，录像已停止") failures.Add("低磁盘空间: Failed 原因为 " + reason);
        if (!done) failures.Add("低磁盘空间: FinishAsync 未完成");
        if (files.Count != 0) failures.Add($"低磁盘空间: 返回了 {files.Count} 个文件");
        if (exists) failures.Add("低磁盘空间: 文件仍在磁盘上");
        return new { ok, reason, files = files.Count, exists, freeBytes = 100L * 1024 * 1024, threshold = 500L * 1024 * 1024 };
    }

    // ---------------------------------------------------------------- Video() timing with 200 KB frames

    private static object VideoQueueTest(EncoderSpec spec, VideoCodec codec, List<(byte[] Data, bool Key)> samples, string outDir, List<string> failures)
    {
        var dir = Path.Combine(outDir, "queue");
        Directory.CreateDirectory(Ext(dir));
        var path = Path.Combine(dir, "timing.mp4");
        if (File.Exists(Ext(path))) File.Delete(Ext(path));
        var format = new VideoFormat(codec, 1920, 1080, 60, 8000);
        var payload = RepeatTo(samples[1].Data, 200 * 1024);
        var timer = new Samples();
        var calls = new List<double>();
        var baseTick = Clock.Now;
        var period = PeriodTick(60);
        long bytesBefore = 0;
        using (var recorder = new SessionRecorder(path))
        {
            var failed = new List<string>();
            recorder.Failed += m => { lock (failed) failed.Add(m); };
            recorder.Video(samples[0].Data, samples[0].Key, baseTick, format);
            for (var i = 1; i <= 60; i++)
            {
                var t0 = Clock.Now;
                recorder.Video(payload, false, baseTick + i * period, format);
                var dt = Clock.Now - t0;
                timer.AddTicks(dt);
                calls.Add(Clock.Ms(dt));
            }

            var finish = recorder.FinishAsync();
            var done = finish.Wait(20_000);
            var files = done ? finish.Result : Array.Empty<string>();
            var failedHere = false;
            lock (failed) failedHere = failed.Count > 0;
            if (!done) failures.Add("Video() 计时: FinishAsync 未完成");
            if (failedHere) failures.Add("Video() 计时: 录制失败");
            if (files.Count != 1) failures.Add($"Video() 计时: 文件数 {files.Count}");
            bytesBefore = recorder.Bytes;
        }

        var result = new
        {
            frameBytes = payload.Length,
            calls = timer.Count,
            medianMs = Math.Round(timer.Percentile(0.5), 4),
            p95Ms = Math.Round(timer.Percentile(0.95), 4),
            maxMs = calls.Count > 0 ? Math.Round(calls.Max(), 4) : 0,
            meanMs = calls.Count > 0 ? Math.Round(calls.Average(), 4) : 0,
            bytesWritten = bytesBefore,
            fileBytes = File.Exists(Ext(path)) ? new FileInfo(Ext(path)).Length : 0
        };
        try { File.Delete(Ext(path)); } catch { }
        try { if (Directory.Exists(Ext(dir)) && Directory.GetFiles(Ext(dir)).Length == 0) Directory.Delete(Ext(dir)); } catch { }
        return result;
    }

    // ---------------------------------------------------------------- 100 starts and stops

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessHandleCount(IntPtr process, out uint count);

    private static uint HandleCount()
    {
        return GetProcessHandleCount(Process.GetCurrentProcess().Handle, out var count) ? count : 0;
    }

    private static object LoopTest(GpuDevice gpu, EncoderSpec spec, VideoCodec codec, List<(byte[] Data, bool Key)> samples, byte[][] audio, string outDir, List<string> failures)
    {
        var dir = Path.Combine(outDir, "loop");
        Directory.CreateDirectory(Ext(dir));
        var rounds = 100;
        var format = new VideoFormat(codec, 640, 360, 30, 1000);
        var baseTick = Clock.Now;
        var period = (long)Math.Round(Clock.Frequency / 30.0);
        var tenMs = (long)Math.Round(Clock.Frequency * 0.01);
        var bad = 0;
        string? firstBad = null;
        // Warm up (loads libavformat, JIT, pools).
        for (var i = 0; i < 3; i++) RunOne();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var handles0 = HandleCount();
        var private0 = Process.GetCurrentProcess().PrivateMemorySize64;
        var managed0 = GC.GetTotalMemory(true);
        for (var i = 0; i < rounds; i++)
        {
            var reason = RunOne();
            if (reason != null)
            {
                bad++;
                firstBad ??= reason;
            }
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var handles1 = HandleCount();
        var private1 = Process.GetCurrentProcess().PrivateMemorySize64;
        var managed1 = GC.GetTotalMemory(true);

        try
        {
            foreach (var f in Directory.GetFiles(Ext(dir))) File.Delete(f);
            Directory.Delete(Ext(dir));
        }
        catch (Exception ex)
        {
            MediaLog.Warn("record bench: cannot clean loop files", ex);
        }

        var handleGrowth = (long)handles1 - handles0;
        var managedGrowth = (managed1 - managed0) / (1024.0 * 1024.0);
        var privateGrowth = (private1 - private0) / (1024.0 * 1024.0);
        if (bad > 0) failures.Add($"反复启停: {bad}/{rounds} 次出错: {firstBad}");
        if (handleGrowth > 8) failures.Add($"反复启停: 句柄增长 {handleGrowth}");
        if (managedGrowth > 12) failures.Add($"反复启停: 托管内存增长 {managedGrowth:0.0} MB");
        if (privateGrowth > 80) failures.Add($"反复启停: 私有内存增长 {privateGrowth:0.0} MB");

        return new
        {
            rounds,
            bad,
            handlesBefore = handles0,
            handlesAfter = handles1,
            handlesGrowth = handleGrowth,
            managedGrowthMb = Math.Round(managedGrowth, 2),
            privateGrowthMb = Math.Round(privateGrowth, 2)
        };

        string? RunOne()
        {
            var path = Path.Combine(dir, $"loop-{Guid.NewGuid():N}.mp4");
            try
            {
                var recorder = new LumioMediaFactory().CreateRecorder(path)!;
                var failed = new List<string>();
                recorder.Failed += m => { lock (failed) failed.Add(m); };
                var t0 = Clock.Now;
                recorder.Video(samples[0].Data, true, t0, format);
                recorder.Video(samples[1].Data, false, t0 + period, format);
                recorder.Video(samples[2].Data, false, t0 + 2 * period, format);
                recorder.Audio(1, audio[0], t0);
                recorder.Audio(2, audio[1], t0 + tenMs);
                recorder.Audio(3, audio[2], t0 + 2 * tenMs);
                var finish = recorder.FinishAsync();
                if (!finish.Wait(8000)) return "FinishAsync timeout";
                var files = finish.Result;
                recorder.Dispose();
                lock (failed)
                {
                    if (failed.Count > 0) return "Failed: " + string.Join(";", failed);
                }

                if (files.Count != 1) return $"files {files.Count}";
                if (!File.Exists(Ext(files[0]))) return "missing file";
                var len = new FileInfo(Ext(files[0])).Length;
                if (len < 1000) return "too small: " + len;
                return null;
            }
            catch (Exception ex)
            {
                return ex.GetType().Name + ": " + ex.Message;
            }
        }
    }

    // ---------------------------------------------------------------- process killed mid recording

    private static object RunChild(Options o)
    {
        var file = o.Text("child", "");
        var codec = o.Codec;
        using var gpu = GpuDevice.ForViewer();
        var spec = EncoderCatalog.For(gpu).First(s => s.Codec == codec);
        var w = o.Int("width", 1920);
        var h = o.Int("height", 1080);
        var format = new VideoFormat(codec, w, h, 60, VideoSource.AutoBitrate(codec, w, h, 60));
        var recorder = new LumioMediaFactory().CreateRecorder(file)!;
        var white = MakeWhite(gpu, w, h);
        var pics = new[] { TestPicture.Create(gpu, w, h, 0), TestPicture.Create(gpu, w, h, 1), TestPicture.Create(gpu, w, h, 2) };
        using var encoder = new VideoEncoder(gpu, spec, format, new EncoderTuning(1));
        using var converter = new PictureConverter(gpu, w, h);
        var baseTick = Clock.Now + Clock.FromMs(300);
        // Record until the parent kills this process. Every second a white key frame; fragments are flushed several times per second.
        for (var k = 0; k < 60 * 120; k++)
        {
            var target = baseTick + (long)Math.Round(k * 1000.0 / 60 * Clock.Frequency / 1000);
            WaitUntil(target);
            var whiteFrame = k % 60 == 0;
            var picture = whiteFrame ? white : pics[k % 3];
            var (luma, chroma) = encoder.NextTarget();
            using (gpu.Exclusive()) converter.Convert(picture, luma, chroma);
            encoder.Submit(whiteFrame, k, (data, isKey, ticks) => recorder.Video(data, isKey, Clock.Now, format));
        }

        // Keep the recording alive without finishing, as the viewer would.
        Thread.Sleep(60_000);
        return new { ok = true };
    }

    private static object KillTest(EncoderSpec spec, VideoCodec codec, string outDir, List<string> failures)
    {
        var dir = Path.Combine(outDir, "kill");
        Directory.CreateDirectory(Ext(dir));
        var path = Path.Combine(dir, "killed.mp4");
        if (File.Exists(Ext(path))) File.Delete(Ext(path));
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("no process path");
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        var args = new List<string>();
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            args.Add(typeof(RecordCommand).Assembly.Location);
        }

        args.AddRange(["record", "--child", path, "--codec", CodecName(codec)]);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var child = Process.Start(psi) ?? throw new InvalidOperationException("cannot start child");
        child.OutputDataReceived += (_, _) => { };
        child.ErrorDataReceived += (_, _) => { };
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        var sw = Stopwatch.StartNew();
        long sizeAtKill = 0;
        var sawData = false;
        try
        {
            // Wait until fragments have been flushed, then kill without any chance to finish.
            while (sw.ElapsedMilliseconds < 12_000)
            {
                if (child.HasExited) break;
                if (File.Exists(Ext(path)))
                {
                    try
                    {
                        var len = new FileInfo(Ext(path)).Length;
                        if (len > 256 * 1024)
                        {
                            sawData = true;
                            if (sizeAtKill == 0) _ = len;
                            if (sw.ElapsedMilliseconds >= 3200) break;
                        }
                    }
                    catch (IOException)
                    {
                    }
                }

                Thread.Sleep(50);
            }

            if (!child.HasExited)
            {
                if (sizeAtKill == 0 && File.Exists(Ext(path)))
                {
                    try { sizeAtKill = new FileInfo(Ext(path)).Length; } catch { }
                }

                child.Kill(entireProcessTree: true);
                child.WaitForExit(5000);
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); } catch { }
            }
        }

        var elapsedMs = sw.ElapsedMilliseconds;
        var exists = File.Exists(Ext(path));
        FileProbe? p = null;
        var bad = new List<string>();
        if (!exists || new FileInfo(Ext(path)).Length < 4096)
        {
            failures.Add("强杀进程: 没有留下文件");
            return new { ok = false, sawData, elapsedMs, exited = child.HasExited };
        }

        try
        {
            p = ProbeFile(path, fullDecode: true);
            if (p.VideoFrames < 20) bad.Add($"只解出 {p.VideoFrames} 帧");
            if (p.VideoDecodeError != null) bad.Add("解码错: " + p.VideoDecodeError);
            if (p.ReadError != null) bad.Add("读包错: " + p.ReadError);
            if (p.VideoCodec != CodecName(codec)) bad.Add("编码 " + p.VideoCodec);
            if (!p.HasMoof) bad.Add("不是分片文件");
            if (p.DurationSec < 1.0) bad.Add($"时长太短 {p.DurationSec * 1000:0} ms");
            if (p.VideoPackets != p.VideoFrames) bad.Add($"包 {p.VideoPackets} 帧 {p.VideoFrames}");
        }
        catch (Exception ex)
        {
            bad.Add(ex.Message);
        }

        foreach (var b in bad) failures.Add("强杀进程: " + b);
        return new
        {
            ok = bad.Count == 0,
            sawData,
            killedAfterMs = elapsedMs,
            bytes = exists ? new FileInfo(Ext(path)).Length : 0,
            format = p?.Format ?? "",
            videoFrames = p?.VideoFrames ?? 0,
            durationMs = Math.Round((p?.DurationSec ?? 0) * 1000, 1),
            hasMoof = p?.HasMoof ?? false,
            decodeError = p?.VideoDecodeError ?? p?.Error ?? "",
            readError = p?.ReadError ?? ""
        };
    }

    // ---------------------------------------------------------------- libavformat probe

    private sealed class FileProbe
    {
        public string Path = "";
        public string Format = "";
        public string TopLevel = "";
        public string? Error, ReadError, VideoDecodeError, AudioDecodeError;
        public long Bytes;
        public bool MoovBeforeMdat, HasMoof;
        public string VideoCodec = "", VideoTag = "", AudioCodec = "", AudioTag = "";
        public int Width, Height, VideoPackets, KeyPackets, VideoFrames, FrameSizeMismatch;
        public int AudioPackets, AudioFrames, AudioRate, AudioChannels, AudioProfile, AudioSkip, AudioInitialPadding, AudioExtradataSize;
        public long AudioDecodedSamples;
        public long _prevDecodedVideoPts = long.MinValue;
        public bool VideoPacketPtsStrict = true, VideoFramePtsStrict = true, AudioPtsStrict = true, AudioFramePtsStrict = true;
        public bool ExtradataOk, AudioExtradataOk;
        public int ExtradataSize;
        public long FirstVideoPacketPts = long.MinValue, LastVideoPacketPts = long.MinValue, FirstVideoFramePts = long.MinValue, LastVideoFramePts = long.MinValue;
        public long FirstAudioPacketPts = long.MinValue, LastAudioPacketPts = long.MinValue, FirstAudioFramePts = long.MinValue, LastAudioFramePts = long.MinValue;
        public List<long> FirstAudioPacketPtsList = new();
        public long FirstLoudSample = -1;
        public List<long> FirstAudioFramePtsList = new();
        public double DurationSec, VideoDurationSec, AudioDurationSec, FirstVideoPacketTime, FirstAudioPacketTime, FirstAudioFrameTime, FirstVideoFrameTime;
        public double AudioTimeOfSampleZero, AudioEditOffset, AudioDecodedSeconds, AudioMeasuredKbps, MaxAudioFrameJumpMs;
        public long AudioBytes;
        public double LastVideoMean;
        public int VideoFramesWithoutPts, AudioFramesWithoutPts;
        public int AudioFrameFormat = -1;
        public List<double> WhiteTimes = new();
        public List<float> Pcm = new();
        public bool KeepPcm = true;
        public List<double> ClickOnsets = new();
        public double LastLoudOnsetSec = double.NegativeInfinity;
        public double MaxAudioStepDeviationMs;
    }

    private static string Err(int code) => $"{code} ({Ffmpeg.Text(code)})";

    private static string FourCC(uint tag)
    {
        Span<char> c = stackalloc char[4];
        c[3] = (char)((tag >> 24) & 0xFF);
        c[2] = (char)((tag >> 16) & 0xFF);
        c[1] = (char)((tag >> 8) & 0xFF);
        c[0] = (char)(tag & 0xFF);
        return new string(c).TrimEnd('\0');
    }

    private static void BoxOrder(FileProbe p)
    {
        var names = new List<string>();
        using var fs = new FileStream(Ext(p.Path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Write | FileShare.Delete);
        var header = new byte[16];
        long pos = 0;
        var index = 0;
        var moov = -1;
        var mdat = -1;
        while (pos + 8 <= fs.Length)
        {
            fs.Position = pos;
            if (fs.Read(header, 0, 8) < 8) break;
            long size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            var type = Encoding.ASCII.GetString(header, 4, 4);
            if (size == 1)
            {
                if (fs.Read(header, 8, 8) < 8) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8, 8));
            }
            else if (size == 0)
            {
                size = fs.Length - pos;
            }

            if (size < 8) break;
            if (names.Count < 12) names.Add(type);
            if (type == "moov" && moov < 0) moov = index;
            if (type == "mdat" && mdat < 0) mdat = index;
            if (type == "moof") p.HasMoof = true;
            index++;
            pos += size;
        }

        p.TopLevel = string.Join(",", names) + (index > names.Count ? ",…(" + index + " boxes)" : "");
        p.MoovBeforeMdat = moov >= 0 && mdat >= 0 && moov < mdat;
    }

    private static bool LooksLikeExtradata(VideoCodec codec, byte* data, int size)
    {
        if (data == null || size < 4) return false;
        var span = new ReadOnlySpan<byte>(data, size);
        if (codec == VideoCodec.H264)
        {
            if (size < 8 || span[0] != 1) return false;
            var n = span[5] & 0x1F;
            var p = 6;
            var sps = false;
            var pps = false;
            for (var i = 0; i < n && p + 2 <= size; i++)
            {
                var len = (span[p] << 8) | span[p + 1];
                p += 2 + len;
                sps = true;
            }

            if (p >= size) return false;
            var np = span[p++];
            for (var i = 0; i < np && p + 2 <= size; i++)
            {
                var len = (span[p] << 8) | span[p + 1];
                p += 2 + len;
                pps = true;
            }

            return sps && pps && p <= size;
        }

        if (codec == VideoCodec.Hevc)
        {
            if (size < 23 || span[0] != 1) return false;
            var arrays = span[22];
            var p = 23;
            var vps = false;
            var sps = false;
            var pps = false;
            for (var a = 0; a < arrays && p + 3 <= size; a++)
            {
                var type = span[p] & 0x3F;
                var n = (span[p + 1] << 8) | span[p + 2];
                p += 3;
                if (type == 32) vps = true;
                if (type == 33) sps = true;
                if (type == 34) pps = true;
                for (var i = 0; i < n && p + 2 <= size; i++)
                {
                    var len = (span[p] << 8) | span[p + 1];
                    p += 2 + len;
                }
            }

            return vps && sps && pps && p <= size;
        }

        return size >= 4 && (span[0] & 0x80) != 0 && (span[0] & 0x7F) == 1;
    }

    private static bool LooksLikeAudioExtradata(byte* data, int size)
    {
        if (data == null || size < 2) return false;
        // AudioSpecificConfig: 5 bits object type (2 = AAC-LC), 4 bits sample rate index (3 = 48000), 4 bits channel config (2 = stereo).
        var b0 = data[0];
        var b1 = data[1];
        var aot = (b0 >> 3) & 0x1F;
        var freq = ((b0 & 0x07) << 1) | ((b1 >> 7) & 0x01);
        var channels = (b1 >> 3) & 0x0F;
        return aot == 2 && freq == 3 && channels == 2;
    }

    private static unsafe void HandleVideoFrame(FileProbe p, AVFrame* frame, AVRational tb)
    {
        p.VideoFrames++;
        var pts = frame->pts != long.MinValue ? frame->pts : frame->best_effort_timestamp;
        if (pts == long.MinValue)
        {
            p.VideoFramesWithoutPts++;
            return;
        }

        p.LastVideoFramePts = pts;
        if (p.FirstVideoFramePts == long.MinValue) p.FirstVideoFramePts = pts;
        p.FirstVideoFrameTime = p.FirstVideoFramePts * tb.num / (double)tb.den;
        if (p.FrameSizeMismatch >= 0 && p.Width > 0 && (frame->width != p.Width || frame->height != p.Height)) p.FrameSizeMismatch++;
        if (frame->format == (int)AVPixelFormat.AV_PIX_FMT_YUV420P && frame->data[0] != null)
        {
            long sum = 0;
            var count = 0;
            var y = frame->data[0];
            var stride = frame->linesize[0];
            var w = frame->width;
            var h = frame->height;
            for (var yy = 0; yy < h; yy += 8)
            {
                var row = y + yy * stride;
                for (var xx = 0; xx < w; xx += 8)
                {
                    sum += row[xx];
                    count++;
                }
            }

            var mean = sum / (double)Math.Max(1, count);
            p.LastVideoMean = mean;
            if (mean > 190)
                p.WhiteTimes.Add(pts * tb.num / (double)tb.den);
        }
    }

    private static void HandleAudioFrame(FileProbe p, AVFrame* frame, AVRational tb)
    {
        p.AudioFrames++;
        var pts = frame->pts != long.MinValue ? frame->pts : frame->best_effort_timestamp;
        if (pts != long.MinValue)
        {
            if (p.LastAudioFramePts != long.MinValue)
            {
                var jump = (pts - p.LastAudioFramePts) * tb.num / (double)tb.den * 1000.0;
                p.MaxAudioFrameJumpMs = Math.Max(p.MaxAudioFrameJumpMs, Math.Abs(jump));
                var nominal = 1024.0 * 1000.0 / Math.Max(1, frame->sample_rate);
                p.MaxAudioStepDeviationMs = Math.Max(p.MaxAudioStepDeviationMs, Math.Abs(Math.Abs(jump) - nominal));
                p.AudioFramePtsStrict &= pts > p.LastAudioFramePts;
            }

            p.LastAudioFramePts = pts;
            if (p.FirstAudioFramePts == long.MinValue) p.FirstAudioFramePts = pts;
            if (p.FirstAudioFramePtsList.Count < 6) p.FirstAudioFramePtsList.Add(pts);
            p.FirstAudioFrameTime = p.FirstAudioFramePts * tb.num / (double)tb.den;
        }
        else
        {
            p.AudioFramesWithoutPts++;
        }

        p.AudioFrameFormat = frame->format;
        var nb = frame->nb_samples;
        p.AudioDecodedSamples += nb;
        if (frame->format == (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP && frame->data[0] != null)
        {
            var ch = (float*)frame->data[0];
            var baseIndex = p.Pcm.Count;
            var sr = frame->sample_rate > 0 ? frame->sample_rate : (p.AudioRate > 0 ? p.AudioRate : 48000);
            var fp = frame->pts != long.MinValue ? frame->pts : frame->best_effort_timestamp;
            var frameStart = fp != long.MinValue ? fp * tb.num / (double)tb.den : double.NaN;
            for (var j = 0; j < nb; j++)
            {
                var v = ch[j];
                if (Math.Abs(v) > 0.25f)
                {
                    if (p.FirstLoudSample < 0) p.FirstLoudSample = baseIndex + j;
                    if (!double.IsNaN(frameStart))
                    {
                        var time = frameStart + j / (double)sr;
                        if (time - p.LastLoudOnsetSec > 0.1) p.ClickOnsets.Add(time);
                        p.LastLoudOnsetSec = time;
                    }
                }

                if (p.KeepPcm) p.Pcm.Add(v);
            }
        }
        else if (frame->format == (int)AVSampleFormat.AV_SAMPLE_FMT_FLT && frame->data[0] != null)
        {
            var ch = (float*)frame->data[0];
            var channels = Math.Max(1, frame->ch_layout.nb_channels);
            for (var j = 0; j < nb; j++) p.Pcm.Add(ch[j * channels]);
        }
        else if (frame->format == (int)AVSampleFormat.AV_SAMPLE_FMT_S16P && frame->data[0] != null)
        {
            var ch = (short*)frame->data[0];
            for (var j = 0; j < nb; j++) p.Pcm.Add(ch[j] / 32768f);
        }
    }

    // Lightweight hour probe: demuxes everything for packet timestamps, decodes video, and decodes only the
    // audio packets around each expected minute to find its click. Memory and CPU stay independent of length.
    private static unsafe FileProbe ProbeDrift(string path, double every)
    {
        RecorderNative.Load();
        var p = new FileProbe { Path = path, KeepPcm = false };
        p.Bytes = new FileInfo(Ext(path)).Length;
        BoxOrder(p);
        AVFormatContext* input = null;
        RecorderIo? io = null;
        AVPacket* pkt = null;
        AVFrame* frame = null;
        AVCodecContext* vdec = null;
        var selPkt = new List<IntPtr>();
        var selPts = new List<long>();
        var selWin = new List<int>();
        try
        {
            var fs = new FileStream(Ext(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Write | FileShare.Delete, 1 << 16);
            io = new RecorderIo(fs, read: true, write: false, seek: true);
            input = ffmpeg.avformat_alloc_context();
            if (input == null) throw new OutOfMemoryException("avformat_alloc_context");
            input->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            input->pb = io.Attach();
            var r = ffmpeg.avformat_open_input(&input, null, null, null);
            if (r < 0)
            {
                input = null;
                throw new InvalidOperationException("avformat_open_input: " + Err(r));
            }

            r = ffmpeg.avformat_find_stream_info(input, null);
            if (r < 0) throw new InvalidOperationException("avformat_find_stream_info: " + Err(r));
            p.Format = Marshal.PtrToStringUTF8((IntPtr)input->iformat->name) ?? "";
            p.DurationSec = input->duration / 1_000_000.0;
            var vi = -1;
            var ai = -1;
            for (uint i = 0; i < input->nb_streams; i++)
            {
                var cp = input->streams[i]->codecpar;
                if (cp->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && vi < 0) vi = (int)i;
                else if (cp->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && ai < 0) ai = (int)i;
            }

            if (vi < 0 || ai < 0) throw new InvalidOperationException("missing video or audio stream");
            var vs = input->streams[vi];
            var vcp = vs->codecpar;
            var vtb = vs->time_base;
            p.VideoCodec = vcp->codec_id switch
            {
                AVCodecID.AV_CODEC_ID_H264 => "h264",
                AVCodecID.AV_CODEC_ID_HEVC => "hevc",
                AVCodecID.AV_CODEC_ID_AV1 => "av1",
                _ => ((int)vcp->codec_id).ToString(CultureInfo.InvariantCulture)
            };
            p.VideoTag = FourCC(vcp->codec_tag);
            p.Width = vcp->width;
            p.Height = vcp->height;
            p.ExtradataSize = vcp->extradata_size;
            var vk = vcp->codec_id switch
            {
                AVCodecID.AV_CODEC_ID_H264 => VideoCodec.H264,
                AVCodecID.AV_CODEC_ID_HEVC => VideoCodec.Hevc,
                _ => VideoCodec.Av1
            };
            p.ExtradataOk = LooksLikeExtradata(vk, vcp->extradata, vcp->extradata_size);
            p.VideoDurationSec = vs->duration != long.MinValue ? vs->duration * vtb.num / (double)vtb.den : 0;

            var aas = input->streams[ai];
            var acp = aas->codecpar;
            var atb = aas->time_base;
            p.AudioCodec = acp->codec_id switch
            {
                AVCodecID.AV_CODEC_ID_AAC => "aac",
                _ => ((int)acp->codec_id).ToString(CultureInfo.InvariantCulture)
            };
            p.AudioTag = FourCC(acp->codec_tag);
            p.AudioRate = acp->sample_rate;
            p.AudioChannels = acp->ch_layout.nb_channels;
            p.AudioProfile = acp->profile;
            p.AudioExtradataSize = acp->extradata_size;
            p.AudioExtradataOk = LooksLikeAudioExtradata(acp->extradata, acp->extradata_size);
            p.AudioDurationSec = aas->duration != long.MinValue ? aas->duration * atb.num / (double)atb.den : 0;

            var vcodec = ffmpeg.avcodec_find_decoder(vcp->codec_id);
            if (vcodec == null) throw new InvalidOperationException("no video decoder");
            vdec = ffmpeg.avcodec_alloc_context3(vcodec);
            if (vdec == null) throw new OutOfMemoryException("avcodec_alloc_context3(video)");
            r = ffmpeg.avcodec_parameters_to_context(vdec, vcp);
            if (r < 0) throw new InvalidOperationException("video parameters: " + Err(r));
            r = ffmpeg.avcodec_open2(vdec, vcodec, null);
            if (r < 0) throw new InvalidOperationException("open video decoder: " + Err(r));
            pkt = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (pkt == null || frame == null) throw new OutOfMemoryException("av_packet_alloc/av_frame_alloc");

            while ((r = ffmpeg.av_read_frame(input, pkt)) >= 0)
            {
                if (pkt->stream_index == vi)
                {
                    p.VideoPackets++;
                    if ((pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0) p.KeyPackets++;
                    if (pkt->pts != long.MinValue)
                    {
                        if (p.LastVideoPacketPts != long.MinValue && pkt->pts <= p.LastVideoPacketPts) p.VideoPacketPtsStrict = false;
                        p.LastVideoPacketPts = pkt->pts;
                    }

                    var sr = ffmpeg.avcodec_send_packet(vdec, pkt);
                    if (sr < 0) p.VideoDecodeError ??= "send " + Err(sr);
                    int rr;
                    while ((rr = ffmpeg.avcodec_receive_frame(vdec, frame)) >= 0)
                    {
                        var before = p.VideoFrames;
                        HandleVideoFrame(p, frame, vtb);
                        if (p.VideoFrames > before)
                        {
                            var fpts = frame->pts != long.MinValue ? frame->pts : frame->best_effort_timestamp;
                            if (p._prevDecodedVideoPts != long.MinValue && fpts <= p._prevDecodedVideoPts) p.VideoFramePtsStrict = false;
                            p._prevDecodedVideoPts = fpts;
                        }

                        ffmpeg.av_frame_unref(frame);
                    }

                    if (rr != ffmpeg.AVERROR_EOF && rr != Ffmpeg.Again) p.VideoDecodeError ??= "receive " + Err(rr);
                }
                else if (pkt->stream_index == ai)
                {
                    p.AudioPackets++;
                    p.AudioBytes += pkt->size;
                    if (pkt->pts != long.MinValue)
                    {
                        if (p.LastAudioPacketPts != long.MinValue)
                        {
                            if (pkt->pts <= p.LastAudioPacketPts) p.AudioPtsStrict = false;
                            if (p.AudioPackets > 2)
                            {
                                var jump = (pkt->pts - p.LastAudioPacketPts) * atb.num / (double)atb.den * 1000.0;
                                var nominal = 1024.0 * 1000.0 / Math.Max(1, p.AudioRate);
                                p.MaxAudioStepDeviationMs = Math.Max(p.MaxAudioStepDeviationMs, Math.Abs(Math.Abs(jump) - nominal));
                            }
                        }

                        p.LastAudioPacketPts = pkt->pts;
                        if (p.FirstAudioPacketPts == long.MinValue) p.FirstAudioPacketPts = pkt->pts;
                        for (var m = 0; m < 5; m++)
                        {
                            var target = (long)(m * every * 48000);
                            if (Math.Abs(pkt->pts - target) <= 24000)
                            {
                                var clone = ffmpeg.av_packet_clone(pkt);
                                if (clone == null) throw new OutOfMemoryException("av_packet_clone");
                                selPkt.Add((IntPtr)clone);
                                selPts.Add(pkt->pts);
                                selWin.Add(m);
                                break;
                            }
                        }
                    }
                }

                ffmpeg.av_packet_unref(pkt);
            }

            if (r != ffmpeg.AVERROR_EOF) p.ReadError = Err(r);
            {
                var sr = ffmpeg.avcodec_send_packet(vdec, null);
                if (sr < 0 && sr != ffmpeg.AVERROR_EOF) p.VideoDecodeError ??= "flush " + Err(sr);
                int rr;
                while ((rr = ffmpeg.avcodec_receive_frame(vdec, frame)) >= 0)
                {
                    var before = p.VideoFrames;
                    HandleVideoFrame(p, frame, vtb);
                    if (p.VideoFrames > before)
                    {
                        var fpts = frame->pts != long.MinValue ? frame->pts : frame->best_effort_timestamp;
                        if (p._prevDecodedVideoPts != long.MinValue && fpts <= p._prevDecodedVideoPts) p.VideoFramePtsStrict = false;
                        p._prevDecodedVideoPts = fpts;
                    }

                    ffmpeg.av_frame_unref(frame);
                }

                if (rr != ffmpeg.AVERROR_EOF && rr != Ffmpeg.Again) p.VideoDecodeError ??= "flush receive " + Err(rr);
            }

            // Decode each minute window with a fresh audio decoder. The frame timestamp anchors the click time;
            // accumulated samples are the fallback. Nothing else in the hour is decoded.
            var acodec = ffmpeg.avcodec_find_decoder(acp->codec_id);
            if (acodec == null) throw new InvalidOperationException("no audio decoder");
            var onset = new double[5];
            Array.Fill(onset, double.NaN);
            for (var w = 0; w < 5; w++)
            {
                AVCodecContext* adec = ffmpeg.avcodec_alloc_context3(acodec);
                if (adec == null) throw new OutOfMemoryException("avcodec_alloc_context3(audio)");
                try
                {
                    r = ffmpeg.avcodec_parameters_to_context(adec, acp);
                    if (r < 0)
                    {
                        p.AudioDecodeError ??= "audio parameters " + Err(r);
                        break;
                    }

                    r = ffmpeg.avcodec_open2(adec, acodec, null);
                    if (r < 0)
                    {
                        p.AudioDecodeError ??= "open audio " + Err(r);
                        break;
                    }

                    long anchor = long.MinValue;
                    long samples = 0;
                    var found = false;
                    for (var k = 0; k < selPkt.Count; k++)
                    {
                        if (selWin[k] != w) continue;
                        if (anchor == long.MinValue) anchor = selPts[k];
                        var q = (AVPacket*)selPkt[k];
                        var sr = ffmpeg.avcodec_send_packet(adec, q);
                        if (sr < 0) p.AudioDecodeError ??= "audio send " + Err(sr);
                        int rr;
                        while ((rr = ffmpeg.avcodec_receive_frame(adec, frame)) >= 0)
                        {
                            if (frame->format == (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP && frame->data[0] != null)
                            {
                                var ch = (float*)frame->data[0];
                                var nb = frame->nb_samples;
                                var rate = frame->sample_rate > 0 ? frame->sample_rate : 48000;
                                if (!found)
                                {
                                    var fp = frame->pts != long.MinValue ? frame->pts : frame->best_effort_timestamp;
                                    double baseSec = fp != long.MinValue ? fp / (double)rate : (anchor + samples) / (double)rate;
                                    for (var j = 0; j < nb; j++)
                                    {
                                        var at = baseSec + j / (double)rate;
                                        if (Math.Abs(at - w * every) <= 0.15 && Math.Abs(ch[j]) > 0.25f)
                                        {
                                            onset[w] = at;
                                            found = true;
                                            break;
                                        }
                                    }
                                }

                                samples += nb;
                            }

                            ffmpeg.av_frame_unref(frame);
                        }

                        if (rr != ffmpeg.AVERROR_EOF && rr != Ffmpeg.Again) p.AudioDecodeError ??= "audio receive " + Err(rr);
                    }
                }
                finally
                {
                    ffmpeg.avcodec_free_context(&adec);
                }
            }

            for (var w = 0; w < 5; w++)
                if (!double.IsNaN(onset[w])) p.ClickOnsets.Add(onset[w]);
        }
        finally
        {
            if (vdec != null) { var d = vdec; vdec = null; ffmpeg.avcodec_free_context(&d); }
            if (frame != null) { var f = frame; frame = null; ffmpeg.av_frame_free(&f); }
            if (pkt != null) { var q = pkt; pkt = null; ffmpeg.av_packet_free(&q); }
            if (input != null) { var i = input; input = null; ffmpeg.avformat_close_input(&i); }
            io?.Dispose();
            foreach (var ptr in selPkt)
            {
                var q = (AVPacket*)ptr;
                ffmpeg.av_packet_free(&q);
            }
        }

        return p;
    }

    private static FileProbe ProbeFile(string path, bool fullDecode, bool keepPcm = true)
    {
        RecorderNative.Load();
        var p = new FileProbe { Path = path, KeepPcm = keepPcm };
        p.Bytes = new FileInfo(Ext(path)).Length;
        BoxOrder(p);
        AVFormatContext* input = null;
        RecorderIo? io = null;
        AVPacket* pkt = null;
        AVFrame* frame = null;
        AVCodecContext* vdec = null;
        AVCodecContext* adec = null;
        var vi = -1;
        var ai = -1;
        try
        {
            var fs = new FileStream(Ext(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Write | FileShare.Delete, 1 << 16);
            io = new RecorderIo(fs, read: true, write: false, seek: true);
            input = ffmpeg.avformat_alloc_context();
            if (input == null) throw new OutOfMemoryException("avformat_alloc_context");
            input->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            input->pb = io.Attach();
            var r = ffmpeg.avformat_open_input(&input, null, null, null);
            if (r < 0)
            {
                input = null;
                throw new InvalidOperationException("avformat_open_input: " + Err(r));
            }

            r = ffmpeg.avformat_find_stream_info(input, null);
            if (r < 0) throw new InvalidOperationException("avformat_find_stream_info: " + Err(r));
            p.Format = Marshal.PtrToStringUTF8((IntPtr)input->iformat->name) ?? "";
            p.DurationSec = input->duration / 1_000_000.0;

            for (uint i = 0; i < input->nb_streams; i++)
            {
                var cp = input->streams[i]->codecpar;
                if (cp->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && vi < 0) vi = (int)i;
                else if (cp->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && ai < 0) ai = (int)i;
            }

            if (vi < 0) throw new InvalidOperationException("no video stream");
            var vs = input->streams[vi];
            var vcp = vs->codecpar;
            var vtb = vs->time_base;
            p.VideoCodec = vcp->codec_id switch
            {
                AVCodecID.AV_CODEC_ID_H264 => "h264",
                AVCodecID.AV_CODEC_ID_HEVC => "hevc",
                AVCodecID.AV_CODEC_ID_AV1 => "av1",
                _ => ((int)vcp->codec_id).ToString(CultureInfo.InvariantCulture)
            };
            p.VideoTag = FourCC(vcp->codec_tag);
            p.Width = vcp->width;
            p.Height = vcp->height;
            p.ExtradataSize = vcp->extradata_size;
            var vk = vcp->codec_id switch
            {
                AVCodecID.AV_CODEC_ID_H264 => VideoCodec.H264,
                AVCodecID.AV_CODEC_ID_HEVC => VideoCodec.Hevc,
                _ => VideoCodec.Av1
            };
            p.ExtradataOk = LooksLikeExtradata(vk, vcp->extradata, vcp->extradata_size);
            p.VideoDurationSec = vs->duration != long.MinValue ? vs->duration * vtb.num / (double)vtb.den : 0;
            p.FrameSizeMismatch = 0;

            if (ai >= 0)
            {
                var aas = input->streams[ai];
                var acp = aas->codecpar;
                var atb = aas->time_base;
                p.AudioCodec = acp->codec_id switch
                {
                    AVCodecID.AV_CODEC_ID_AAC => "aac",
                    _ => ((int)acp->codec_id).ToString(CultureInfo.InvariantCulture)
                };
                p.AudioTag = FourCC(acp->codec_tag);
                p.AudioRate = acp->sample_rate;
                p.AudioChannels = acp->ch_layout.nb_channels;
                p.AudioProfile = acp->profile;
                p.AudioInitialPadding = acp->initial_padding;
                p.AudioExtradataSize = acp->extradata_size;
                p.AudioExtradataOk = LooksLikeAudioExtradata(acp->extradata, acp->extradata_size);
                p.AudioDurationSec = aas->duration != long.MinValue ? aas->duration * atb.num / (double)atb.den : 0;

                var acodec = ffmpeg.avcodec_find_decoder(acp->codec_id);
                if (acodec != null)
                {
                    adec = ffmpeg.avcodec_alloc_context3(acodec);
                    if (adec == null) throw new OutOfMemoryException("avcodec_alloc_context3(audio)");
                    r = ffmpeg.avcodec_parameters_to_context(adec, acp);
                    if (r < 0) throw new InvalidOperationException("audio parameters: " + Err(r));
                    r = ffmpeg.avcodec_open2(adec, acodec, null);
                    if (r < 0) throw new InvalidOperationException("open audio decoder: " + Err(r));
                }
            }

            if (fullDecode)
            {
                var vcodec = ffmpeg.avcodec_find_decoder(vcp->codec_id);
                if (vcodec == null) throw new InvalidOperationException("no video decoder for " + p.VideoCodec);
                vdec = ffmpeg.avcodec_alloc_context3(vcodec);
                if (vdec == null) throw new OutOfMemoryException("avcodec_alloc_context3(video)");
                r = ffmpeg.avcodec_parameters_to_context(vdec, vcp);
                if (r < 0) throw new InvalidOperationException("video parameters: " + Err(r));
                r = ffmpeg.avcodec_open2(vdec, vcodec, null);
                if (r < 0) throw new InvalidOperationException("open video decoder: " + Err(r));
                pkt = ffmpeg.av_packet_alloc();
                frame = ffmpeg.av_frame_alloc();
                if (pkt == null || frame == null) throw new OutOfMemoryException("av_packet_alloc/av_frame_alloc");
            }

            // First audio packet side data (skip_samples) is read in the loop; disable frame decoding until decoders exist.
            if (pkt == null) pkt = ffmpeg.av_packet_alloc();
            if (pkt == null) throw new OutOfMemoryException("av_packet_alloc");
            if (fullDecode && frame == null) frame = ffmpeg.av_frame_alloc();
            if (fullDecode && frame == null) throw new OutOfMemoryException("av_frame_alloc");

            var atbLocal = ai >= 0 ? input->streams[ai]->time_base : new AVRational { num = 1, den = 48000 };
            while ((r = ffmpeg.av_read_frame(input, pkt)) >= 0)
            {
                if (pkt->stream_index == vi)
                {
                    p.VideoPackets++;
                    if ((pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0) p.KeyPackets++;
                    if (pkt->pts != long.MinValue)
                    {
                        if (p.LastVideoPacketPts != long.MinValue && pkt->pts <= p.LastVideoPacketPts) p.VideoPacketPtsStrict = false;
                        p.LastVideoPacketPts = pkt->pts;
                        if (p.FirstVideoPacketPts == long.MinValue)
                        {
                            p.FirstVideoPacketPts = pkt->pts;
                            p.FirstVideoPacketTime = pkt->pts * vtb.num / (double)vtb.den * 1000.0;
                        }
                    }

                    if (vdec != null)
                    {
                        var sr = ffmpeg.avcodec_send_packet(vdec, pkt);
                        if (sr < 0) p.VideoDecodeError ??= "send " + Err(sr);
                        int rr;
                        while ((rr = ffmpeg.avcodec_receive_frame(vdec, frame)) >= 0)
                        {
                            var before = p.VideoFrames;
                            HandleVideoFrame(p, frame, vtb);
                            if (before > 0 && p.VideoFrames > before)
                            {
                                // strict rising check on decoded frame timestamps
                                var fpts = frame->pts != long.MinValue ? frame->pts : frame->best_effort_timestamp;
                                if (p._prevDecodedVideoPts != long.MinValue && fpts <= p._prevDecodedVideoPts) p.VideoFramePtsStrict = false;
                                p._prevDecodedVideoPts = fpts;
                            }

                            ffmpeg.av_frame_unref(frame);
                        }

                        if (rr != ffmpeg.AVERROR_EOF && rr != Ffmpeg.Again) p.VideoDecodeError ??= "receive " + Err(rr);
                    }
                }
                else if (pkt->stream_index == ai)
                {
                    p.AudioPackets++;
                    p.AudioBytes += pkt->size;
                    if (pkt->pts != long.MinValue)
                    {
                        if (p.LastAudioPacketPts != long.MinValue && pkt->pts <= p.LastAudioPacketPts) p.AudioPtsStrict = false;
                        p.LastAudioPacketPts = pkt->pts;
                        if (p.FirstAudioPacketPts == long.MinValue)
                        {
                            p.FirstAudioPacketPts = pkt->pts;
                            p.FirstAudioPacketTime = pkt->pts * atbLocal.num / (double)atbLocal.den * 1000.0;
                        }
                        if (p.FirstAudioPacketPtsList.Count < 6) p.FirstAudioPacketPtsList.Add(pkt->pts);
                    }

                    if (adec != null && frame != null)
                    {
                        ulong sdsize = 0;
                        var sd = ffmpeg.av_packet_get_side_data(pkt, AVPacketSideDataType.AV_PKT_DATA_SKIP_SAMPLES, &sdsize);
                        if (sd != null && sdsize >= 4 && p.AudioSkip == 0) p.AudioSkip = *(int*)sd;
                        var sr = ffmpeg.avcodec_send_packet(adec, pkt);
                        if (sr < 0) p.AudioDecodeError ??= "send " + Err(sr);
                        int rr;
                        while ((rr = ffmpeg.avcodec_receive_frame(adec, frame)) >= 0)
                        {
                            HandleAudioFrame(p, frame, atbLocal);
                            ffmpeg.av_frame_unref(frame);
                        }

                        if (rr != ffmpeg.AVERROR_EOF && rr != Ffmpeg.Again) p.AudioDecodeError ??= "receive " + Err(rr);
                    }
                }

                ffmpeg.av_packet_unref(pkt);
            }

            if (r != ffmpeg.AVERROR_EOF) p.ReadError = Err(r);

            if (vdec != null && frame != null)
            {
                var sr = ffmpeg.avcodec_send_packet(vdec, null);
                if (sr < 0 && sr != ffmpeg.AVERROR_EOF) p.VideoDecodeError ??= "flush " + Err(sr);
                int rr;
                while ((rr = ffmpeg.avcodec_receive_frame(vdec, frame)) >= 0)
                {
                    var before = p.VideoFrames;
                    HandleVideoFrame(p, frame, vtb);
                    if (before > 0 && p.VideoFrames > before)
                    {
                        var fpts = frame->pts != long.MinValue ? frame->pts : frame->best_effort_timestamp;
                        if (p._prevDecodedVideoPts != long.MinValue && fpts <= p._prevDecodedVideoPts) p.VideoFramePtsStrict = false;
                        p._prevDecodedVideoPts = fpts;
                    }

                    ffmpeg.av_frame_unref(frame);
                }

                if (rr != ffmpeg.AVERROR_EOF && rr != Ffmpeg.Again) p.VideoDecodeError ??= "flush receive " + Err(rr);
            }

            if (adec != null && frame != null)
            {
                var sr = ffmpeg.avcodec_send_packet(adec, null);
                if (sr < 0 && sr != ffmpeg.AVERROR_EOF) p.AudioDecodeError ??= "flush " + Err(sr);
                int rr;
                while ((rr = ffmpeg.avcodec_receive_frame(adec, frame)) >= 0)
                {
                    HandleAudioFrame(p, frame, atbLocal);
                    ffmpeg.av_frame_unref(frame);
                }

                if (rr != ffmpeg.AVERROR_EOF && rr != Ffmpeg.Again) p.AudioDecodeError ??= "flush receive " + Err(rr);
            }
        }
        finally
        {
            if (vdec != null) { var d = vdec; vdec = null; ffmpeg.avcodec_free_context(&d); }
            if (adec != null) { var d = adec; adec = null; ffmpeg.avcodec_free_context(&d); }
            if (frame != null) { var f = frame; frame = null; ffmpeg.av_frame_free(&f); }
            if (pkt != null) { var q = pkt; pkt = null; ffmpeg.av_packet_free(&q); }
            if (input != null) { var i = input; input = null; ffmpeg.avformat_close_input(&i); }
            io?.Dispose();
        }

        // Derived audio numbers. The demuxer exposes the movie edit list as skip_samples on the first packet and the
        // decoder applies it, so the first decoded sample (Pcm[0]) plays at the first decoded frame's pts.
        var rate = p.AudioRate > 0 ? p.AudioRate : 48000;
        var skip = p.AudioSkip != 0 ? p.AudioSkip : p.AudioInitialPadding;
        p.AudioTimeOfSampleZero = p.FirstAudioFramePts == long.MinValue ? 0 : p.FirstAudioFramePts / (double)rate;
        p.AudioEditOffset = -skip / (double)rate;
        p.AudioDecodedSeconds = p.AudioDecodedSamples / (double)rate;
        if (p.DurationSec > 0 && p.AudioBytes > 0) p.AudioMeasuredKbps = p.AudioBytes * 8 / p.DurationSec / 1000.0;
        return p;
    }
}
