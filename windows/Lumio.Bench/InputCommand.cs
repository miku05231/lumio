using System.Collections.Concurrent;
using System.Text;
using Lumio.Core;
using Lumio.Media;

namespace Lumio.Bench;

/// <summary>Sends input only into a window that this command has made and that has the focus, then puts the pointer back.</summary>
internal static class InputCommand
{
    private sealed record Result(bool Ok, List<string> Failures, object Report) : IChecked;

    public static object Run(Options o)
    {
        // Windows hands a DPI-unaware thread virtualised pixels: on a 125 % display the pointer reads 2048x1152
        // here while the window and its real coordinates are 2560x1440. Compare in the same real pixels.
        using var dpi = new DpiScope();
        var failures = new List<string>();
        var display = DisplayCatalog.Read()[0].Info;
        var keys = new ConcurrentQueue<(uint Message, int Vk, int Scan, bool Extended)>();
        var text = new StringBuilder();
        var moves = new ConcurrentQueue<(int X, int Y)>();
        var buttons = new ConcurrentQueue<uint>();
        var wheels = new ConcurrentQueue<int>();
        var touches = new ConcurrentQueue<(uint Message, uint Id, int X, int Y)>();
        const int width = 420, height = 260;
        int left = display.Left + (display.Width - width) / 2, top = display.Top + (display.Height - height) / 2;

        nint window = 0;
        using var host = new WindowThread("bench input", (_, _, _, _) => null, false);
        nint? OnMessage(nint w, uint m, nuint wp, nint lp)
        {
            switch (m)
            {
                case 0x100 or 0x101 or 0x104 or 0x105:
                    keys.Enqueue((m, (int)wp, (int)(lp >> 16) & 0xFF, (lp & 0x1000000) != 0));
                    return m is 0x100 or 0x101 ? null : 0;
                case 0x102: lock (text) text.Append((char)wp); return 0;
                case 0x200: moves.Enqueue(((short)lp, (short)(lp >> 16))); return 0;
                case >= 0x201 and <= 0x20D when m is not (0x20A or 0x20E): buttons.Enqueue(m); return 0;
                case 0x20A or 0x20E: wheels.Enqueue((short)(wp >> 16)); return 0;
                case 0x245 or 0x246 or 0x247: touches.Enqueue((m, (uint)wp & 0xFFFF, (short)lp, (short)(lp >> 16))); return 0;
                default: return null;
            }
        }

        Win.GetCursorPos(out var home);
        host.Invoke(() =>
        {
            window = WindowThread.CreateWindow(0x8 | 0x80, 0x90C80000 /* visible, caption */, left, top, width, height, 0, OnMessage);
            // A plain window is what this command checks. With an input method (IME) attached the system turns
            // injected letters into composition text (WM_KEYDOWN with VK_PACKET), exactly as it would real ones.
            Win.ImmAssociateContextEx(window, 0, 0);
            Win.Focus(window);
        });
        Thread.Sleep(250);
        bool Focused() => Win.GetForegroundWindow() == window;
        if (!Focused())
        {
            host.Invoke(() => Win.DestroyWindow(window));
            return new Result(false, ["the test window did not get the focus, nothing was sent"], new { });
        }

