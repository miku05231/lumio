using System.Text;

namespace Lumio.App.Services;

/// <summary>Session-wide keyboard shortcuts. The text form is Ctrl+Alt+M style; one final key plus modifiers.</summary>
public static class Shortcuts
{
    public const uint ModAlt = 1, ModCtrl = 2, ModShift = 4, ModWin = 8;
    public const uint NoRepeat = 0x4000;

    public static readonly (string Action, string Label, string Default)[] All =
    [
        ("release", "释放鼠标", "Ctrl+Alt+Shift+Q"),
        ("fullscreen", "全屏", "Ctrl+Alt+F"),
        ("mute", "静音", "Ctrl+Alt+M"),
        ("small", "小窗模式", "Ctrl+Alt+S"),
        ("end", "断开连接", "Ctrl+Alt+E"),
        ("boss", "老板键（隐藏和恢复窗口）", "Ctrl+Alt+B"),
    ];

    public sealed record Parsed(uint Mods, uint Vk, string Text);

    public static Parsed? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return null;
        uint mods = 0, vk = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            string t = parts[i];
            if (t.Length == 0) return null;
            string low = t.ToLowerInvariant();
            bool last = i == parts.Length - 1;
            if (!last)
            {
                uint m = low switch { "ctrl" or "control" => ModCtrl, "alt" => ModAlt, "shift" => ModShift, "win" or "windows" => ModWin, _ => 0 };
                if (m == 0 || (mods & m) != 0 || vk != 0) return null;
                mods |= m;
                continue;
            }
            low = low.Replace(" ", "");
            if (low.Length == 1 && char.IsLetterOrDigit(low[0]))
            {
                char c = char.ToUpperInvariant(low[0]);
                vk = c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') ? (uint)c : 0;
            }
            else if (low.StartsWith('f') && int.TryParse(low[1..], out int n) && n is >= 1 and <= 24) vk = (uint)(0x70 + n - 1);
            else if (low is "space") vk = 0x20;
            else if (low is "tab") vk = 0x09;
            if (vk == 0 || i != parts.Length - 1) return null;
        }
        if (vk == 0 || mods == 0) return null;
        var sb = new StringBuilder();
        if ((mods & ModCtrl) != 0) sb.Append("Ctrl+");
        if ((mods & ModAlt) != 0) sb.Append("Alt+");
        if ((mods & ModShift) != 0) sb.Append("Shift+");
        if ((mods & ModWin) != 0) sb.Append("Win+");
        string name = vk is >= 0x70 and <= 0x87 ? "F" + (vk - 0x70 + 1) : vk == 0x20 ? "Space" : vk == 0x09 ? "Tab" : ((char)vk).ToString();
        return new(mods, vk, sb.Append(name).ToString());
    }

    /// <summary>Merges the stored text over the defaults. Unknown or broken entries fall back to their default.</summary>
    public static Dictionary<string, string> Current(IReadOnlyDictionary<string, string>? saved)
    {
        var result = new Dictionary<string, string>();
        foreach (var (action, _, def) in All)
            result[action] = Parse(saved != null && saved.TryGetValue(action, out var s) ? s : null)?.Text ?? def;
        return result;
    }

    /// <summary>Normalises every combo and refuses bad syntax or two actions on the same keys.</summary>
    public static bool TryNormalize(IReadOnlyDictionary<string, string> raw, out Dictionary<string, string> result, out string? error)
    {
        result = [];
        error = null;
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (action, label, _) in All)
        {
            if (!raw.TryGetValue(action, out var text) || Parse(text) is not { } p)
            {
                error = $"“{label}”的快捷键格式不对，请写成 Ctrl+Alt+一个按键。";
                return false;
            }
            if (p.Text == Reserved)
            {
                error = $"{Reserved} 固定用来关闭隐私屏，请给“{label}”换一个。";
                return false;
            }
            if (seen.TryGetValue(p.Text, out var other))
            {
                error = $"快捷键 {p.Text} 同时分给了“{other}”和“{label}”，请换一个。";
                return false;
            }
            seen[p.Text] = label;
            result[action] = p.Text;
        }
        return true;
    }

    /// <summary>Always lifts the privacy screen of this computer.</summary>
    public const string Reserved = "Ctrl+Alt+P";

    /// <summary>What the session windows of Lumio itself hold at the moment.</summary>
    internal static readonly List<string> Own = [];

    /// <summary>Asks Windows whether another program already owns this combo, then lets it go at once.</summary>
    public static bool IsFree(string text)
    {
        if (Parse(text) is not { } p) return false;
        if (Own.Contains(p.Text)) return true;
        const int probe = 0x7F7E;
        if (!Native.RegisterHotKey(0, probe, p.Mods | NoRepeat, p.Vk)) return false;
        Native.UnregisterHotKey(0, probe);
        return true;
    }
}
