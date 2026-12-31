using System.Buffers;
using FFmpeg.AutoGen;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>
/// Records a viewer session to fragmented MP4 files with one writer thread, pooled input buffers and a byte-bounded queue.
/// Video packets are copied as received; Opus packets become 48 kHz stereo AAC-LC.
/// </summary>
public sealed class SessionRecorder : IMediaRecorder
{
    private const long QueueLimitBytes = 64L * 1024 * 1024;
    internal const long MinFreeBytes = 500L * 1024 * 1024;
    private const string SlowDisk = "磁盘写入太慢，录像已停止";
    private const string DiskFull = "磁盘空间不足，录像已停止";
    private const string WriteFailed = "录像写入失败，录像已停止";

    private struct Entry
    {
        public byte[] Buffer;
        public int Length;
        public bool IsVideo;
        public bool IsAlive;
        public bool Key;
        public long Ticks;
        public VideoFormat Format;
        public uint Sequence;
    }

    private readonly record struct EarlyAudio(uint Sequence, byte[] Data, int Length, long Ticks);

    private readonly record struct HeldAudio(uint Sequence, byte[] Data, int Length, long Ticks);

    private sealed class RecorderDiskFullException : IOException
    {
    }

    private readonly string _file;
    private readonly Func<string, Stream>? _streamFactory;
    private readonly Func<long>? _freeBytes;
    private readonly object _gate = new();
    private readonly Queue<Entry> _queue = new();
    private readonly List<string> _files = new();
    private readonly Thread _writer;
    private readonly TaskCompletionSource<IReadOnlyList<string>> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<IReadOnlyList<string>>? _finish;
    private long _queuedBytes;
    private long _peakQueuedBytes;
    private bool _accepting = true;
    private bool _stopRequested;
    private bool _disposed;
    private string? _failedReason;
    private int _failedRaised;
    private long _bytes;
    private long _lengthTicks;
    private readonly long _tenMsTicks;
    private readonly long _holdMaxTicks;
    private readonly long _rolloverSlackTicks;
    private readonly long _earlyAudioGuardTicks;

    // Writer thread only.
    private RecorderSegment? _segment;
    private VideoFormat _segmentFormat;
    private byte[] _segmentKey = [];
    private Task _rewriting = Task.CompletedTask;
    private readonly List<string> _postponed = new();
    private bool _writing = true;

    private static readonly object RewriteTurn = new();
    private static int _recordings;
    /// <summary>The copy of a finished file must not fill the disk under a recording that still runs.</summary>
    private const long RewriteReserve = 4L * 1024 * 1024 * 1024;
    private long _segmentStartTick;
    private int _seenFragments;
    private long _finalizedBytes;
    private long _lastVideoTick = long.MinValue;
    private long _lastVideoNominal;
    private long _lastAnyTick = long.MinValue;
    private long _lengthStartTick = -1;
    private readonly Queue<EarlyAudio> _earlyAudio = new();
    private readonly Queue<HeldAudio> _heldAudio = new();
    private int _segmentCounter = 1;

    public SessionRecorder(string file) : this(file, null)
    {
    }

    /// <summary>For tests: <paramref name="streamFactory"/> replaces the file stream of each segment (for example a slow stream).</summary>
    internal SessionRecorder(string file, Func<string, Stream>? streamFactory, Func<long>? freeBytes = null)
    {
        if (string.IsNullOrWhiteSpace(file)) throw new ArgumentException("file must not be empty", nameof(file));
        _file = file;
        _streamFactory = streamFactory;
        _freeBytes = freeBytes;
        _tenMsTicks = (long)Math.Round(Clock.Frequency * 0.01);
        _holdMaxTicks = _tenMsTicks * 8;
        _rolloverSlackTicks = _tenMsTicks / 2;
        _earlyAudioGuardTicks = _tenMsTicks * 5 / 2;
        _writer = new Thread(WriterLoop) { IsBackground = true, Name = "Lumio.SessionRecorder" };
        Interlocked.Increment(ref _recordings);
        _writer.Start();
    }

