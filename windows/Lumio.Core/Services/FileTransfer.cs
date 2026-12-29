using System.Buffers;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Lumio.Core;

/// <summary>Raises at most ten progress events per second for one file, and always the last one.</summary>
sealed class ProgressReporter(Action<FileProgress> raise, string id, string name, long size, bool incoming)
{
    long _last;

    public void Report(long done)
    {
        if (Clock.Now - _last < Clock.FromMs(100)) return;
        _last = Clock.Now;
        raise(new FileProgress(id, name, done, size, incoming, false, null, null));
    }

    public void Finish(string? path) => raise(new FileProgress(id, name, size, size, incoming, true, null, path));
    public void Fail(long done, string error) => raise(new FileProgress(id, name, done, size, incoming, true, error, null));
}

/// <summary>A file could not be sent for a reason that another try would not change.</summary>
sealed class FileRefusedException(string message) : Exception(message);

/// <summary>Sends files over one trusted "file" connection (PROTOCOL.md 3.4).</summary>
sealed class FileSender : IDisposable
{
    readonly ControlLink _link;
    readonly Action<FileProgress> _progress;
    // Only real answers are kept, and only a few: a peer that floods messages cannot grow this without bound.
    readonly Channel<Msg> _answers = Channel.CreateBounded<Msg>(new BoundedChannelOptions(8)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite,
    });
    readonly CancellationTokenSource _stop = new();
    uint _transfer;

    public FileSender(ControlLink link, Action<FileProgress> progress)
    {
        _link = link;
        _progress = progress;
        _ = Task.Run(ReadAsync);
    }

    // Reads all the time, so that pings are answered and a refusal in the middle of a file is noticed.
    async Task ReadAsync()
    {
        try
        {
            while (await _link.ReadAsync(_stop.Token).ConfigureAwait(false) is { } m)
                if (m.Message is AcceptMsg or RefuseMsg or OkMsg or FailedMsg) _answers.Writer.TryWrite(m.Message);
            _answers.Writer.TryComplete(new LinkException("connection closed by the peer"));
        }
        catch (Exception e) { _answers.Writer.TryComplete(e as LinkException ?? new LinkException("connection lost", e)); }
    }

    async Task<Msg> AnswerAsync(uint id, CancellationToken ct)
    {
        while (true)
        {
            Msg m;
            try { m = await _answers.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromMinutes(5), ct).ConfigureAwait(false); }
            catch (ChannelClosedException e) { throw e.InnerException as LinkException ?? new LinkException("connection lost", e); }
            catch (TimeoutException e) { throw new LinkException("no answer", e); }
            if (Fits(m, id)) return m;
        }
    }

    static bool Fits(Msg m, uint id) => m switch
    {
        AcceptMsg a => a.TransferId == id,
        RefuseMsg r => r.TransferId == id || r.TransferId == 0,
        OkMsg o => o.TransferId == id || o.TransferId == 0,
        FailedMsg => true,
        _ => false,
    };

    static FileRefusedException Refused(Msg m) => new(m switch
    {
        RefuseMsg { Reason: { Length: > 0 } r } => TextRules.Clean(r, 200),
        FailedMsg { Message: { Length: > 0 } f } => TextRules.Clean(f, 200),
        _ => "对方没有接收这个文件",
    });

    public async Task SendAsync(string path, string progressId, int index, int count, CancellationToken ct)
    {
        // One full repeat when the receiver finds a wrong hash: its partial file was from another version.
        for (int attempt = 0; ; attempt++)
            if (await TrySendAsync(path, progressId, index, count, attempt > 0, ct).ConfigureAwait(false)) return;
    }

    async Task<bool> TrySendAsync(string path, string progressId, int index, int count, bool last, CancellationToken ct)
    {
        uint id = ++_transfer;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long size = file.Length;
        var name = Path.GetFileName(path);
        var progress = new ProgressReporter(_progress, progressId, name, size, false);
        progress.Report(0);

        await _link.SendAsync(new OfferMsg { TransferId = id, Name = name, Size = size, Index = index, Count = count }).ConfigureAwait(false);
        var reply = await AnswerAsync(id, ct).ConfigureAwait(false);
        if (reply is not AcceptMsg accept) throw Refused(reply);
        if (accept.Offset < 0 || accept.Offset > size) throw new LinkException("offset out of range");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(ControlLink.DataChunk);
        try
        {
            var pending = Task.CompletedTask;
            long at = 0;
            while (at < size)
            {
                // The part that the receiver already has is only hashed.
                int want = (int)Math.Min(ControlLink.DataChunk, (at < accept.Offset ? accept.Offset : size) - at);
                int n = await file.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                if (n == 0) throw new FileRefusedException("文件在传输过程中被修改");
                hash.AppendData(buffer, 0, n);
                if (at >= accept.Offset)
                {
                    await pending.ConfigureAwait(false);
                    pending = _link.SendDataAsync(id, at, buffer.AsSpan(0, n));
                    if (_answers.Reader.TryRead(out var early) && Fits(early, id)) throw Refused(early);
                }
                at += n;
                progress.Report(at);
            }
            await pending.ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        await _link.SendAsync(new DoneMsg { TransferId = id, Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() }).ConfigureAwait(false);
        var answer = await AnswerAsync(id, ct).ConfigureAwait(false);
        if (answer is OkMsg) { progress.Finish(path); return true; }
        if (!last && answer is FailedMsg { Code: "hash" }) return false;
        throw Refused(answer);
    }

    public void Dispose() => _stop.Cancel();
}

