// Real transport and real media without the user interface: one side hosts, the other views.
//   Lumio.Link host --allow <viewer ip> [--seconds 60] [--listen <ip>] [--motion] [--name <shown name>] [--tell <ip:port>]   buttons and touches are listed with their times
//   Lumio.Link view <ip[:port]> [--seconds 20] [--codec hevc|h264|av1] [--fps 60] [--size 1920x1080] [--mbps 0] [--no-window] [--no-audio] [--input-test] [--vary-bitrate] [--record file.mp4] [--lowest-delay] [--do "3 tap 0.5 0.2; 5 text hello; 6 key 13; 8 system 1"]   (seconds after the first picture)
// The host only counts remote input. It never injects it, and never touches clipboard, power or privacy screen.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Lumio.Core;
using Lumio.Link;
using Lumio.Media;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = System.Text.Encoding.UTF8;
var argv = args.ToList();
string? Text(string name) { var i = argv.IndexOf(name); return i >= 0 && i + 1 < argv.Count ? argv[i + 1] : null; }
int Number(string name, int fallback) => int.TryParse(Text(name), out var n) ? n : fallback;
bool Flag(string name) => argv.Contains(name);
void Say(string text) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {text}");

if (argv.Count == 0 || argv[0] is not ("host" or "view")) { Console.Error.WriteLine("host --allow <ip> | view <ip>"); return 2; }
var role = argv[0];
var data = Path.Combine(AppContext.BaseDirectory, "data-" + (Text("--data") ?? role));
MediaLog.Sink = (level, text) => { if (level >= MediaLogLevel.Info) Say($"media {level}: {text}"); };
using var displays = new DisplayService();
var counter = new CountingInput();
await using var node = new LumioNode(new LumioNodeOptions(data, new LumioMediaFactory(), displays, () => counter)
{
    Power = new NoPower(),
    ListenAddress = Text("--listen") is { } l ? IPAddress.Parse(l) : null,
    DiscoveryPort = Flag("--no-discovery") ? 0 : LumioNodeOptions.DefaultDiscoveryPort,
    DiscoveryPeers = Text("--tell") is { } told ? [IPEndPoint.Parse(told)] : [], // an emulator hears no broadcasts
    ControlPort = role == "host" ? LumioNodeOptions.DefaultControlPort : 0,
    MediaPort = role == "host" ? LumioNodeOptions.DefaultMediaPort : 0
});
node.Settings.HostAtStart = false;
if (Text("--name") is { } called) node.Settings.DeviceName = called;
node.Settings.AllowPower = false;
node.Settings.AllowClipboard = false;
node.Settings.AllowFiles = false;
node.Notice += t => Say("notice: " + t);
await node.StartAsync();
var seconds = Number("--seconds", role == "host" ? 60 : 20);

if (role == "host")
{
    var allow = Text("--allow");
    node.PairingRequested += r =>
    {
        var ok = allow != null && IPAddress.TryParse(allow, out var wanted) && IPAddress.TryParse(r.Address.Split(':')[0], out var from) && wanted.Equals(from);
        Say($"pairing {r.DeviceName} {r.Address} code {r.Code}: {(ok ? "allowed" : "refused")}");
        r.Answer.TrySetResult(ok);
    };
    var last = "";
    node.HostChanged += () =>
    {
        var h = node.Host;
        var line = $"host {h.Phase} {h.ViewerName} {h.EncoderName} {h.Format} {h.Error}";
        if (line != last) { last = line; Say(line); }
    };
    await node.SetHostingAsync(true);
    Say($"hosting as {node.DeviceId}, displays: {string.Join("; ", displays.GetDisplays().Select(d => $"{d.Name} {d.Width}x{d.Height}@{d.Hz}"))}");
    MovingWindow? moving = null;
    var until = Stopwatch.StartNew();
    while (until.Elapsed.TotalSeconds < seconds)
    {
        await Task.Delay(1000);
        var h = node.Host;
        if (h.Phase == HostPhase.Active)
        {
            if (Flag("--motion")) moving ??= new MovingWindow(40, 40, 640, 400);
            Say($"sent {h.Fps:0.0} fps {h.SentMbps:0.0} Mbps loss {h.LossPercent:0.00} % rtt {h.RttMs:0.0} ms input {counter}");
        }
        else { moving?.Dispose(); moving = null; }
    }

    moving?.Dispose();
    await node.SetHostingAsync(false);
    Say("host done, input " + counter);
    return 0;
}

