using System.Runtime.InteropServices;
using Lumio.Media;

namespace Lumio.Bench;

/// <summary>The key that takes the privacy screen away: the rule by itself, then a real hook that gets one harmless key. Covers nothing.</summary>
internal static class PrivacyKeyCommand
{
    private sealed record Result(bool Ok, List<string> Failures, object Report) : IChecked;

    public static object Run(Options _)
    {
        var failures = new List<string>();
        void Rule(bool ok, string what) { if (!ok) failures.Add(what); }
        Rule(PrivacyKey.Lifts(0x104, 0x50, 0x20, true, true), "Ctrl+Alt+P pressed here lifts the covers");
        Rule(PrivacyKey.Lifts(0x100, 0x50, 0, true, true), "also as an ordinary key message");
        Rule(!PrivacyKey.Lifts(0x104, 0x50, 0x30, true, true), "not when a viewer sends it");
        Rule(!PrivacyKey.Lifts(0x105, 0x50, 0x80, true, true), "not when it is let go");
        Rule(!PrivacyKey.Lifts(0x100, 0x50, 0, true, false) && !PrivacyKey.Lifts(0x104, 0x50, 0, false, true), "not without both keys");
        Rule(!PrivacyKey.Lifts(0x104, 0x4F, 0, true, true), "no other key");

        int pressed = 0, seen = 0;
        bool active = false;
        using (var thread = new WindowThread("privacy key test", (_, _, _, _) => null, messageOnly: true))
        {
            PrivacyKey? key = null;
            thread.Invoke(() => { key = new PrivacyKey(() => Interlocked.Increment(ref pressed)); active = key.Active; });
            const byte f24 = 0x87;
            keybd_event(f24, 0, 0, 0);
            keybd_event(f24, 0, 2, 0);
            Thread.Sleep(100);
            // Again in front of all other hooks, and still there.
            thread.Invoke(() => { key!.ToFront(); active &= key.Active; });
            keybd_event(f24, 0, 0, 0);
            keybd_event(f24, 0, 2, 0);
            Thread.Sleep(100);
            thread.Invoke(() =>
            {
                key!.Note(0x100, 0xA2, 0); key.Note(0x104, 0xA4, 0x20);
                Rule(key.Ctrl && key.Alt, "Ctrl and Alt are known although nobody else heard of them");
                key.Note(0x101, 0xA2, 0x80); key.Note(0x101, 0xA4, 0x80);
                key.Note(0x100, 0xA3, 0x10);
                Rule(!key.Ctrl && !key.Alt, "and forgotten when they are let go; those of a viewer do not count");
            });
            thread.Invoke(() => { seen = key!.Seen; key.Dispose(); });
        }
        Rule(active, "the hook is set");
        Rule(seen == 4, $"the hook sees every key once ({seen})");
        Rule(pressed == 0, "another key does nothing");
        return new Result(failures.Count == 0, failures, new { active, seen, pressed });
    }

    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
}
