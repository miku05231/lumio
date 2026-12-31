using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Lumio.Bench;
using Lumio.Core;
using Lumio.Media;

// Console tool that proves the media engine with numbers. Every command prints one JSON object on standard output
// and progress on standard error. Exit code 0: all checks passed, 1: a check failed, 2: wrong use.
Console.OutputEncoding = System.Text.Encoding.UTF8;
var options = new Options(args);
MediaLog.Sink = (level, text) => { if (options.Has("verbose") || level >= MediaLogLevel.Warning) Console.Error.WriteLine($"[{level}] {text}"); };
using var watchdog = new Timer(_ =>
{
    Console.Error.WriteLine("bench: more than 90 s, giving up");
    Environment.Exit(3);
}, null, 90_000, Timeout.Infinite);

object? result = options.Command switch
{
    "encoders" => EncoderCommands.Encoders(options),
    "speed" => EncoderCommands.Speed(options),
    "retune" => EncoderCommands.Retune(options),
    "displays" => DisplayCommands.Displays(options),
    "pipeline" => PipelineCommand.Run(options),
    "play" => PlayCommand.Run(options),
    "quality" => QualityCommand.Run(options),
    "audio" => AudioCommand.Run(options),
    "record" => RecordCommand.Run(options),
    "leak" => LeakCommand.Run(options),
    "input" => InputCommand.Run(options),
    "pad" => InputCommand.Pad(options),
    "mute" => MuteCommand.Run(options),
    "bookkeeping" => DisplayBookkeepingCommand.Run(options),
    "probe" => ProbeCommand.Run(options),
    "owner" => OwnerCommand.Run(options),
    "privacykey" => PrivacyKeyCommand.Run(options),
    "updates" => UpdatesCommand.Run(options),
    _ => null
};
if (result == null)
{
    Console.Error.WriteLine("""
        usage: Lumio.Bench <command> [options]
          encoders                         which encoders and decoders work here
          speed    --codec hevc --size 2560x1440 [--frames 600] [--encoder name] [--preset n] [--one] [--gap ms]   convert, encode and decode without a display
          retune                           steps of the bitrate must not cost key frames
          displays                         displays, virtual display driver
          pipeline --seconds 10 --codec hevc --fps 60 --size 2560x1440 [--panel 2560x1440] [--bitrate kbps] [--encoder name] [--preset n] [--software-decoder] [--script] [--save frame.png] [--decode-delay ms] [--load n]
          play     [--size 2560x1440] [--fps 120] [--jitter ms] [--seconds 8] [--panel 1280x720] [--codec hevc]   the viewer alone with pictures encoded beforehand
          quality  [--codec hevc] [--size 1920x1080] [--encoder name] [--preset n] [--aq] [--multipass qres|disabled] [--software-decoder] [--save folder]
          audio    [--loss 3] [--jitter 15] [--drift ppm] [--seconds 20] [--device] [--trace]
          record   [--seconds 10] [--size 1920x1080] [--out folder] [--codec h264|hevc|av1]   proves the MP4 session recorder
          leak     [--rounds 20]
          input                            keyboard, mouse, touch and text in a window of its own
          pad                              virtual controller, plugged in for less than a second
          mute     [--verbose]             host speakers muted while loopback capture still hears the sound, restored afterwards
          bookkeeping                      virtual display leases and layout restore with a fake driver and topology writer; layout file round trip on the real layout
          probe                            choice of encoders when the test process crashes, hangs or cannot start (simulated)
          privacykey                       the key that takes the privacy screen away; covers nothing
          owner    [--seconds 20] [--save frame.png]   is the pointer in the picture while the mouse is moved by hand; moves nothing itself
          updates  [--what static|slow|pointer|awake] [--seconds n] [--decode-delay ms] [--moves n]   static repeats, slow consumer, pointer-only updates
        """);
    return 2;
}

Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions
{
    WriteIndented = !options.Has("compact"), Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, PropertyNamingPolicy = JsonNamingPolicy.CamelCase
}));
return result is IChecked { Ok: false } ? 1 : 0;

namespace Lumio.Bench
{
    internal interface IChecked { bool Ok { get; } }

    internal sealed class Options
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        public string Command { get; }

        public Options(string[] args)
        {
            Command = args.Length > 0 ? args[0] : "";
            for (var i = 1; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--")) continue;
                var name = args[i][2..];
                _values[name] = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "1";
            }
        }

        public bool Has(string name) => _values.ContainsKey(name);
        public string Text(string name, string standard) => _values.GetValueOrDefault(name, standard);
        public int Int(string name, int standard) => _values.TryGetValue(name, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : standard;
        public double Number(string name, double standard) => _values.TryGetValue(name, out var v) ? double.Parse(v, CultureInfo.InvariantCulture) : standard;
        public VideoCodec Codec => Text("codec", "hevc").ToLowerInvariant() switch { "h264" => VideoCodec.H264, "av1" => VideoCodec.Av1, _ => VideoCodec.Hevc };

        public (int Width, int Height) Size(string name, int width, int height)
        {
            if (!_values.TryGetValue(name, out var v)) return (width, height);
            var p = v.Split('x');
            return (int.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Collects durations and reports percentiles in milliseconds.</summary>
    internal sealed class Samples
    {
        private readonly List<double> _values = [];
        public void Add(double ms) { lock (_values) _values.Add(ms); }
        public void AddTicks(long ticks) => Add(Clock.Ms(ticks));
        public int Count { get { lock (_values) return _values.Count; } }

        public object Report()
        {
            lock (_values)
            {
                if (_values.Count == 0) return new { count = 0 };
                var s = _values.Order().ToArray();
                double At(double p) => Math.Round(s[Math.Min(s.Length - 1, (int)(s.Length * p))], 3);
                return new { p50 = At(0.5), p95 = At(0.95), p99 = At(0.99), max = Math.Round(s[^1], 3), mean = Math.Round(s.Average(), 3), count = s.Length };
            }
        }

        public double Percentile(double p)
        {
            lock (_values)
            {
                if (_values.Count == 0) return 0;
                var s = _values.Order().ToArray();
                return s[Math.Min(s.Length - 1, (int)(s.Length * p))];
            }
        }
    }

    internal sealed class CpuMeter
    {
        private readonly TimeSpan _cpu = Process.GetCurrentProcess().TotalProcessorTime;
        private readonly long _start = Clock.Now;
        private readonly long _allocated = GC.GetTotalAllocatedBytes();

        /// <summary>Percent of the whole processor, as the task manager shows it.</summary>
        public double Percent => Math.Round((Process.GetCurrentProcess().TotalProcessorTime - _cpu).TotalMilliseconds / Clock.Ms(Clock.Now - _start) / Environment.ProcessorCount * 100, 2);
        public double AllocatedKbPerSecond => Math.Round((GC.GetTotalAllocatedBytes() - _allocated) / 1024.0 / (Clock.Ms(Clock.Now - _start) / 1000), 1);
    }
}