    /// <summary>Finished files and the running file, in recording order.</summary>
    public IReadOnlyList<string> Files
    {
        get
        {
            lock (_gate) return _files.ToArray();
        }
    }

    /// <summary>Recorded length over all files.</summary>
    public TimeSpan Length
    {
        get
        {
            var ticks = Interlocked.Read(ref _lengthTicks);
            return TimeSpan.FromSeconds(ticks / (double)Clock.Frequency);
        }
    }

    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>Largest number of bytes waiting in the queue so far; used by the recorder bench.</summary>
    internal long PeakQueuedBytes => Interlocked.Read(ref _peakQueuedBytes);
    internal long PendingBytes
    {
        get
        {
            lock (_gate) return _queuedBytes;
        }
    }

    /// <summary>Called at most once when recording stops by itself. The reason is user-facing Simplified Chinese.</summary>
    public event Action<string>? Failed;

    public void Video(ReadOnlySpan<byte> frame, bool keyFrame, long ticks, VideoFormat format)
    {
        if (frame.IsEmpty || !_accepting) return;
        var buffer = ArrayPool<byte>.Shared.Rent(frame.Length);
        frame.CopyTo(buffer);
        var accepted = false;
        var overLimit = false;
        lock (_gate)
        {
            if (_accepting)
            {
                if (_queuedBytes + frame.Length > QueueLimitBytes)
                {
                    FailLocked(SlowDisk);
                    overLimit = true;
                }
                else
                {
                    _queue.Enqueue(new Entry
                    {
                        Buffer = buffer, Length = frame.Length, IsVideo = true, Key = keyFrame, Ticks = ticks, Format = format
                    });
                    _queuedBytes += frame.Length;
                    if (_queuedBytes > _peakQueuedBytes) _peakQueuedBytes = _queuedBytes;
                    accepted = true;
                    Monitor.Pulse(_gate);
                }
            }
        }

        if (overLimit) ScheduleFailed(SlowDisk);
        if (!accepted) ArrayPool<byte>.Shared.Return(buffer);
    }

    public void Audio(uint sequence, ReadOnlySpan<byte> opus, long ticks)
    {
        if (opus.IsEmpty || opus.Length > AudioFormat.MaxPacket || !_accepting) return;
        var buffer = ArrayPool<byte>.Shared.Rent(opus.Length);
        opus.CopyTo(buffer);
        var accepted = false;
        var overLimit = false;
        lock (_gate)
        {
            if (_accepting)
            {
                if (_queuedBytes + opus.Length > QueueLimitBytes)
                {
                    FailLocked(SlowDisk);
                    overLimit = true;
                }
                else
                {
                    _queue.Enqueue(new Entry
                    {
                        Buffer = buffer, Length = opus.Length, IsVideo = false, Ticks = ticks, Sequence = sequence
                    });
                    _queuedBytes += opus.Length;
                    if (_queuedBytes > _peakQueuedBytes) _peakQueuedBytes = _queuedBytes;
                    accepted = true;
                    Monitor.Pulse(_gate);
                }
            }
        }

        if (overLimit) ScheduleFailed(SlowDisk);
        if (!accepted) ArrayPool<byte>.Shared.Return(buffer);
    }

    public void Alive(long ticks)
    {
        lock (_gate)
        {
            if (!_accepting) return;
            _queue.Enqueue(new Entry { Buffer = [], IsAlive = true, Ticks = ticks });
            Monitor.Pulse(_gate);
        }
    }

