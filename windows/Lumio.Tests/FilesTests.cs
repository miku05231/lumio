using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using Lumio.Core;

namespace Lumio.Tests;

/// <summary>A minimal trusted "file" connection that speaks the wire protocol directly, for hostile or interrupted cases.</summary>
internal sealed class RawFileLink : IAsyncDisposable
{
    public ControlLink Link { get; }
    RawFileLink(ControlLink link) => Link = link;

    public static async Task<RawFileLink> ConnectAsync(TestPeer host, TestPeer identityFrom)
    {
        var log = new CaptureLog();
        var identity = DeviceIdentity.LoadOrCreate(identityFrom.Folder, log);
        var context = SslStreamCertificateContext.Create(identity.Certificate, null, offline: true);
        var link = await ControlLink.ConnectAsync([new IPEndPoint(IPAddress.Loopback, host.Node.ControlPort)], context, TimeSpan.FromSeconds(5), log, CancellationToken.None);
        var raw = new RawFileLink(link);
        link.Post(new HelloMsg { V = 1, Id = identity.DeviceId, Name = "raw writer", Kind = "pc", Os = "Windows 11", AppVersion = "1.0", Purpose = "file" });
        var welcome = await raw.ReadAsync<WelcomeMsg>();
        Check.True(welcome.Trusted, "the raw file peer is a paired device");
        Check.True(welcome.Caps.Files, "the host accepts files");
        link.Trusted = true;
        return raw;
    }

    public Task Post(Msg message) => Link.SendAsync(message);
    public Task PostData(uint id, long offset, ReadOnlySpan<byte> data) => Link.SendDataAsync(id, offset, data);
    public void Cut() => Link.Close("cut by test");

    public async Task<T> ReadAsync<T>(int timeoutMs = 5000) where T : Msg
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        while (true)
        {
            Incoming? m;
            try { m = await Link.ReadAsync(cts.Token); }
            catch (OperationCanceledException) { throw new TimeoutException("no " + typeof(T).Name + " arrived from the host"); }
            if (m is not { } got) throw new Exception("the host closed the connection while a " + typeof(T).Name + " was expected");
            if (got.Message is T wanted) return wanted;
            if (got.Message is null) continue;
            throw new Exception($"expected {typeof(T).Name}, received {got.Message.T}: {System.Text.Json.JsonSerializer.Serialize(got.Message, got.Message.GetType())}");
        }
    }

    public ValueTask DisposeAsync() => Link.DisposeAsync();
}

internal static class FilesTests
{
    public static IEnumerable<TestCase> Cases => new[]
    {
        new TestCase("files", "files: an interrupted transfer resumes from the saved offset and lands identical", ResumeAfterCut, 30000),
        new TestCase("files", "files: a wrong hash is reported, the bad file is discarded, and a resend succeeds", HashMismatch, 30000),
        new TestCase("files", "files: dangerous names are reduced to plain file names inside the download folder", DangerousNames, 30000),
    };

    static async Task PairAsync(TestPeer viewer, TestPeer host)
    {
        await host.StartAsync();
        await viewer.StartAsync();
        await using (var warm = await Flows.ConnectAsync(viewer, host)) { }
        await Check.Until(() => host.Node.Host.Phase == HostPhase.Listening, 5000, "the host listens again after the warm-up session");
        Check.Equal(HostPhase.Listening, host.Node.Host.Phase, "no viewer is connected when the file test begins");
    }

