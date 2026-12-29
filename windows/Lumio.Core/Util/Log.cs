using System.Diagnostics;
using System.Text;

namespace Lumio.Core;

public enum LogLevel { Debug, Info, Warn, Error }

public interface ILog
{
    void Write(LogLevel level, string area, string message, Exception? error = null);
}

public static class LogExtensions
{
    public static void Debug(this ILog log, string area, string message) => log.Write(LogLevel.Debug, area, message);
    public static void Info(this ILog log, string area, string message) => log.Write(LogLevel.Info, area, message);
    public static void Warn(this ILog log, string area, string message, Exception? error = null) => log.Write(LogLevel.Warn, area, message, error);
    public static void Error(this ILog log, string area, string message, Exception? error = null) => log.Write(LogLevel.Error, area, message, error);

    /// <summary>Runs a cleanup or callback step whose failure must be recorded but must not stop the caller.</summary>
    public static void Guard(this ILog log, string area, string step, Action action)
    {
        try { action(); }
        catch (Exception e) { log.Write(LogLevel.Error, area, step + " failed", e); }
    }
}

public sealed class TraceLog : ILog
{
    public void Write(LogLevel level, string area, string message, Exception? error = null) =>
        Trace.WriteLine(LogFormat.Line(level, area, message, error));
}

/// <summary>Appends to one file and keeps one older file. Falls back to Trace when the disk refuses.</summary>
public sealed class FileLog : ILog, IDisposable
{
    const long MaxBytes = 2 << 20;
    readonly object _gate = new();
    readonly string _path;
    StreamWriter? _writer;
    bool _closed;

    public FileLog(string path) => _path = path;

    public LogLevel Minimum { get; set; } = LogLevel.Info;

    public void Write(LogLevel level, string area, string message, Exception? error = null)
    {
        if (level < Minimum) return;
        var line = LogFormat.Line(level, area, message, error);
        lock (_gate)
        {
            if (_closed) { Trace.WriteLine(line); return; }
            try
            {
                if (_writer == null) Open();
                else if (_writer.BaseStream.Length > MaxBytes) Roll();
                _writer!.WriteLine(line);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                Trace.WriteLine(line);
                Trace.WriteLine("log file: " + e.Message);
            }
        }
    }

    void Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    void Roll()
    {
        // Let go of the writer first: a failed flush must not leave a disposed writer behind for the next line.
        var old = _writer;
        _writer = null;
        old!.Dispose();
        File.Move(_path, _path + ".1", true);
        Open();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            var old = _writer;
            _writer = null;
            try { old?.Dispose(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.WriteLine("log file: " + e.Message); }
        }
    }
}

static class LogFormat
{
    public static string Line(LogLevel level, string area, string message, Exception? error)
    {
        var text = $"{DateTime.Now:MM-dd HH:mm:ss.fff} {level.ToString()[0]} [{area}] {message}";
        return error == null ? text : text + " | " + error;
    }
}

/// <summary>Lets a fault that can repeat per packet through once per second, with the number of repeats.</summary>
sealed class LogThrottle(ILog log, string area)
{
    long _next;
    int _suppressed;

    public void Warn(string message, Exception? error = null)
    {
        long now = Clock.Now, next = Volatile.Read(ref _next);
        if (now < next || Interlocked.CompareExchange(ref _next, now + Clock.Frequency, next) != next)
        {
            Interlocked.Increment(ref _suppressed);
            return;
        }
        int more = Interlocked.Exchange(ref _suppressed, 0);
        log.Warn(area, more > 0 ? $"{message} (+{more} similar)" : message, error);
    }
}