    public Task<IReadOnlyList<string>> FinishAsync()
    {
        TaskCompletionSource<IReadOnlyList<string>>? tcs;
        Task<IReadOnlyList<string>> completedTask;
        lock (_gate)
        {
            if (_completed.Task.IsCompleted) return _completed.Task;
            if (_finish != null) return _finish.Task;
            if (_disposed)
            {
                _accepting = false;
                _stopRequested = true;
                Monitor.PulseAll(_gate);
            }

            tcs = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _finish = tcs;
            _accepting = false;
            _stopRequested = true;
            completedTask = _completed.Task;
            Monitor.PulseAll(_gate);
        }

        return tcs.Task;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed && _completed.Task.IsCompleted)
            {
                // Already stopped; nothing to wait for.
            }

            if (!_disposed)
            {
                _disposed = true;
                _accepting = false;
                _stopRequested = true;
                Monitor.PulseAll(_gate);
            }
        }

        if (Thread.CurrentThread.ManagedThreadId == _writer.ManagedThreadId) return;
        try
        {
            _completed.Task.Wait(1850);
        }
        catch (Exception)
        {
            // The writer reports failures through Failed and the completion result.
        }

        try
        {
            _writer.Join(80);
        }
        catch (Exception)
        {
        }
    }

    private void FailLocked(string reason)
    {
        _failedReason ??= reason;
        _accepting = false;
        Monitor.PulseAll(_gate);
    }

    private void ScheduleFailed(string reason)
    {
        if (Interlocked.Exchange(ref _failedRaised, 1) != 0) return;
        ThreadPool.QueueUserWorkItem(_ => RaiseFailed(reason));
    }

    private void RaiseFailed(string reason)
    {
        MediaLog.Warn("recorder stopped: " + reason);
        try
        {
            Failed?.Invoke(reason);
        }
        catch (Exception ex)
        {
            MediaLog.Warn("recorder Failed handler", ex);
        }
    }

    private void WriterLoop()
    {
        DeleteLeftovers();
        try
        {
            while (true)
            {
                var entry = default(Entry);
                var has = false;
                string? failure;
                lock (_gate)
                {
                    while (_queue.Count == 0 && !_stopRequested && _failedReason == null) Monitor.Wait(_gate);
                    failure = _failedReason;
                    if (failure == null && _queue.Count > 0)
                    {
                        entry = _queue.Dequeue();
                        _queuedBytes -= entry.Length;
                        has = true;
                    }
                }

                if (failure != null)
                {
                    StopWithFailure(failure);
                    return;
                }

                if (!has) break;
                try
                {
                    Process(entry);
                }
                catch (Exception ex)
                {
                    MediaLog.Warn("recorder: processing failed", ex);
                    FailWith(Classify(ex));
                    return;
                }
                finally
                {
                    if (!entry.IsAlive) ArrayPool<byte>.Shared.Return(entry.Buffer);
                }

                string? after;
                lock (_gate) after = _failedReason;
                if (after != null)
                {
                    StopWithFailure(after);
                    return;
                }
            }

            StopNormally();
        }
        catch (Exception ex)
        {
            try
            {
                FailWith(Classify(ex));
            }
            catch (Exception inner)
            {
                MediaLog.Error("recorder writer stopped", inner);
                CompleteWithFiles();
            }
        }
    }

    private void FailWith(string reason)
    {
        lock (_gate)
        {
            _failedReason ??= reason;
            _accepting = false;
        }

        StopWithFailure(reason);
    }

    private void StopWithFailure(string reason)
    {
        lock (_gate)
        {
            _failedReason ??= reason;
            _accepting = false;
        }

        var seg = _segment;
        _segment = null;
        if (seg != null)
        {
            var written = seg.BytesWritten;
            var flushed = seg.FlushedFragments;
            try
            {
                seg.Abort();
            }
            catch (Exception ex)
            {
                MediaLog.Warn("recorder abort", ex);
            }

            _finalizedBytes += written;
            if (flushed <= 0 || written <= 0)
            {
                TryDelete(seg.FilePath);
                lock (_gate) _files.Remove(seg.FilePath);
            }

            UpdateBytes();
        }

        DropQueued();
        DropEarlyAudio();
        DropHeldAudio();
        ScheduleFailed(reason);
        CompleteWithFiles();
    }

    private void StopNormally()
    {
        FlushHeldAudio(all: true);
        var seg = _segment;
        _segment = null;
        if (seg != null)
        {
            var endTick = ComputeEndTick();
            try
            {
                var result = seg.Finish(endTick);
                _finalizedBytes += result.Bytes;
                if (!result.HasMedia)
                {
                    TryDelete(result.Path);
                    lock (_gate) _files.Remove(result.Path);
                }
                else Rewrite(result.Path);
            }
            catch (Exception ex)
            {
                MediaLog.Warn("recorder: finishing failed", ex);
                var reason = Classify(ex);
                _finalizedBytes += seg.BytesWritten;
                if (seg.FlushedFragments <= 0 || seg.BytesWritten <= 0)
                {
                    TryDelete(seg.FilePath);
                    lock (_gate) _files.Remove(seg.FilePath);
                }

                UpdateBytes();
                DropQueued();
                DropEarlyAudio();
                DropHeldAudio();
                ScheduleFailed(reason);
                CompleteWithFiles();
                return;
            }

            UpdateBytes();
        }

        DropQueued();
        DropEarlyAudio();
        DropHeldAudio();
        CompleteWithFiles();
    }

    /// <summary>
    /// Rewrites a finished file on a thread of its own, one after the other. The writer goes on with the next file:
    /// an hour of video takes longer to copy than the queue can hold.
    /// </summary>
    private void Rewrite(string path)
    {
        var before = _rewriting;
        _rewriting = Task.Factory.StartNew(() =>
        {
            before.Wait();
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            if (!TryRewrite(path)) lock (_postponed) _postponed.Add(path);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>One file at a time over all recordings, so that each one sees what space is really left.</summary>
    private bool TryRewrite(string path)
    {
        lock (RewriteTurn)
        {
            var reserve = Volatile.Read(ref _recordings) > 0 ? RewriteReserve : 0;
            return RecorderSegment.TryRemux(path, (FreeBytes() ?? long.MaxValue) - reserve);
        }
    }

    /// <summary>This recording needs no more space.</summary>
    private void WritingEnds()
    {
        if (!_writing) return;
        _writing = false;
        Interlocked.Decrement(ref _recordings);
    }

    /// <summary>Copies that were not finished because the program or the computer stopped.</summary>
    private void DeleteLeftovers()
    {
        if (_streamFactory != null) return;
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(_file));
            if (folder == null || !Directory.Exists(folder)) return;
            foreach (var file in Directory.EnumerateFiles(Extended(folder), RecorderSegment.LeftoverPattern))
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                    // Another recording is working on it.
                }
            }
        }
        catch (Exception ex)
        {
            MediaLog.Debug("recorder: leftovers: " + ex.Message);
        }
    }

    private void CompleteWithFiles()
    {
        WritingEnds();
        try
        {
            _rewriting.Wait();
            string[] postponed;
            lock (_postponed) postponed = _postponed.ToArray();
            foreach (var path in postponed) TryRewrite(path);
        }
        catch (Exception ex)
        {
            MediaLog.Warn("recorder: rewriting", ex);
        }

        IReadOnlyList<string> files;
        lock (_gate)
        {
            _accepting = false;
            files = _files.ToArray();
        }

        _completed.TrySetResult(files);
        TaskCompletionSource<IReadOnlyList<string>>? finish;
        lock (_gate) finish = _finish;
        finish?.TrySetResult(files);
    }

    private void DropQueued()
    {
        lock (_gate)
        {
            while (_queue.Count > 0)
            {
                var e = _queue.Dequeue();
                if (!e.IsAlive) ArrayPool<byte>.Shared.Return(e.Buffer);
            }

            _queuedBytes = 0;
        }
    }

    private void DropEarlyAudio()
    {
        while (_earlyAudio.Count > 0)
        {
            var a = _earlyAudio.Dequeue();
            ArrayPool<byte>.Shared.Return(a.Data);
        }
    }

    private void DropHeldAudio()
    {
        while (_heldAudio.Count > 0)
        {
            var a = _heldAudio.Dequeue();
            ArrayPool<byte>.Shared.Return(a.Data);
        }
    }

    private void Process(in Entry e)
    {
        if (e.IsVideo) ProcessVideo(e);
        else if (!e.IsAlive) ProcessAudio(e);
        else if (_segment != null)
        {
            // The last picture lasts at least until now.
            if (e.Ticks > _lastAnyTick) _lastAnyTick = e.Ticks;
            FlushHeldAudio(all: false);
            UpdateLength();
        }
    }

    private static long NominalTicks(int fps) =>
        fps > 0 ? (long)Math.Round(Clock.Frequency / (double)fps) : (long)Math.Round(Clock.Frequency * 0.033);

    private void TouchVideo(long ticks, int fps)
    {
        _lastVideoTick = ticks;
        _lastVideoNominal = NominalTicks(fps);
        if (ticks > _lastAnyTick) _lastAnyTick = ticks;
        UpdateLength();
    }

    private void UpdateLength()
    {
        if (_lengthStartTick < 0) return;
        var end = _lastAnyTick;
        if (_lastVideoTick != long.MinValue)
        {
            var videoEnd = _lastVideoTick + _lastVideoNominal;
            if (videoEnd > end) end = videoEnd;
        }

        var length = end - _lengthStartTick;
        if (length > 0) Interlocked.Exchange(ref _lengthTicks, length);
    }

    private long ComputeEndTick()
    {
        var end = _lastAnyTick;
        if (_lastVideoTick != long.MinValue)
        {
            var videoEnd = _lastVideoTick + _lastVideoNominal;
            if (videoEnd > end) end = videoEnd;
        }

        return end < 0 ? 0 : end;
    }

    private void UpdateBytes()
    {
        Interlocked.Exchange(ref _bytes, _finalizedBytes + (_segment?.BytesWritten ?? 0));
    }

    private void CheckAfterWrite()
    {
        var segment = _segment;
        if (segment != null && segment.FlushedFragments != _seenFragments)
        {
            _seenFragments = segment.FlushedFragments;
            if (LowDiskSpace()) throw new RecorderDiskFullException();
        }

        UpdateBytes();
    }

    private void ProcessAudio(in Entry e)
    {
        if (_segment == null)
        {
            if (e.Ticks > _lastAnyTick) _lastAnyTick = e.Ticks;
            if (_earlyAudio.Count >= 24)
            {
                var old = _earlyAudio.Dequeue();
                ArrayPool<byte>.Shared.Return(old.Data);
            }

            var copy = ArrayPool<byte>.Shared.Rent(e.Length);
            e.Buffer.AsSpan(0, e.Length).CopyTo(copy);
            _earlyAudio.Enqueue(new EarlyAudio(e.Sequence, copy, e.Length, e.Ticks));
            return;
        }

        if (e.Ticks + _tenMsTicks * 5 < _segmentStartTick)
        {
            // Arrived far before the first picture of this segment and belongs to an earlier file.
            return;
        }

        if (e.Ticks > _lastAnyTick) _lastAnyTick = e.Ticks;
        // Audio may arrive ahead of the picture that decides which file it belongs to. Hold it until
        // a picture catches up (or a short real-time limit passes) so a size or codec change cuts cleanly.
        var heldCopy = ArrayPool<byte>.Shared.Rent(e.Length);
        e.Buffer.AsSpan(0, e.Length).CopyTo(heldCopy);
        _heldAudio.Enqueue(new HeldAudio(e.Sequence, heldCopy, e.Length, e.Ticks));
        FlushHeldAudio(all: false);
        UpdateLength();
    }

    private void ProcessVideo(in Entry e)
    {
        var frame = e.Buffer.AsSpan(0, e.Length);
        // Another graphics card or encoder at the same size brings its own parameter sets. The file holds one set only.
        byte[]? extradata = null;
        var fresh = e.Key && RecorderFormat.TryBuildExtradata(e.Format.Codec, frame, out extradata);
        // The size told with the picture is not asked: that message can come later than the picture itself.
        if (_segment != null && e.Format.Codec == _segmentFormat.Codec && (!fresh || RecorderFormat.DecodingKey(e.Format.Codec, frame).AsSpan().SequenceEqual(_segmentKey)))
        {
            _segment.AddVideo(frame, e.Key, e.Ticks);
            TouchVideo(e.Ticks, e.Format.Fps);
            FlushHeldAudio(all: false);
            CheckAfterWrite();
            return;
        }

        if (!e.Key) return;
        if (!fresh || extradata == null)
        {
            MediaLog.Debug("recorder: key frame without usable parameter sets skipped");
            return;
        }

        if (_segment != null)
        {
            // An audio packet covers the ten milliseconds before its arrival tick. Keep only sound
            // whose content ends before this picture (allowing a few milliseconds of jitter) in the old file.
            FlushHeldAudioUpTo(e.Ticks + _tenMsTicks - _rolloverSlackTicks);
            FinishCurrentSegment(e.Ticks);
        }

        if (!StartSegment(e, extradata)) return;
        _segment!.AddVideo(frame, true, e.Ticks);
        TouchVideo(e.Ticks, e.Format.Fps);
        FlushHeldAudio(all: false);
        CheckAfterWrite();
    }

    private void FlushHeldAudioUpTo(long maxTick)
    {
        while (_heldAudio.Count > 0)
        {
            var h = _heldAudio.Peek();
            if (h.Ticks > maxTick) break;
            _heldAudio.Dequeue();
            FlushHeld(h);
        }
    }

    private void FlushHeldAudio(bool all)
    {
        while (_heldAudio.Count > 0)
        {
            var h = _heldAudio.Peek();
            if (!all)
            {
                var behindVideo = _lastVideoTick != long.MinValue && h.Ticks <= _lastVideoTick;
                var stale = Clock.Now - h.Ticks >= _holdMaxTicks;
                if (!behindVideo && !stale) break;
            }

            _heldAudio.Dequeue();
            FlushHeld(h);
        }
    }

    private void FlushHeld(in HeldAudio h)
    {
        try
        {
            if (_segment != null) _segment.AddAudio(h.Sequence, h.Data.AsSpan(0, h.Length), h.Ticks);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(h.Data);
        }

        CheckAfterWrite();
        UpdateLength();
    }

    private bool StartSegment(in Entry e, byte[] extradata)
    {
        if (LowDiskSpace()) throw new RecorderDiskFullException();
        var path = NextPath();
        Stream stream;
        if (_streamFactory != null) stream = _streamFactory(path);
        else stream = new FileStream(Extended(path), FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, FileOptions.None);
        RecorderSegment segment;
        try
        {
            var format = RecorderFormat.TrySize(e.Format.Codec, e.Buffer.AsSpan(0, e.Length), out var width, out var height)
                ? e.Format with { Width = width, Height = height } : e.Format;
            segment = new RecorderSegment(path, format, e.Ticks, extradata, stream);
        }
        catch
        {
            try
            {
                stream.Dispose();
            }
            catch (Exception)
            {
            }

            if (_streamFactory == null) TryDelete(path);
            throw;
        }

        _segment = segment;
        _segmentFormat = e.Format;
        _segmentKey = RecorderFormat.DecodingKey(e.Format.Codec, e.Buffer.AsSpan(0, e.Length));
        _segmentStartTick = e.Ticks;
        _seenFragments = 0;
        if (_lengthStartTick < 0) _lengthStartTick = e.Ticks;
        lock (_gate) _files.Add(path);
        FlushEarlyAudio(e.Ticks);
        return true;
    }

    private void FlushEarlyAudio(long startTick)
    {
        while (_earlyAudio.Count > 0)
        {
            var a = _earlyAudio.Dequeue();
            try
            {
                // Keep sound that arrived just before the first key frame: it covers the first
                // milliseconds of the picture. Older sound belongs to the time before recording.
                if (a.Ticks > startTick - _earlyAudioGuardTicks)
                    _segment!.AddAudio(a.Sequence, a.Data.AsSpan(0, a.Length), a.Ticks);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(a.Data);
            }
        }

        CheckAfterWrite();
    }

    private void FinishCurrentSegment(long boundaryTick)
    {
        var seg = _segment;
        _segment = null;
        if (seg == null) return;
        if (boundaryTick < _lastAnyTick) boundaryTick = _lastAnyTick;
        try
        {
            var result = seg.Finish(boundaryTick);
            _finalizedBytes += result.Bytes;
            if (!result.HasMedia)
            {
                TryDelete(result.Path);
                lock (_gate) _files.Remove(result.Path);
            }
            else Rewrite(result.Path);
        }
        catch (Exception)
        {
            _finalizedBytes += seg.BytesWritten;
            if (seg.FlushedFragments <= 0 || seg.BytesWritten <= 0)
            {
                TryDelete(seg.FilePath);
                lock (_gate) _files.Remove(seg.FilePath);
            }

            UpdateBytes();
            throw;
        }

        UpdateBytes();
    }

    private string NextPath()
    {
        while (true)
        {
            var n = _segmentCounter++;
            string candidate;
            if (n == 1)
            {
                candidate = _file;
            }
            else
            {
                var ext = Path.GetExtension(_file);
                var dir = Path.GetDirectoryName(_file);
                var name = Path.GetFileNameWithoutExtension(_file);
                candidate = string.IsNullOrEmpty(dir) ? name + " (" + n + ")" + ext : Path.Combine(dir, name + " (" + n + ")" + ext);
            }

            bool used;
            lock (_gate) used = _files.Contains(candidate);
            if (!used && (n == 1 || _streamFactory != null || !File.Exists(Extended(candidate)))) return candidate;
        }
    }

    private bool LowDiskSpace() => FreeBytes() < MinFreeBytes;

    /// <summary>Free space where the recording goes, or null when it is not known.</summary>
    private long? FreeBytes()
    {
        if (_freeBytes != null) return _freeBytes();
        if (_streamFactory != null) return null;
        try
        {
            var full = Path.GetFullPath(_file);
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) full = full[4..];
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string Classify(Exception ex)
    {
        if (ex is RecorderDiskFullException) return DiskFull;
        if (LowDiskSpace()) return DiskFull;
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is IOException io)
            {
                var hr = io.HResult & 0xFFFF;
                if (hr == 0x70 || hr == 0x27 || hr == 0x6F) return DiskFull;
                var message = io.Message;
                if ((message.Contains("disk", StringComparison.OrdinalIgnoreCase) &&
                     (message.Contains("full", StringComparison.OrdinalIgnoreCase) || message.Contains("space", StringComparison.OrdinalIgnoreCase))) ||
                    message.Contains("not enough space", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("no space", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("磁盘空间不足") || message.Contains("磁盘已满") || message.Contains("空间不足"))
                    return DiskFull;
            }
            else if (e is FfmpegException ffmpegException)
            {
                // ENOSPC is 28 on most systems; Windows uses 112 (0x70) and 39 (0x27) for a full disk.
                if (ffmpegException.Code == ffmpeg.AVERROR(28) || ffmpegException.Code == ffmpeg.AVERROR(0x70) || ffmpegException.Code == ffmpeg.AVERROR(0x27))
                    return DiskFull;
            }
        }

        return WriteFailed;
    }

    private static string Extended(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + full[2..];
        return @"\\?\" + full;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(Extended(path));
        }
        catch (Exception ex)
        {
            MediaLog.Warn("recorder: cannot delete " + path, ex);
        }
    }
}