    static string Sha256Hex(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    static async Task<RawFileLink> SendWholeAsync(RawFileLink raw, uint id, string name, byte[] content, string? sha = null, int index = 0, int count = 1)
    {
        await raw.Post(new OfferMsg { TransferId = id, Name = name, Size = content.Length, Index = index, Count = count });
        var accept = await raw.ReadAsync<AcceptMsg>();
        Check.Equal(id, accept.TransferId, "accept belongs to the offer");
        Check.Equal(0L, accept.Offset, "a new file starts at zero");
        await raw.PostData(id, 0, content);
        await raw.Post(new DoneMsg { TransferId = id, Sha256 = sha ?? Sha256Hex(content) });
        return raw;
    }

    static async Task ResumeAfterCut(TestContext ctx)
    {
        await using var host = new TestPeer("file-resume-host");
        await using var viewer = new TestPeer("file-resume-viewer");
        await PairAsync(viewer, host);

        string source = Path.Combine(TestPaths.Dir("resume-src"), "report.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        var content = new byte[200_000];
        new Rng(12345).NextBytes(content);
        await File.WriteAllBytesAsync(source, content);
        string download = Path.Combine(host.Folder, "downloads");
        string part = Path.Combine(download, "report.bin.part");

        await using (var raw = await RawFileLink.ConnectAsync(host, viewer))
        {
            await raw.Post(new OfferMsg { TransferId = 7, Name = "report.bin", Size = content.Length, Index = 0, Count = 1 });
            var accept = await raw.ReadAsync<AcceptMsg>();
            Check.Equal(7u, accept.TransferId, "accept matches the offer");
            Check.Equal(0L, accept.Offset, "nothing is saved yet");
            await raw.PostData(7, 0, content.AsSpan(0, 60_000));
            await Check.Until(() => File.Exists(part) && new FileInfo(part).Length == 60_000, 5000, "the first 60000 bytes reach the partial file");
            raw.Cut();
        }
        var interrupted = await host.WaitProgressAsync(p => p.Incoming && p.Finished && p.Name == "report.bin", 5000);
        Check.True(interrupted.Error != null, "the interrupted transfer is reported as failed");
        Check.Equal(60_000L, interrupted.Done, "60 percent... the saved amount is reported");
        Check.True(File.Exists(part), "the partial file is kept after the cut");
        Check.Equal(60_000L, new FileInfo(part).Length, "the partial file keeps its bytes");
        Check.False(File.Exists(Path.Combine(download, "report.bin")), "nothing is published before the hash is checked");

        int seenViewer = viewer.Progress.Length;
        await viewer.Node.SendFilesAsync(host.Node.DeviceId, [source], CancellationToken.None);
        await Check.Until(() => viewer.Progress.Skip(seenViewer).Any(p => p.Finished && !p.Incoming), 5000, "the sender reports the file finished");
        var sent = viewer.Progress.Skip(seenViewer).Last(p => p.Finished && !p.Incoming);
        Check.True(sent.Error == null, "the sender saw no error: " + sent.Error);
        var landed = await host.WaitProgressAsync(p => p.Incoming && p.Finished && p.Name == "report.bin" && p.Error == null, 5000);
        Check.True(landed.Path != null && File.Exists(landed.Path), "the whole file landed at " + landed.Path);
        Check.Equal(content.Length, (int)new FileInfo(landed.Path!).Length, "final size matches");
        Check.True(File.ReadAllBytes(landed.Path!).AsSpan().SequenceEqual(content), "the resumed file is byte-identical to the source");
        Check.False(File.Exists(part), "the partial file was renamed away");
        Check.True(host.Log.Lines.Any(l => l.Contains("continuing at 60000 of 200000")), "the host log records the resume offset: " + host.LogTail(10));
        ctx.Say($"resumed at 60000 of {content.Length}; first attempt reported done={interrupted.Done}");
    }

    static async Task HashMismatch(TestContext ctx)
    {
        await using var host = new TestPeer("file-hash-host");
        await using var viewer = new TestPeer("file-hash-viewer");
        await PairAsync(viewer, host);

        string name = "payload.dat";
        string download = Path.Combine(host.Folder, "downloads");
        var content = new byte[30_000];
        new Rng(777).NextBytes(content);

        await using (var raw = await RawFileLink.ConnectAsync(host, viewer))
        {
            await raw.Post(new OfferMsg { TransferId = 21, Name = name, Size = content.Length, Index = 0, Count = 1 });
            var accept = await raw.ReadAsync<AcceptMsg>();
            Check.Equal(21u, accept.TransferId, "accept matches");
            Check.Equal(0L, accept.Offset, "fresh partial file");
            await raw.PostData(21, 0, content);
            string wrong = Convert.ToHexString(SHA256.HashData("something else"u8)).ToLowerInvariant();
            await raw.Post(new DoneMsg { TransferId = 21, Sha256 = wrong });
            var failed = await raw.ReadAsync<FailedMsg>();
            Check.Equal("hash", failed.Code, "the receiver names the hash as the reason");
            Check.False(string.IsNullOrWhiteSpace(failed.Message), "the receiver explains the refusal");
        }

        var bad = await host.WaitProgressAsync(p => p.Incoming && p.Finished && p.Name == name && p.Error != null, 5000);
        Check.Equal((long)content.Length, bad.Done, "all bytes were counted before the verdict");
        Check.True(bad.Error!.Length > 0, "the error is described to the user");
        Check.False(File.Exists(Path.Combine(download, name)), "a file with a wrong hash is never published");
        Check.Equal(0, Directory.Exists(download) ? Directory.GetFiles(download, "*.part").Length : 0, "the discarded part is deleted, nothing is left to resume");

        string source = Path.Combine(TestPaths.Dir("hash-src"), name);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, content);
        int seenViewer = viewer.Progress.Length;
        await viewer.Node.SendFilesAsync(host.Node.DeviceId, [source], CancellationToken.None);
        await Check.Until(() => viewer.Progress.Skip(seenViewer).Any(p => p.Finished && !p.Incoming), 5000, "sender finished");
        var sent = viewer.Progress.Skip(seenViewer).Last(p => p.Finished && !p.Incoming);
        Check.True(sent.Error == null, "resend succeeded: " + sent.Error);
        var landed = await host.WaitProgressAsync(p => p.Incoming && p.Finished && p.Name == name && p.Error == null, 5000);
        Check.True(landed.Path != null && File.Exists(landed.Path), "the resent file is published");
        Check.True(File.ReadAllBytes(landed.Path!).AsSpan().SequenceEqual(content), "resent content matches");
        Check.Equal(0, Directory.GetFiles(download, "*.part").Length, "no partial file remains after success");
        ctx.Say($"hash refusal reported at done={bad.Done}, then clean resend landed");
    }

    static async Task DangerousNames(TestContext ctx)
    {
        await using var host = new TestPeer("file-name-host");
        await using var viewer = new TestPeer("file-name-viewer");
        await PairAsync(viewer, host);
        string download = Path.Combine(host.Folder, "downloads");
        string downloadFull = Path.GetFullPath(download);

        var cases = new (string Given, string Expected, string Body)[]
        {
            ("..\\..\\evil.txt", "evil.txt", "one"),
            ("C:\\Windows\\System32\\drivers\\etc\\hosts", "hosts", "two"),
            ("C:evil.txt", "C_evil.txt", "three"),
            ("CON", "_CON", "four"),
            ("con.txt", "_con.txt", "five"),
            ("NUL   ", "_NUL", "six"),
            ("trailing dots...", "trailing dots", "seven"),
            ("../../../../etc/passwd", "passwd", "eight"),
            ("..\\..\\evil.txt", "evil (2).txt", "nine"),
            ("a<b>c.txt", "a_b_c.txt", "ten"),
        };

        await using (var raw = await RawFileLink.ConnectAsync(host, viewer))
        {
            for (int i = 0; i < cases.Length; i++)
            {
                var body = Encoding.UTF8.GetBytes(cases[i].Body + " content " + i);
                uint id = (uint)(100 + i);
                await raw.Post(new OfferMsg { TransferId = id, Name = cases[i].Given, Size = body.Length, Index = i, Count = cases.Length });
                var accept = await raw.ReadAsync<AcceptMsg>();
                Check.Equal(id, accept.TransferId, "accept matches the offer for " + cases[i].Given);
                Check.Equal(0L, accept.Offset, "new file for " + cases[i].Given);
                await raw.PostData(id, 0, body);
                await raw.Post(new DoneMsg { TransferId = id, Sha256 = Sha256Hex(body) });
                var ok = await raw.ReadAsync<OkMsg>();
                Check.Equal(id, ok.TransferId, "ok matches the transfer for " + cases[i].Given);
            }
        }

        await Check.Until(() => host.Progress.Count(p => p.Incoming && p.Finished && p.Error == null) == cases.Length, 5000, "every hostile name is accepted under a safe name");
        var landed = host.Progress.Where(p => p.Incoming && p.Finished && p.Error == null).ToArray();
        Check.Equal(cases.Length, landed.Length, "one report per transfer");
        for (int i = 0; i < cases.Length; i++)
        {
            var p = landed[i];
            string? full = p.Path == null ? null : Path.GetFullPath(p.Path);
            string dir = full == null ? "" : Path.GetDirectoryName(full) ?? "";
            Check.True(full != null && File.Exists(full), "file exists for " + cases[i].Given);
            Check.Equal(cases[i].Expected, Path.GetFileName(full), "sanitised name for " + cases[i].Given);
            Check.True(string.Equals(dir, downloadFull, StringComparison.OrdinalIgnoreCase), $"{cases[i].Given} stays inside the download folder (got {full})");
            Check.True(File.ReadAllBytes(full!).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(cases[i].Body + " content " + i)), "content intact for " + cases[i].Given);
        }

        // Nothing escaped upwards: under the entire test area these names exist only in the downloads folder.
        string[] escaped = Directory.EnumerateFiles(TestPaths.Root, "*", SearchOption.AllDirectories)
            .Where(f => (Path.GetFileName(f) is "evil.txt" or "hosts" or "passwd") && !Path.GetFullPath(f).StartsWith(downloadFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Check.Equal(0, escaped.Length, "no traversal file was written outside the download folder: " + string.Join(", ", escaped));
        Check.Equal(2, Directory.GetFiles(download, "evil*.txt").Length, "the second evil.txt got a numbered name instead of overwriting");
        Check.Equal(0, Directory.GetFiles(download, "*.part").Length, "no partial files remain");
        ctx.Say($"{cases.Length} hostile names saved as: " + string.Join(", ", landed.Select(p => Path.GetFileName(p.Path))));
    }
}