/// <summary>Receives files on one trusted "file" connection. The peer chooses nothing but the plain name.</summary>
sealed class FileReceiver(ControlLink link, string fingerprint, PartIndex parts, Func<string> folder, Func<bool> allowed,
    Action<FileProgress> progress, ILog log)
{
    const long MaxSize = 1L << 44;

    sealed class Current : IDisposable
    {
        public required uint Id;
        public required string Name;
        public required long Size;
        public required PartEntry Part;
        public required FileStream File;
        public required ProgressReporter Progress;
        public readonly IncrementalHash Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long Done;
        public void Dispose() { File.Dispose(); Hash.Dispose(); }
    }

    Current? _current;

    public async Task RunAsync(Func<Task<Incoming?>> next, CancellationToken ct)
    {
        string? error = "传输中断，下次发送同一文件时会继续";
        try
        {
            while (await next().ConfigureAwait(false) is { } m)
            {
                if (!allowed()) { Abandon("文件接收已关闭"); link.Post(new RefuseMsg { Reason = "对方关闭了文件接收" }); return; }
                switch (m.Message)
                {
                    case null: await DataAsync(m, ct).ConfigureAwait(false); break;
                    case OfferMsg o: await OfferAsync(o, ct).ConfigureAwait(false); break;
                    case DoneMsg d: Finish(d); break;
                }
            }
        }
        catch (Exception e) when (e is IOException and not LinkException or UnauthorizedAccessException)
        {
            log.Warn("files", "receiving failed", e);
            error = "无法写入文件：" + e.Message;
            link.Post(new FailedMsg { Code = "write", Message = "对方无法写入文件" });
        }
        finally { Abandon(error); }
    }

    void Refuse(uint id, string reason) => link.Post(new RefuseMsg { TransferId = id, Reason = reason });

    async Task OfferAsync(OfferMsg o, CancellationToken ct)
    {
        if (_current != null) throw new LinkException("offer during a transfer");
        if (o.Size is < 0 or > MaxSize || o.Count is < 0 or > 1_000_000 || o.Index < 0) throw new LinkException("offer out of range");
        var name = TextRules.FileName(o.Name);
        var target = folder();
        Directory.CreateDirectory(target);

        var part = parts.Claim(fingerprint, name, o.Size);
        FileStream file;
        if (part != null)
        {
            try { file = new FileStream(part.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.Asynchronous); }
            catch { parts.Release(part, false); throw; }
        }
        else
        {
            (file, var path) = CreatePart(target, name);
            part = parts.Add(path, fingerprint, name, o.Size);
        }
        var c = new Current
        {
            Id = o.TransferId, Name = name, Size = o.Size, Part = part, File = file,
            Progress = new ProgressReporter(progress, Guid.NewGuid().ToString("N"), name, o.Size, true),
        };
        _current = c;
        if (file.Length > o.Size) file.SetLength(0);

        // A network folder has no drive letter; there a full disk shows when writing.
        var root = Path.GetPathRoot(Path.GetFullPath(target))!;
        if (root.Length == 3 && o.Size - file.Length > new DriveInfo(root).AvailableFreeSpace - (64 << 20))
        {
            Refuse(o.TransferId, "对方的磁盘空间不足");
            Abandon("磁盘空间不足");
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            int n;
            while ((n = await file.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0) { c.Hash.AppendData(buffer, 0, n); c.Done += n; }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        if (c.Done > 0) log.Info("files", $"continuing at {c.Done} of {c.Size}");
        link.Post(new AcceptMsg { TransferId = o.TransferId, Offset = c.Done });
        c.Progress.Report(c.Done);
    }

    static (FileStream, string) CreatePart(string folder, string name)
    {
        for (int i = 1; ; i++)
        {
            var path = Path.Combine(folder, Numbered(name, i) + ".part");
            try { return (new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.Asynchronous), path); }
            catch (IOException) when (File.Exists(path) && i < 10_000) { }
        }
    }

    static string Numbered(string name, int i) =>
        i == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}";

    async Task DataAsync(Incoming m, CancellationToken ct)
    {
        if (_current is not { } c || m.TransferId != c.Id) return; // still on the way after a refusal
        if (m.Offset != c.Done || m.Data.Length > c.Size - c.Done) throw new LinkException("file data out of order");
        await c.File.WriteAsync(m.Data, ct).ConfigureAwait(false);
        c.Hash.AppendData(m.Data.Span);
        c.Done += m.Data.Length;
        c.Progress.Report(c.Done);
    }

    void Finish(DoneMsg d)
    {
        if (_current is not { } c || d.TransferId != c.Id) return;
        if (c.Done != c.Size) throw new LinkException("file ended early");
        var sha = Convert.ToHexString(c.Hash.GetHashAndReset());
        c.File.Flush(true);
        c.Dispose();
        _current = null;
        if (!string.Equals(sha, d.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(c.Part.Path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Warn("files", "a rejected file could not be deleted", e);
            }
            finally
            {
                // Whatever the disk says, the transfer is over: a part must never stay claimed forever.
                parts.Release(c.Part, true);
                c.Progress.Fail(c.Done, "校验不一致，文件已丢弃");
                link.Post(new FailedMsg { Code = "hash", Message = "文件校验不一致" });
            }
            return;
        }
        var folderPath = Path.GetDirectoryName(c.Part.Path)!;
        string final;
        try
        {
            for (int i = 1; ; i++)
            {
                final = Path.Combine(folderPath, Numbered(c.Name, i));
                // Move without overwrite is the test and the act in one step.
                try { File.Move(c.Part.Path, final, false); break; }
                catch (IOException) when ((File.Exists(final) || Directory.Exists(final)) && i < 10_000) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The complete part stays where it is and may be offered again; nothing was overwritten.
            log.Warn("files", "a received file could not be put in place", e);
            parts.Release(c.Part, false);
            c.Progress.Fail(c.Done, "无法保存文件：" + e.Message);
            link.Post(new FailedMsg { Code = "write", Message = "对方无法保存文件" });
            return;
        }
        parts.Release(c.Part, true);
        link.Post(new OkMsg { TransferId = c.Id });
        c.Progress.Finish(final);
    }

    /// <summary>Closes an unfinished file. Its content stays for the next try, unless there is none.</summary>
    void Abandon(string? error)
    {
        if (_current is not { } c) return;
        _current = null;
        c.Dispose();
        bool empty = c.Done == 0;
        if (empty) log.Guard("files", "deleting an empty partial file", () => File.Delete(c.Part.Path));
        parts.Release(c.Part, empty);
        c.Progress.Fail(c.Done, error ?? "传输中断");
    }
}
