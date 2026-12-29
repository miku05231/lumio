using System.Text;

namespace Lumio.App.Services;

/// <summary>Plain text log next to the app state, kept below 1 MB.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter? _writer;
    public static string? FilePath { get; private set; }

    public static void Open(string folder)
    {
        Directory.CreateDirectory(folder);
        FilePath = Path.Combine(folder, "app.log");
        var info = new FileInfo(FilePath);
        if (info.Exists && info.Length > 1 << 20) File.Move(FilePath, FilePath + ".1", true);
        _writer = new StreamWriter(new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
    }

    public static void Info(string text) => Write("info", text);
    public static void Warn(string text) => Write("warn", text);
    public static void Error(string what, Exception e) => Write("fail", $"{what}: {e}");

    private static void Write(string level, string text)
    {
        lock (Gate)
        {
            System.Diagnostics.Trace.WriteLine(text);
            _writer?.WriteLine($"{DateTime.Now:MM-dd HH:mm:ss.fff} {level} {text}");
        }
    }

    /// <summary>For tasks nobody awaits: a failure is written down instead of lost.</summary>
    public static async void Watch(this Task task, string what)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception e) { Error(what, e); }
    }
}
