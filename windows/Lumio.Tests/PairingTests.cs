using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Lumio.Core;

namespace Lumio.Tests;

public static class PairingTests
{
    public static IEnumerable<TestCase> Cases => new[]
    {
        Test("pairing: fresh devices pair once with a matching code, then reconnect without asking", FreshPairThenReconnect),
        Test("pairing: refusal gives the viewer the host reason and stores nothing", Refusal),
        Test("pairing: three refusals from one address block it for the block period", RefusalBlock),
        Test("pairing: wrong commitment closes the connection without a request or a code", WrongCommitment),
        Test("pairing: a concurrent second pairing is refused and the first still succeeds", ConcurrentSecond),
        Test("pairing: an untrusted peer's session, input and file messages are dropped", UntrustedMessagesDropped),
        Test("pairing: a stored device whose certificate changed is refused", ChangedCertificate),
    };

    static TestCase Test(string name, Func<TestContext, Task> run, int timeoutMs = 25000) => new("pairing", name, run, timeoutMs);

    sealed class RawClient : IAsyncDisposable
    {
        public required DeviceIdentity Identity;
        public required ControlLink Link;
        public CaptureLog Log = new();

        public static async Task<RawClient> ConnectAsync(TestPeer host, string label)
        {
            var id = DeviceIdentity.LoadOrCreate(TestPaths.Dir("raw-id-" + label), new TraceLog());
            var cert = SslStreamCertificateContext.Create(id.Certificate, null, offline: true);
            var link = await ControlLink.ConnectAsync([new IPEndPoint(IPAddress.Loopback, host.Node.ControlPort)], cert, TimeSpan.FromSeconds(5), new TraceLog(), CancellationToken.None);
            return new RawClient { Identity = id, Link = link };
        }

        public void Hello(string purpose = "session", string name = "Raw peer")
        {
            Link.Post(new HelloMsg
            {
                V = 1, Id = DeviceIds.FromFingerprint(Identity.FingerprintBytes), Name = name, Kind = "pc",
                Os = "Windows", AppVersion = "1.0.0", Purpose = purpose,
            });
        }

        public async Task<Incoming?> ReadAsync(int ms = 5000)
        {
            using var cts = new CancellationTokenSource(ms);
            try { return await Link.ReadAsync(cts.Token); }
            catch (OperationCanceledException) { throw new TimeoutException("no control message arrived in time; log:" + Environment.NewLine + Log.Tail()); }
        }

        public async ValueTask DisposeAsync()
        {
            try { await Link.DisposeAsync(); } catch (Exception e) { Log.Error("raw", "dispose", e); }
        }
    }

    static async Task<bool> ClosesAsync(ControlLink link, int ms)
    {
        using var cts = new CancellationTokenSource(ms);
        try
        {
            while (true)
            {
                var m = await link.ReadAsync(cts.Token);
                if (m == null) return true;
            }
        }
        catch (LinkException) { return true; }
        catch (OperationCanceledException) { return false; }
    }

    static async Task<WelcomeMsg> HelloAsync(RawClient raw)
    {
        raw.Hello();
        var incoming = await raw.ReadAsync();
        return incoming?.Message as WelcomeMsg ?? throw new Exception("expected welcome, got " + incoming?.Message?.T);
    }

