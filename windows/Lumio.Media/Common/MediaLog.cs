using System.Diagnostics;

namespace Lumio.Media;

public enum MediaLogLevel { Debug, Info, Warning, Error }

/// <summary>One place for everything the media engine has to report. The app may set <see cref="Sink"/>.</summary>
public static class MediaLog
{
    public static Action<MediaLogLevel, string>? Sink { get; set; }

    internal static void Debug(string text) => Write(MediaLogLevel.Debug, text);
    internal static void Info(string text) => Write(MediaLogLevel.Info, text);
    internal static void Warn(string text, Exception? error = null) => Write(MediaLogLevel.Warning, error == null ? text : $"{text}: {error.Message}");
    internal static void Error(string text, Exception? error = null) => Write(MediaLogLevel.Error, error == null ? text : $"{text}: {error}");

    private static void Write(MediaLogLevel level, string text)
    {
        var sink = Sink;
        if (sink != null) sink(level, text);
        else Trace.WriteLine($"[media {level}] {text}");
    }
}