        var report = new Dictionary<string, object>();
        var captured = new ConcurrentQueue<(int Vk, int Scan, bool Down)>();
        using var sink = new InputSink();
        try
        {
            sink.SetTarget(display);
            void Check(bool good, string what) { if (!good) failures.Add(what); }
            void Guard() { if (!Focused()) throw new OperationCanceledException("the focus went away, stopped"); }

            // Pointer: exact pixels all over the window.
            var wrong = 0;
            for (var i = 0; i < 40; i++)
            {
                Guard();
                int x = left + 20 + i * 9, y = top + 60 + i * 4;
                sink.PointerAbsolute((x - display.Left + 0.5) / display.Width, (y - display.Top + 0.5) / display.Height);
                Thread.Sleep(3);
                Win.GetCursorPos(out var at);
                if (at.X != x || at.Y != y) wrong++;
            }

            Check(wrong == 0, $"{wrong} of 40 pointer positions are off");
            sink.PointerRelative(-5, 3);
            Guard();
            sink.Button(1, true);
            sink.Button(1, false);
            sink.Button(3, true);
            sink.Button(3, false);
            sink.Button(5, true);
            sink.Button(5, false);
            sink.Wheel(-120, 0);
            sink.Wheel(0, 120);
            Thread.Sleep(80);
            Check(buttons.SequenceEqual(new uint[] { 0x201, 0x202, 0x207, 0x208, 0x20B, 0x20C }), "buttons: " + string.Join(' ', buttons.Select(b => b.ToString("X"))));
            Check(wheels.SequenceEqual(new[] { -120, 120 }), "wheel: " + string.Join(' ', wheels));
            report["pointer"] = new { wrong, moves = moves.Count, buttons = buttons.Count };

            // Keys: arrows must be extended, letters by scan code and by virtual key, right Ctrl, Pause.
            Guard();
            foreach (var (vk, scan) in new (int, int)[] { (0x25, 0), (0x25, 0x804B), (0x41, 0x1E), (0x42, 0), (0xA3, 0), (0x2E, 0), (0x6B, 0), (0x24, 0x8047) })
            {
                sink.Key((ushort)vk, (ushort)scan, true);
                sink.Key((ushort)vk, (ushort)scan, false);
            }

            Thread.Sleep(80);
            var seen = string.Join(' ', keys.Where(k => k.Message is 0x100 or 0x104).Select(k => $"{k.Vk:X2}:{k.Scan:X2}{(k.Extended ? "e" : "")}"));
            Check(seen == "25:4Be 25:4Be 41:1E 42:30 11:1De 2E:53e 6B:4E 24:47e", "keys: " + seen);
            Check(keys.Count(k => k.Message is 0x101 or 0x105) == 8, "key releases are missing");
            report["keys"] = seen;

            // Held keys and buttons are let go by ReleaseAll; a second release does nothing.
            keys.Clear();
            Guard();
            sink.Key(0xA0, 0x2A, true);
            sink.ReleaseAll();
            sink.Key(0xA0, 0x2A, false);
            Thread.Sleep(60);
            Check(keys.Count(k => k.Message == 0x100) == 1 && keys.Count(k => k.Message == 0x101) == 1, "ReleaseAll: " + string.Join(' ', keys));

            // Text beyond the keyboard layout, including a pair of surrogates.
            lock (text) text.Clear();
            Guard();
            sink.Text("流光 Lumio é 𝄞\n");
            Thread.Sleep(120);
            string typed;
            lock (text) typed = text.ToString();
            Check(typed == "流光 Lumio é 𝄞\r", $"text: '{typed}'");
            report["text"] = typed.TrimEnd();

            // Two fingers: down, move, hold longer than Windows would allow without a refresh, up.
            Guard();
            (double, double) At(int x, int y) => ((left + x - display.Left + 0.5) / display.Width, (top + y - display.Top + 0.5) / display.Height);
            var (u1, v1) = At(100, 120);
            var (u2, v2) = At(260, 160);
            sink.Touch(5, TouchPhase.Down, u1, v1, 0.5);
            sink.Touch(9, TouchPhase.Down, u2, v2, 0.5);
            for (var i = 0; i < 10; i++)
            {
                sink.Touch(5, TouchPhase.Move, u1 + i * 0.002, v1, 0.5);
                Thread.Sleep(5);
            }

            Thread.Sleep(400);
            var beforeUp = touches.Count(t => t.Message == 0x247);
            sink.Touch(5, TouchPhase.Up, u1, v1, 0);
            sink.Touch(9, TouchPhase.Up, u2, v2, 0);
            Thread.Sleep(120);
            int downs = touches.Count(t => t.Message == 0x246), ups = touches.Count(t => t.Message == 0x247);
            Check(downs == 2 && ups == 2 && beforeUp == 0, $"touch: {downs} down, {ups} up, {beforeUp} of them early");
            var first = touches.FirstOrDefault(t => t.Message == 0x246);
            Check(Math.Abs(first.X - (left + 100)) <= 1 && Math.Abs(first.Y - (top + 120)) <= 1, $"touch at {first.X},{first.Y}");
            report["touch"] = new { downs, ups, updates = touches.Count(t => t.Message == 0x245) };

            // The viewer side: hook and raw mouse open and close without taking the focus. Injected keys are ignored by design.
            using (var keyboard = new KeyboardCapture(window, (vk, scan, down) => captured.Enqueue((vk, scan, down))))
            {
                keyboard.Enabled = true;
                Guard();
                keys.Clear();
                sink.Key(0x43, 0, true);
                sink.Key(0x43, 0, false);
                Thread.Sleep(80);
                Check(captured.IsEmpty && keys.Count == 2, "the hook took injected keys");
                keyboard.Enabled = false;
            }

            int dx = 0, dy = 0;
            using (var mouse = new RelativeMouse(window, (x, y) => { dx += x; dy += y; }))
            {
                mouse.Enabled = true;
                Guard();
                Thread.Sleep(30);
                for (var i = 0; i < 20; i++) sink.PointerRelative(3, -2);
                Thread.Sleep(80);
                Win.GetCursorPos(out var at);
                Check(Math.Abs(at.X - (left + width / 2)) <= 2 && Math.Abs(at.Y - (top + height / 2)) <= 2, $"pointer not held in the middle: {at.X},{at.Y}");
                mouse.Enabled = false;
            }

            Check(dx >= 60 && dx < 75 && dy <= -40 && dy > -55, $"raw mouse sum is {dx},{dy} instead of 60,-40");
            report["rawMouse"] = new { dx, dy };
        }
        catch (OperationCanceledException ex) { failures.Add(ex.Message); }
        finally
        {
            sink.ReleaseAll();
            host.Invoke(() => Win.DestroyWindow(window));
            Win.SetCursorPos(home.X, home.Y);
        }

