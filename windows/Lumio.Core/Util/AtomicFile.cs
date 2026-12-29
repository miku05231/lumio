using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Lumio.Core;

static class AtomicFile
{
    /// <summary>The file holds either the old or the new content, never a part, even when power fails.</summary>
    public static void Write(string path, ReadOnlySpan<byte> data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                f.Write(data);
                f.Flush(true);
            }
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(temp, path, true); return; }
                // A virus scanner or a reader can hold the old file for a moment.
                catch (Exception e) when (attempt < 5 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(20 << attempt); }
            }
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    public static void WriteJson<T>(string path, T value, JsonTypeInfo<T> type) =>
        Write(path, JsonSerializer.SerializeToUtf8Bytes(value, type));

    /// <summary>Null when the file is missing. A damaged file is set aside and reported, so nothing is lost silently.</summary>
    public static T? ReadJson<T>(string path, JsonTypeInfo<T> type, ILog log) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize(File.ReadAllBytes(path), type); }
        catch (JsonException e)
        {
            log.Error("store", $"{Path.GetFileName(path)} is damaged, set aside as .bad", e);
            File.Move(path, path + ".bad", true);
            return null;
        }
    }
}
