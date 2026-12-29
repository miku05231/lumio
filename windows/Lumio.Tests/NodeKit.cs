using System.Net;
using System.Reflection;
using Lumio.Core;

namespace Lumio.Tests;

public sealed class CaptureLog : ILog
{
    readonly object _gate = new();
    readonly List<string> _lines = new();
    readonly List<Exception> _errors = new();
    readonly System.Diagnostics.Stopwatch _since = System.Diagnostics.Stopwatch.StartNew();

    public void Write(LogLevel level, string area, string message, Exception? error = null)
    {
        lock (_gate)
        {
            _lines.Add($"[{_since.ElapsedMilliseconds,6} ms] {level} {area}: {message}{(error != null ? " | " + error.GetType().Name + ": " + error.Message : "")}");
            if (error != null) _errors.Add(error);
            if (_lines.Count > 4000) _lines.RemoveRange(0, 2000);
        }
    }

    public string[] Lines { get { lock (_gate) return _lines.ToArray(); } }
    public Exception[] Errors { get { lock (_gate) return _errors.ToArray(); } }

    public string Tail(int count = 25)
    {
        lock (_gate) return string.Join(Environment.NewLine, _lines.Skip(Math.Max(0, _lines.Count - count)));
    }
}

/// <summary>One complete Lumio node with fake media, displays, input, clipboard and power around it.</summary>
internal sealed class TestPeer : IAsyncDisposable
{
    public string Label { get; }
    public string Folder { get; }
    public FakeMediaFactory Media { get; } = new();
    public FakeDisplayService Displays { get; } = new();
    public FakeInputLog Inputs { get; } = new();
    public FakePrivacyTracker Privacy { get; } = new();
    public FakePower Power { get; } = new();
    public FakeClipboard Clipboard { get; } = new();
    public CaptureLog Log { get; } = new();
    public LumioNode Node { get; }

    readonly object _gate = new();
    readonly List<string> _notices = new();
    readonly List<PairingRequest> _pairings = new();
    readonly List<FileProgress> _progress = new();
    readonly SemaphoreSlim _pairingSignal = new(0);
    readonly SemaphoreSlim _progressSignal = new(0);
    public int HostChangedCount;
    public int DeviceChangedCount;

    public TestPeer(string label, Timings? timings = null, DatagramTap? mediaTap = null, int discoveryPort = 0, IReadOnlyList<IPEndPoint>? discoveryPeers = null, int controlPort = 0, int mediaPort = 0, ISpeakerMute? speakerMute = null)
    {
        Label = label;
        Folder = TestPaths.Dir("peer-" + label);
        var options = new LumioNodeOptions(Folder, Media, Displays, () => Inputs.Create(), () => Privacy.Create(), Clipboard)
        {
            Log = Log, Power = Power, GamepadAvailable = () => true, DiscoveryPort = discoveryPort,
            ControlPort = controlPort, MediaPort = mediaPort, Timings = timings ?? new Timings(),
        };
        if (discoveryPeers != null) options = options with { DiscoveryPeers = discoveryPeers };
        if (mediaTap != null) options = options with { MediaTap = mediaTap };
        if (speakerMute != null) options = options with { SpeakerMute = speakerMute };
        Node = new LumioNode(options);
        Node.Settings.DownloadFolder = Path.Combine(Folder, "downloads");
        Node.PairingRequested += r => { lock (_gate) _pairings.Add(r); _pairingSignal.Release(); };
        Node.Notice += m => { lock (_gate) _notices.Add(m); };
        Node.FileProgressed += p => { lock (_gate) _progress.Add(p); _progressSignal.Release(); };
        Node.HostChanged += () => Interlocked.Increment(ref HostChangedCount);
        Node.DevicesChanged += () => Interlocked.Increment(ref DeviceChangedCount);
    }

    public string Endpoint => "127.0.0.1:" + Node.ControlPort;
    public Task StartAsync() => Node.StartAsync();

    public string[] Notices { get { lock (_gate) return _notices.ToArray(); } }
    public FileProgress[] Progress { get { lock (_gate) return _progress.ToArray(); } }
    public int PairingCount { get { lock (_gate) return _pairings.Count; } }

    public async Task<PairingRequest> WaitPairingAsync(int timeoutMs = 8000)
    {
        if (!await _pairingSignal.WaitAsync(timeoutMs)) throw new TimeoutException($"{Label}: no pairing request within {timeoutMs} ms. Log:{Environment.NewLine}{Log.Tail()}");
        lock (_gate) return _pairings[^1];
    }

    public async Task<PairingRequest> ApprovePairingAsync(int timeoutMs = 8000)
    {
        var r = await WaitPairingAsync(timeoutMs);
        r.Answer.TrySetResult(true);
        return r;
    }

