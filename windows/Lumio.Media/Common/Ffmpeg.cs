using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace Lumio.Media;

/// <summary>Locates the FFmpeg libraries and turns their log and error codes into ours.</summary>
internal static unsafe class Ffmpeg
{
    public static readonly int Again = ffmpeg.AVERROR(ffmpeg.EAGAIN);
    private static readonly object Gate = new();
    private static av_log_set_callback_callback? _log;
    private static bool _ready;

    public static void Load()
    {
        if (Volatile.Read(ref _ready)) return;
        lock (Gate)
        {
            if (_ready) return;
            var folder = new[]
            {
                Environment.GetEnvironmentVariable("LUMIO_FFMPEG"),
                Path.Combine(AppContext.BaseDirectory, "ffmpeg"),
                AppContext.BaseDirectory
            }.FirstOrDefault(f => !string.IsNullOrEmpty(f) && File.Exists(Path.Combine(f, "avcodec-62.dll")))
                ?? throw new DllNotFoundException("缺少 FFmpeg 组件（ffmpeg\\avcodec-62.dll）");

            // avcodec depends on swresample and avutil next to it, so load them in order by full path.
            foreach (var dll in new[] { "avutil-60.dll", "swresample-6.dll", "avcodec-62.dll" })
                NativeLibrary.Load(Path.Combine(folder, dll));
            ffmpeg.RootPath = folder;
            DynamicallyLoadedBindings.Initialize();

            _log = OnLog;
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_WARNING);
            ffmpeg.av_log_set_callback(_log);
            Volatile.Write(ref _ready, true);
        }
    }

    public static void Check(int code, string what)
    {
        if (code < 0) throw new FfmpegException(code, what);
    }

    public static string Text(int code)
    {
        var buffer = stackalloc byte[256];
        ffmpeg.av_strerror(code, buffer, 256);
        return Marshal.PtrToStringUTF8((IntPtr)buffer) ?? code.ToString();
    }

    private static void OnLog(void* context, int level, string format, byte* args)
    {
        if (level > ffmpeg.av_log_get_level()) return;
        var line = stackalloc byte[1024];
        var prefix = 1;
        ffmpeg.av_log_format_line(context, level, format, args, line, 1024, &prefix);
        var text = Marshal.PtrToStringUTF8((IntPtr)line)?.TrimEnd();
        if (!string.IsNullOrEmpty(text)) MediaLog.Debug("ffmpeg: " + text);
    }
}

internal sealed class FfmpegException(int code, string what) : Exception($"{what}: {Ffmpeg.Text(code)}")
{
    public int Code { get; } = code;
}
