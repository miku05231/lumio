using System.Text;

namespace Lumio.Core;

/// <summary>Cleaning of text that comes from another device before it is shown or used.</summary>
static class TextRules
{
    /// <summary>One line, without control or text direction characters, cut to a length.</summary>
    public static string Clean(string? text, int max, string fallback = "")
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var b = new StringBuilder(Math.Min(text.Length, max));
        foreach (var rune in text.EnumerateRunes())
        {
            if (b.Length + rune.Utf16SequenceLength > max) break;
            if (Rune.IsControl(rune) || IsFormat(rune.Value) || rune.Value == 0xFFFD) continue;
            b.Append(rune.ToString());
        }
        var s = b.ToString().Trim();
        return s.Length == 0 ? fallback : s;
    }

    static bool IsFormat(int c) => c is >= 0x200B and <= 0x200F or >= 0x2028 and <= 0x202E or >= 0x2060 and <= 0x206F or 0xFEFF;

    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>A plain file name that is safe in any folder: no path, no stream name, no device name.</summary>
    public static string FileName(string? name)
    {
        name ??= "";
        int cut = name.LastIndexOfAny(['/', '\\']);
        if (cut >= 0) name = name[(cut + 1)..];
        var b = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || IsFormat(rune.Value) || rune.Value == 0xFFFD) continue;
            b.Append(rune.Value is '<' or '>' or ':' or '"' or '|' or '?' or '*' ? "_" : rune.ToString());
        }
        var s = b.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length == 0) return "文件";
        const int max = 180;
        if (s.Length > max)
        {
            var ext = Path.GetExtension(s);
            if (ext.Length > 20) ext = "";
            int keep = max - ext.Length;
            if (char.IsHighSurrogate(s[keep - 1])) keep--;
            s = s[..keep].TrimEnd('.', ' ') + ext;
        }
        int dot = s.IndexOf('.');
        if (Reserved.Contains((dot < 0 ? s : s[..dot]).TrimEnd())) s = "_" + s;
        return s;
    }
}