        return new Result(failures.Count == 0, failures, report);
    }

    /// <summary>Plugs in a virtual controller for well under a second and reads it back through XInput.</summary>
    public static object Pad(Options o)
    {
        var failures = new List<string>();
        if (!InputSink.GamepadSupported) return new Result(false, ["no ViGEm bus"], new { });
        var seen = new ConcurrentQueue<(int Pad, PadState State)>();
        var rumble = new ConcurrentQueue<(int, ushort, ushort)>();
        using var reader = new GamepadReader((int pad, in PadState s) => seen.Enqueue((pad, s)));
        Thread.Sleep(1100);
        var present = Enumerable.Range(0, 4).Count(reader.IsConnected);
        var wanted = new PadState(0x1000, 100, 200, 12345, -12345, 1, -32768);
        var t = Clock.Now;
        using (var sink = new InputSink())
        {
            sink.Rumble += (p, low, high) => rumble.Enqueue((p, low, high));
            sink.Gamepad(0, wanted);
            while (Clock.Ms(Clock.Now - t) < 900 && !seen.Any(s => s.State == wanted)) Thread.Sleep(5);
            var pad = seen.FirstOrDefault(s => s.State == wanted).Pad;
            if (seen.Any(s => s.State == wanted))
            {
                reader.Rumble(pad, 0x8000, 0x4000);
                Thread.Sleep(60);
            }
        }

        var plugged = Clock.Ms(Clock.Now - t);
        var arrived = seen.Any(s => s.State == wanted);
        if (!arrived) failures.Add("the state did not arrive through XInput");
        if (rumble.IsEmpty) failures.Add("no rumble came back");
        return new Result(failures.Count == 0, failures, new { controllersBefore = present, arrived, pluggedMs = Math.Round(plugged), rumble = rumble.Select(r => $"{r.Item1}:{r.Item2:X4},{r.Item3:X4}") });
    }
}