    public static async Task FreshPairThenReconnect(TestContext ctx)
    {
        await using var host = new TestPeer("pair-host");
        await using var viewer = new TestPeer("pair-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        string? codeSeen = null;
        var session = viewer.Node.Connect(host.Endpoint, Flows.Request());
        await using var watch = new WatchedSession(session);
        session.Changed += () => { var c = session.PairingCode; if (c != null) Volatile.Write(ref codeSeen, c); };

        var request = await host.WaitPairingAsync();
        await Check.Until(() => session.PairingCode != null, 3000, "viewer shows a pairing code");
        Check.True(Regex.IsMatch(session.PairingCode!, "^[0-9]{6}$"), "code is six digits: " + session.PairingCode);
        Check.Equal(request.Code, session.PairingCode);
        Check.Equal(request.DeviceName, viewer.Node.DeviceName);
        Check.Equal("127.0.0.1", request.Address);
        Check.Equal(SessionPhase.Pairing, session.Phase);
        request.Answer.TrySetResult(true);
        try { await Check.Until(() => session.Phase == SessionPhase.Streaming, 12000, "viewer streaming after approval"); }
        catch (TimeoutException e) { throw new TimeoutException($"{e.Message}. Now phase {session.Phase}, reason {session.EndReason}, phases {watch.DescribePhases()}. Host log:{Environment.NewLine}{host.Log.Tail(40)}", e); }
        Check.True(session.Device.Trusted, "viewer trusts the host");
        Check.Equal(host.Node.DeviceId, session.Device.Id);
        Check.Equal(host.Node.DeviceName, session.Device.Name);
        var stored = host.Node.Devices.FirstOrDefault(d => d.Id == viewer.Node.DeviceId);
        Check.True(stored != null && stored.Trusted, "host stored the viewer as trusted");
        Check.Equal(1, host.PairingCount);
        Check.True(Volatile.Read(ref codeSeen) is { Length: 6 }, "pairing code was visible while pairing");

        await watch.DisposeAsync();
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host listening after viewer left");

        int before = host.PairingCount;
        int hostEventsBefore = host.HostChangedCount;
        var second = viewer.Node.Connect(host.Endpoint, Flows.Request());
        await using var watch2 = new WatchedSession(second);
        try { await Check.Until(() => second.Phase == SessionPhase.Streaming, 12000, "second session streams"); }
        catch (TimeoutException e) { throw new TimeoutException($"{e.Message}. Now phase {second.Phase}, reason {second.EndReason}, phases {watch2.DescribePhases()}. Host log:{Environment.NewLine}{host.Log.Tail(40)}{Environment.NewLine}Viewer log:{Environment.NewLine}{viewer.Log.Tail(40)}", e); }
        Check.Equal(before, host.PairingCount);
        Check.True(watch2.Phases().All(p => p != SessionPhase.Pairing), "no pairing phase on reconnect: " + watch2.DescribePhases());
        Check.True(second.Device.Trusted);
        Check.True(host.HostChangedCount > hostEventsBefore);
        await watch2.DisposeAsync();
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host listening after second viewer left");
    }

    public static async Task Refusal(TestContext ctx)
    {
        await using var host = new TestPeer("refuse-host");
        await using var viewer = new TestPeer("refuse-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        var session = viewer.Node.Connect(host.Endpoint, Flows.Request());
        await using var watch = new WatchedSession(session);
        var request = await host.WaitPairingAsync();
        request.Answer.TrySetResult(false);
        await Check.Until(() => session.Phase == SessionPhase.Ended, 6000, "viewer ended after refusal");
        Check.Equal("对方拒绝了配对", session.EndReason);
        Check.False(session.Device.Trusted);
        Check.False(watch.Phases().Contains(SessionPhase.Streaming), "never streamed after refusal");
        Check.False(host.Node.Devices.Any(d => d.Id == viewer.Node.DeviceId), "host stored nothing after refusal");
        Check.Equal(0, host.Clipboard.Texts.Length);
        Check.Equal(0, host.Power.Calls.Length);
        Check.Equal(1, host.PairingCount);
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "host keeps listening after refusal");

        // The host's trust store must not know the viewer: a second attempt asks again.
        var again = viewer.Node.Connect(host.Endpoint, Flows.Request());
        await using var watch2 = new WatchedSession(again);
        var request2 = await host.WaitPairingAsync();
        Check.Equal(2, host.PairingCount);
        request2.Answer.TrySetResult(true);
        await Check.Until(() => again.Phase == SessionPhase.Streaming, 12000, "second attempt after refusal streams once approved");
    }

    public static async Task RefusalBlock(TestContext ctx)
    {
        await using var host = new TestPeer("block-host");
        await using var viewer = new TestPeer("block-viewer");
        await host.StartAsync();
        await viewer.StartAsync();
        for (int i = 0; i < 3; i++)
        {
            var session = viewer.Node.Connect(host.Endpoint, Flows.Request());
            await using var watch = new WatchedSession(session);
            var request = await host.WaitPairingAsync();
            request.Answer.TrySetResult(false);
            await Check.Until(() => session.Phase == SessionPhase.Ended, 6000, "refused session " + (i + 1) + " ends");
            Check.Equal("对方拒绝了配对", session.EndReason);
        }
        Check.Equal(3, host.PairingCount);
        var blocked = viewer.Node.Connect(host.Endpoint, Flows.Request());
        await using var blockedWatch = new WatchedSession(blocked);
        await Check.Until(() => blocked.Phase == SessionPhase.Ended, 6000, "blocked attempt ends");
        Check.True(blocked.EndReason != null && blocked.EndReason.Contains("尝试次数过多"), "blocked reason: " + blocked.EndReason);
        Check.Equal(3, host.PairingCount);
        Check.False(blocked.Device.Trusted);
    }

    public static async Task WrongCommitment(TestContext ctx)
    {
        await using var host = new TestPeer("commit-host");
        await host.StartAsync();
        await using var raw = await RawClient.ConnectAsync(host, "commit");
        var welcome = await HelloAsync(raw);
        Check.False(welcome.Trusted);
        Check.Equal(0, welcome.Displays.Count);
        Check.True(welcome.Caps == Wire.NoCaps, "untrusted welcome carries no capabilities");

        var viewed = new byte[32];
        var claimed = new byte[32];
        RandomNumberGenerator.Fill(viewed);
        RandomNumberGenerator.Fill(claimed);
        Check.False(claimed.AsSpan().SequenceEqual(viewed));
        raw.Link.Post(new PairMsg { Commit = Convert.ToBase64String(PairingCode.Commit(claimed)) });
        var first = await raw.ReadAsync();
        var nonce = first?.Message as PairNonceMsg ?? throw new Exception("expected pair nonce, got " + first?.Message?.T);
        Check.True(Wire.Base64(nonce.Nonce, 32) != null, "host nonce is 32 bytes base64");
        raw.Link.Post(new PairRevealMsg { Nonce = Convert.ToBase64String(viewed) });

        Check.True(await ClosesAsync(raw.Link, 5000), "host closes the connection on commitment mismatch");
        Check.Equal(0, host.PairingCount);
        Check.False(host.Node.Devices.Any(d => d.Id == DeviceIds.FromFingerprint(raw.Identity.FingerprintBytes) && d.Trusted));
        Check.True(host.Node.Host.Phase == HostPhase.Listening, "host remains available after the bad attempt");

        // The same host still pairs honestly with a fresh peer.
        await using var viewer = new TestPeer("commit-viewer");
        await viewer.StartAsync();
        await using var ok = await Flows.ConnectAsync(viewer, host);
        Check.Equal(SessionPhase.Streaming, ok.Session.Phase);
        Check.Equal(1, host.PairingCount);
    }

    public static async Task ConcurrentSecond(TestContext ctx)
    {
        await using var host = new TestPeer("concurrent-host");
        await using var first = new TestPeer("concurrent-first");
        await using var second = new TestPeer("concurrent-second");
        await host.StartAsync();
        await first.StartAsync();
        await second.StartAsync();

        var a = first.Node.Connect(host.Endpoint, Flows.Request());
        await using var watchA = new WatchedSession(a);
        var requestA = await host.WaitPairingAsync();

        var b = second.Node.Connect(host.Endpoint, Flows.Request());
        await using var watchB = new WatchedSession(b);
        await Check.Until(() => b.Phase == SessionPhase.Ended, 8000, "second concurrent pairing ends");
        Check.True(b.EndReason != null && b.EndReason.Contains("正在与另一台设备配对"), "second viewer reason: " + b.EndReason);
        Check.False(b.Device.Trusted);
        Check.Equal(1, host.PairingCount);
        Check.Equal(SessionPhase.Pairing, a.Phase);

        requestA.Answer.TrySetResult(true);
        await Check.Until(() => a.Phase == SessionPhase.Streaming, 12000, "first pairing completes after second was refused");
        Check.True(a.Device.Trusted);
        Check.Equal(1, host.PairingCount);
        Check.False(host.Node.Devices.Any(d => d.Id == second.Node.DeviceId));
        Check.Equal(SessionPhase.Ended, b.Phase);
    }

    public static async Task UntrustedMessagesDropped(TestContext ctx)
    {
        await using var host = new TestPeer("untrusted-host");
        await host.StartAsync();
        await using var raw = await RawClient.ConnectAsync(host, "untrusted");
        var welcome = await HelloAsync(raw);
        Check.False(welcome.Trusted);

        raw.Link.Post(new StartMsg { Mode = "mirror", Width = 640, Height = 360, Fps = 30, Codecs = ["h264"], Audio = true, MaxDatagram = 1400 });
        raw.Link.Post(new ClipMsg { Kind = "text", Text = "evil clipboard" });
        raw.Link.Post(new ClipImageMsg { TransferId = 7, Size = 16, Mime = "image/png" });
        raw.Link.Post(new TextMsg { Text = "type this" });
        raw.Link.Post(new PowerMsg { Action = "shutdown" });
        raw.Link.Post(new PrivacyMsg { On = true });
        raw.Link.Post(new StatsMsg { FramesOk = 100, ShardsTotal = 100 });
        raw.Link.Post(new IdrMsg { LastGood = 0 });
        raw.Link.Post(new SetMsg { BitrateKbps = 100000, Fps = 240, Audio = true });
        raw.Link.Post(new OfferMsg { TransferId = 1, Name = "evil.txt", Size = 10, Index = 0, Count = 1 });
        raw.Link.Post(new DoneMsg { TransferId = 1, Sha256 = new string('0', 64) });
        raw.Link.Post(new StopMsg());
        raw.Link.Post(new PingMsg { Id = 77, Us = 1 });

        var nonce = new byte[32];
        RandomNumberGenerator.Fill(nonce);
        raw.Link.Post(new PairMsg { Commit = Convert.ToBase64String(PairingCode.Commit(nonce)) });
        var incoming = await raw.ReadAsync();
        Check.True(incoming?.Message is PairNonceMsg, "the first answer after the junk is pair nonce, got " + (incoming?.Message?.T ?? "nothing"));
        Check.Equal(0, host.PairingCount);
        Check.Equal(0, host.Power.Calls.Length);
        Check.Equal(0, host.Clipboard.Texts.Length);
        Check.Equal(0, host.Media.Sources.Count);
        Check.Equal(0, host.Inputs.Sinks.Count);
        Check.Equal(0, host.Privacy.Created);
        Check.True(host.Node.Host.Phase == HostPhase.Listening, "no stream was started for the untrusted peer");

        raw.Link.Close("test done");
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 3000, "still listening after the raw peer left");
        Check.Equal(0, host.PairingCount);
    }