    public async Task<FileProgress> WaitProgressAsync(Func<FileProgress, bool> match, int timeoutMs = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int scanned = 0;
        while (true)
        {
            FileProgress[] snapshot;
            lock (_gate) snapshot = _progress.ToArray();
            for (; scanned < snapshot.Length; scanned++) if (match(snapshot[scanned])) return snapshot[scanned];
            int left = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (left <= 0) throw new TimeoutException($"{Label}: no matching file progress within {timeoutMs} ms. Seen: {string.Join(" | ", Progress.Select(p => $"{p.Name} {p.Done}/{p.Size} fin={p.Finished} err={p.Error}"))}");
            await _progressSignal.WaitAsync(Math.Min(left, 100));
        }
    }

    public string LogTail(int count = 30) => Log.Tail(count);

    public async Task<TestPeer> StartReturnAsync() { await StartAsync(); return this; }

    public async ValueTask DisposeAsync()
    {
        await Node.DisposeAsync();
    }
}

public sealed class WatchedSession : IAsyncDisposable
{
    readonly object _gate = new();
    readonly List<SessionStats> _stats = new();
    readonly List<CursorShape> _cursors = new();
    readonly List<string> _notices = new();
    readonly List<(int Pad, ushort Low, ushort High)> _rumbles = new();
    readonly List<SessionPhase> _phases = new();
    public IViewerSession Session { get; }
    public int Changed;

    public WatchedSession(IViewerSession session)
    {
        Session = session;
        _phases.Add(session.Phase);
        session.Changed += () => { lock (_gate) { Changed++; var p = Session.Phase; if (_phases[^1] != p) _phases.Add(p); } };
        session.StatsUpdated += s => { lock (_gate) _stats.Add(s); };
        session.CursorChanged += c => { lock (_gate) _cursors.Add(c); };
        session.Notice += n => { lock (_gate) _notices.Add(n); };
        session.Rumble += (p, l, h) => { lock (_gate) _rumbles.Add((p, l, h)); };
    }

    public SessionStats[] Stats() { lock (_gate) return _stats.ToArray(); }
    public string[] Notices() { lock (_gate) return _notices.ToArray(); }
    public CursorShape[] Cursors() { lock (_gate) return _cursors.ToArray(); }
    public (int Pad, ushort Low, ushort High)[] Rumbles() { lock (_gate) return _rumbles.ToArray(); }
    public SessionPhase[] Phases() { lock (_gate) return _phases.ToArray(); }
    public string DescribePhases() { lock (_gate) return string.Join(">", _phases); }

    public ValueTask DisposeAsync() => Session.DisposeAsync();
}

internal static class Flows
{
    public static StreamRequest Request(int fps = 30, bool audio = false, int width = 640, int height = 360, int bitrateKbps = 0, params VideoCodec[] codecs)
        => new(StreamMode.Mirror, null, width, height, fps, bitrateKbps, codecs.Length > 0 ? codecs : [VideoCodec.H264], audio);

    public static async Task<WatchedSession> StartSessionAsync(IViewerSession session, TestPeer host, bool approve = true, int timeoutMs = 15000)
    {
        var watch = new WatchedSession(session);
        PairingRequest r;
        try { r = await host.WaitPairingAsync(timeoutMs); }
        catch (TimeoutException)
        {
            throw new TimeoutException($"host never asked to pair; viewer phase {session.Phase} reason {session.EndReason}. Host log:{Environment.NewLine}{host.Log.Tail()}");
        }
        r.Answer.TrySetResult(approve);
        if (!approve)
        {
            await Check.Until(() => session.Phase == SessionPhase.Ended, timeoutMs, "viewer session ended after refusal");
            return watch;
        }
        try
        {
            await Check.Until(() => session.Phase == SessionPhase.Streaming, timeoutMs, "viewer streaming");
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException($"{e.Message}. Now phase {session.Phase}, reason {session.EndReason}, phases {watch.DescribePhases()}.{Environment.NewLine}{DescribeSession(session)}{Environment.NewLine}{DescribeHost(host)}{Environment.NewLine}Host log:{Environment.NewLine}{host.Log.Tail(40)}", e);
        }
        return watch;
    }

    static string Field(object? target, string name)
    {
        if (target == null) return "(null)";
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = target.GetType();
        var f = type.GetField(name, flags);
        object? value = f != null ? f.GetValue(target) : type.GetProperty(name, flags)?.GetValue(target);
        return value switch { null => "null", System.Collections.ICollection c => $"Count={c.Count}", _ => value.ToString() ?? "" };
    }

    static string Fields(object? target, params string[] names)
    {
        if (target == null) return "(null)";
        var parts = new List<string>();
        foreach (var n in names) parts.Add($"{n}={Field(target, n)}");
        return string.Join(", ", parts);
    }