var size = (Text("--size") ?? "1920x1080").Split('x');
VideoCodec[] codecs = Text("--codec") switch { "h264" => [VideoCodec.H264], "av1" => [VideoCodec.Av1], "hevc" => [VideoCodec.Hevc], _ => [VideoCodec.Hevc, VideoCodec.H264] };
var clock = Stopwatch.StartNew();
await using var session = node.Connect(argv[1], new StreamRequest(StreamMode.Mirror, null, int.Parse(size[0]), int.Parse(size[1]),
    Number("--fps", 60), Number("--mbps", 0) * 1000, codecs, !Flag("--no-audio")));
var phase = (SessionPhase)(-1);
double? firstFrame = null;
var stats = new List<SessionStats>();
session.Presenter.FirstFrame += () => firstFrame ??= clock.Elapsed.TotalMilliseconds;
session.StatsUpdated += s => { lock (stats) stats.Add(s); Say($"{s.Fps:0.0} fps {s.Mbps:0.0} Mbps total {s.TotalMs:0.0} ms = host {s.HostMs:0.0} + net {s.NetworkMs:0.0} + decode {s.DecodeMs:0.0} + show {s.RenderMs:0.0}, rtt {s.RttMs:0.0}, loss {s.LossPercent:0.00} %, recovered {s.Recovered}, {s.DecoderName}"); };
session.Notice += t => Say("notice: " + t);
session.Presenter.Resize(1280, 720, 1, 1);
CompositionWindow? window = Flag("--no-window") ? null : new CompositionWindow(session.Presenter.SwapChain, 80, 80, 1280, 720);
double? streamingAt = null;
session.Presenter.LowestDelay = Flag("--lowest-delay");
IMediaRecorder? recorder = null;
string? recordFailed = null;
var varied = 0;
var steps = new Queue<string[]>((Text("--do") ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(s => s.Split(' ', 3)));
while (true)
{
    await Task.Delay(20);
    if (session.Phase != phase) { phase = session.Phase; Say($"phase {phase} {session.PairingCode} {session.EndReason} {session.Format}"); }
    if (phase == SessionPhase.Ended) break;
    if (phase == SessionPhase.Streaming) streamingAt ??= clock.Elapsed.TotalSeconds;
    if (streamingAt is { } at)
    {
        if (recorder == null && Text("--record") is { } file)
        {
            recorder = new LumioMediaFactory().CreateRecorder(Path.GetFullPath(file))!;
            recorder.Failed += why => recordFailed = why;
            session.Record(recorder);
        }

        while (steps.TryPeek(out var step) && clock.Elapsed.TotalSeconds - at >= double.Parse(step[0]))
        {
            steps.Dequeue();
            Say("does " + string.Join(' ', step));
            var what = step.ElementAtOrDefault(2) ?? "";
            switch (step[1])
            {
                case "tap":
                    var place = what.Split(' ').Select(double.Parse).ToArray();
                    session.PointerAbsolute(place[0], place[1]);
                    session.Button(1, true, place[0], place[1]);
                    await Task.Delay(60);
                    session.Button(1, false, place[0], place[1]);
                    break;
                case "text": session.SendText(what); break;
                case "key": session.Key(ushort.Parse(what), 0, true); await Task.Delay(40); session.Key(ushort.Parse(what), 0, false); break;
                case "system": session.SystemAction(byte.Parse(what)); break;
                default: Say("unknown step"); break;
            }
        }

        if (Flag("--input-test"))
        {
            var t = clock.Elapsed.TotalSeconds;
            session.PointerAbsolute(0.5 + 0.2 * Math.Cos(t * 3), 0.5 + 0.2 * Math.Sin(t * 3));
            session.Key(0x41, 0, true);
            session.Key(0x41, 0, false);
        }

        // Encoders without live bit rate are closed and opened again for this.
        if (Flag("--vary-bitrate")) { var turn = (int)((clock.Elapsed.TotalSeconds - at) / 1.2); if (turn != varied) { varied = turn; session.SetBitrate(turn % 2 == 0 ? 6000 : 14000); } }
        if (clock.Elapsed.TotalSeconds - at > seconds) break;
    }
    else if (clock.Elapsed.TotalSeconds > 60) { Say("no picture within 60 s"); break; }
}

if (recorder != null)
{
    var length = recorder.Length;
    session.Record(null);
    var files = await recorder.FinishAsync();
    Say($"recorded {length.TotalSeconds:0.0} s: {string.Join("; ", files.Select(f => $"{Path.GetFileName(f)} {new FileInfo(f).Length} bytes"))} {recordFailed}");
    recorder.Dispose();
}

window?.Dispose();
SessionStats[] steady;
lock (stats) steady = stats.Skip(Math.Min(3, stats.Count / 2)).ToArray();
double Mean(Func<SessionStats, double> f) => steady.Length == 0 ? 0 : Math.Round(steady.Average(f), 2);
double Worst(Func<SessionStats, double> f) => steady.Length == 0 ? 0 : Math.Round(steady.Max(f), 2);
Console.WriteLine("RESULT " + JsonSerializer.Serialize(new
{
    ok = firstFrame != null && steady.Length > 0, firstFrameMs = firstFrame is { } f1 ? Math.Round(f1) : -1, seconds = steady.Length,
    format = session.Format?.ToString(), fps = Mean(s => s.Fps), mbps = Mean(s => s.Mbps), totalMs = Mean(s => s.TotalMs), totalWorstMs = Worst(s => s.TotalMs),
    hostMs = Mean(s => s.HostMs), networkMs = Mean(s => s.NetworkMs), decodeMs = Mean(s => s.DecodeMs), renderMs = Mean(s => s.RenderMs),
    rttMs = Mean(s => s.RttMs), rttWorstMs = Worst(s => s.RttMs), lossPercent = Mean(s => s.LossPercent), lossWorst = Worst(s => s.LossPercent),
    recovered = steady.LastOrDefault()?.Recovered, decoder = steady.LastOrDefault()?.DecoderName, audioBufferMs = Math.Round(session.Audio.BufferMs, 1), end = session.EndReason
}));
return firstFrame != null ? 0 : 1;

/// <summary>Stands in for real input: counts what a viewer sends.</summary>
sealed class CountingInput : IInputSink
{
    long _moves, _keys, _buttons, _other;
    public event Action<int, ushort, ushort>? Rumble { add { } remove { } }
    public void SetTarget(DisplayInfo display) { }
    public void PointerAbsolute(double u, double v) => Interlocked.Increment(ref _moves);
    public void PointerRelative(int dx, int dy) => Interlocked.Increment(ref _moves);
    // Buttons and first and last touches, with the time they were held, to see whether a long press survives.
    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    readonly Dictionary<int, double> _since = [];
    void Note(int what, string name, bool down)
    {
        var now = _clock.Elapsed.TotalSeconds;
        lock (_since)
        {
            if (down) { _since[what] = now; Console.WriteLine($"input {name} down"); }
            else if (_since.Remove(what, out var at)) Console.WriteLine($"input {name} up after {now - at:0.00} s");
        }
    }
    public void Button(int button, bool down) { Interlocked.Increment(ref _buttons); Note(button, "button " + button, down); }
    public void Wheel(int vertical, int horizontal) => Interlocked.Increment(ref _other);
    public void Key(ushort virtualKey, ushort scanCode, bool down) => Interlocked.Increment(ref _keys);
    public void Text(string text) => Interlocked.Increment(ref _other);
    public void Touch(int pointer, TouchPhase phase, double u, double v, double pressure)
    {
        Interlocked.Increment(ref _other);
        if (phase != TouchPhase.Move) Note(100 + pointer, "touch " + pointer, phase == TouchPhase.Down);
    }
    readonly PadState[] _pad = new PadState[4];
    readonly double[] _padAt = new double[4];
    public void Gamepad(int pad, in PadState state)
    {
        Interlocked.Increment(ref _other);
        lock (_since)
        {
            if ((uint)pad >= 4 || state.Equals(_pad[pad])) return;
            var now = _clock.Elapsed.TotalSeconds;
            Console.WriteLine($"input pad {pad} buttons 0x{state.Buttons:x4} LT {state.Lt} RT {state.Rt} left {state.Lx},{state.Ly} right {state.Rx},{state.Ry} after {now - _padAt[pad]:0.00} s");
            (_pad[pad], _padAt[pad]) = (state, now);
        }
    }
    public void ReleaseAll()
    {
        lock (_since) if (_since.Count > 0) Console.WriteLine($"input RELEASED BY THE HOST while held: {string.Join(", ", _since.Select(p => $"{p.Key} after {_clock.Elapsed.TotalSeconds - p.Value:0.00} s"))}");
        lock (_since) _since.Clear();
    }
    public void Dispose() { }
    public override string ToString() => $"moves {_moves} keys {_keys} buttons {_buttons} other {_other}";
}

sealed class NoPower : IPowerActions
{
    public void Lock() { }
    public void Sleep() { }
    public void Restart() { }
    public void Shutdown() { }
    public void TaskManager() { }
    public void ShowDesktop() { }
}