    public static async Task ChangedCertificate(TestContext ctx)
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        string trustedId;
        string trustedFingerprint;
        await using var viewer = new TestPeer("cert-viewer");
        await viewer.StartAsync();

        await using (var host = new TestPeer("cert-old", controlPort: port))
        {
            await host.StartAsync();
            Check.Equal(port, host.Node.ControlPort);
            trustedId = host.Node.DeviceId;
            await using var watch = await Flows.ConnectAsync(viewer, host);
            Check.True(watch.Session.Device.Trusted);
            trustedFingerprint = watch.Session.Device.Fingerprint;
            await watch.DisposeAsync();
            await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "first host listening");
        }

        var stored = viewer.Node.Devices.FirstOrDefault(d => d.Id == trustedId);
        Check.True(stored != null && stored.Trusted, "viewer remembers the first host");

        await using var impostor = new TestPeer("cert-new", controlPort: port);
        await impostor.StartAsync();
        Check.True(impostor.Node.DeviceId != trustedId, "different identity");
        var startedAt = DateTime.UtcNow;

        var session = viewer.Node.Connect(trustedId, Flows.Request());
        await using var watch2 = new WatchedSession(session);
        await Check.Until(() => session.Phase == SessionPhase.Ended, 8000, "connection to changed certificate ends");
        Check.True(session.EndReason != null && session.EndReason.Contains("身份与已配对的设备不一致"), "reason: " + session.EndReason);
        Check.Equal(0, impostor.PairingCount);
        Check.Equal(0, impostor.Media.Sources.Count);
        // The viewer ends the moment it sees the foreign certificate; the host notices the closed socket a little later.
        await Check.Until(() => impostor.Log.Lines.Any(l => l.Contains("TLS", StringComparison.OrdinalIgnoreCase) || l.Contains("certificate", StringComparison.OrdinalIgnoreCase) || l.Contains("refused", StringComparison.OrdinalIgnoreCase) || l.Contains("hello", StringComparison.OrdinalIgnoreCase)), 5000,
            "impostor log shows the connection was refused");
        var after = viewer.Node.Devices.FirstOrDefault(d => d.Id == trustedId);
        Check.True(after != null && after.Trusted && after.Fingerprint == trustedFingerprint, "stored trust is unchanged");
    }
}