    internal static string DescribeSession(IViewerSession session)
    {
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var type = typeof(LumioNode).Assembly.GetType("Lumio.Core.ViewerSession")!;
            var media = type.GetField("_media", flags)!.GetValue(session);
            var text = new System.Text.StringBuilder();
            text.Append("viewer media: ").Append(Fields(media, "VideoDatagrams", "ReceivedBytes", "LastSubmitTicks", "_stop", "_frameDeadline", "_scheduled", "_pictureSeen", "_fps", "_configured", "LastAudio"));
            if (media != null)
            {
                var mediaType = media.GetType();
                text.Append(", ready=").Append(Field(mediaType.GetField("_ready", flags)!.GetValue(media), "Count"));
                var frames = mediaType.GetField("_frames", flags)!.GetValue(media);
                text.AppendLine();
                text.Append("viewer frames: ").Append(Fields(frames, "_next", "_newest", "_end", "_any", "_waitKey", "_completeKeys", "_lastRequest", "_highSeq", "_rtt", "_frameTicks", "_lastDelivered", "_anySeq"));
                var snapshot = frames!.GetType().GetMethod("Snapshot", flags)!.Invoke(frames, null);
                text.Append("; totals: ").Append(snapshot);
                var rings = frames.GetType().GetField("_ring", flags)!.GetValue(frames) as Array;
                var states = new List<string>();
                if (rings != null)
                    for (int i = 0; i < rings.Length; i++)
                    {
                        var a = rings.GetValue(i);
                        if (a == null) continue;
                        var blocks = a.GetType().GetField("Blocks", flags)!.GetValue(a) as Array;
                        states.Add($"{Field(a, "Index")}:{Field(a, "State")} key={Field(a, "Key")} blocks={Field(a, "BlocksDone")}/{blocks?.Length} last={Field(a, "LastTicks")} rounds={Field(a, "Rounds")}");
                    }
                text.AppendLine();
                text.Append("viewer ring: ").Append(string.Join(" | ", states));
            }
            var presenter = session.Presenter;
            text.AppendLine();
            text.Append("viewer presenter: ").Append(Fields(presenter, "Submitted", "FirstFrameCount", "FailedSubmits", "MissingReference", "Corrupt", "ConfigureCount", "IsDisposed", "SubmitDelayMs"));
            return text.ToString();
        }
        catch (Exception e) { return "viewer state unreadable: " + e.Message; }
    }

    internal static string DescribeHost(TestPeer host)
    {
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var nodeType = typeof(LumioNode);
            var server = nodeType.GetField("_server", flags)!.GetValue(host.Node);
            var connection = server?.GetType().GetField("_active", flags)?.GetValue(server);
            var stream = connection?.GetType().GetField("_stream", flags)?.GetValue(connection);
            var text = new System.Text.StringBuilder();
            text.Append("host stream: ").Append(Fields(stream, "_viewerKnown", "_mediaRunning", "_opened", "_keyAsked", "_audioWanted", "_restarts"));
            if (stream != null)
            {
                var streamType = stream.GetType();
                var video = streamType.GetField("_video", flags)!.GetValue(stream);
                text.AppendLine();
                text.Append("host sender: ").Append(Fields(video, "FramesSent", "FramesDropped", "DatagramsRepeated", "Overflowed", "NextIndex", "_needKey", "_nextIndex", "_sentEnd", "_lastAsk", "_fecPercent"));
                text.Append(", queue=").Append(Field(streamType.GetField("_video", flags)!.GetValue(stream) is { } v ? v.GetType().GetField("_queue", flags)!.GetValue(v) : null, "Count"));
                text.Append(", kept=").Append(Field(video is { } vv ? vv.GetType().GetField("_kept", flags)!.GetValue(vv) : null, "Count"));
                var socket = streamType.GetField("_socket", flags)!.GetValue(stream);
                text.Append(", socket=").Append(Fields(socket, "SentBytes", "HasPeer", "Port"));
                var source = streamType.GetField("_source", flags)!.GetValue(stream);
                text.Append(", source=").Append(Fields(source, "IsStarted", "IsDisposed", "Emitted", "KeyRequests", "Format"));
            }
            text.AppendLine();
            text.Append($"host media: sources={host.Media.Sources.Count} active={host.Media.ActiveSources} emitted=[{string.Join(",", host.Media.Sources.Select(s => $"{s.Emitted}:{s.IsStarted}:{s.IsDisposed}"))}]");
            return text.ToString();
        }
        catch (Exception e) { return "host state unreadable: " + e.Message; }
    }

    public static async Task<WatchedSession> ConnectAsync(TestPeer viewer, TestPeer host, StreamRequest? request = null, bool approve = true, int timeoutMs = 15000)
    {
        var session = viewer.Node.Connect(host.Endpoint, request ?? Request());
        return await StartSessionAsync(session, host, approve, timeoutMs);
    }

    public static void CutControlLink(IViewerSession session, string reason = "connection cut by test")
    {
        var sessionType = session.GetType();
        var link = typeof(LumioNode).Assembly.GetType("Lumio.Core.ViewerSession");
        var field = (sessionType.GetField("_link", BindingFlags.Instance | BindingFlags.NonPublic) ?? link!.GetField("_link", BindingFlags.Instance | BindingFlags.NonPublic))!;
        var value = field.GetValue(session) as ControlLink;
        if (value == null) throw new InvalidOperationException("session has no open control link right now");
        value.Close(reason);
    }

    internal static ControlLink? PeekLink(IViewerSession session)
    {
        var field = session.GetType().GetField("_link", BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new Exception("no _link field");
        return field.GetValue(session) as ControlLink;
    }
}
