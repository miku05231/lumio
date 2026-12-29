using Lumio.App.Services;

namespace Lumio.App.Demo;

/// <summary>Draws the windows, text and icons of a synthetic screen into premultiplied BGRA with GDI text.</summary>
internal sealed unsafe class SynthLayer : IDisposable
{
    public readonly int W, H;
    public (float X, float Y, float W, float H) Live;
    private readonly nint _dc, _bmp, _old;
    private readonly byte* _p;
    private readonly byte[] _a;

    public SynthLayer(int w, int h)
    {
        (W, H) = (w, h);
        _dc = Native.CreateCompatibleDC(0);
        _bmp = Native.CreateDIBSection(_dc, Native.Dib(w, h), 0, out nint bits, 0, 0);
        _old = Native.SelectObject(_dc, _bmp);
        _p = (byte*)bits;
        _a = new byte[w * h];
        Native.SetBkMode(_dc, 1);
    }

    public byte[] Pixels()
    {
        Native.GdiFlush();
        var o = new byte[W * H * 4];
        fixed (byte* d = o)
        {
            Buffer.MemoryCopy(_p, d, o.Length, o.Length);
            for (int i = 0; i < _a.Length; i++) d[i * 4 + 3] = _a[i];
        }
        return o;
    }

    public void Dispose() { Native.SelectObject(_dc, _old); Native.DeleteObject(_bmp); Native.DeleteDC(_dc); }

    private void Box(double x, double y, double w, double h, uint rgb, double r = 0, double alpha = 1, double soft = 0.5)
    {
        Native.GdiFlush();
        int x0 = Math.Max(0, (int)(x - soft - 1)), x1 = Math.Min(W, (int)(x + w + soft + 2));
        int y0 = Math.Max(0, (int)(y - soft - 1)), y1 = Math.Min(H, (int)(y + h + soft + 2));
        double cx = x + w / 2, cy = y + h / 2;
        double cr = rgb >> 16 & 255, cg = rgb >> 8 & 255, cb = rgb & 255;
        for (int j = y0; j < y1; j++)
            for (int i = x0; i < x1; i++)
            {
                double qx = Math.Abs(i + 0.5 - cx) - w / 2 + r, qy = Math.Abs(j + 0.5 - cy) - h / 2 + r;
                double d = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0)) + Math.Min(Math.Max(qx, qy), 0) - r;
                double a = Math.Clamp((soft - d) / (2 * soft), 0, 1);
                if (soft > 1) a *= a;
                a *= alpha;
                if (a <= 0) continue;
                int n = j * W + i;
                byte* p = _p + n * 4;
                p[0] = (byte)(p[0] * (1 - a) + cb * a + 0.5); p[1] = (byte)(p[1] * (1 - a) + cg * a + 0.5); p[2] = (byte)(p[2] * (1 - a) + cr * a + 0.5);
                _a[n] = (byte)(_a[n] * (1 - a) + 255 * a + 0.5);
            }
    }

    private void Text(double x, double y, string s, double size, uint rgb, int weight = 400, string face = "Microsoft YaHei UI")
    {
        nint f = Native.CreateFont(-(int)size, 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 4, 0, face);
        nint old = Native.SelectObject(_dc, f);
        Native.SetTextColor(_dc, (rgb & 0xFF) << 16 | rgb & 0xFF00 | rgb >> 16 & 0xFF);
        Native.TextOut(_dc, (int)x, (int)y, s, s.Length);
        Native.SelectObject(_dc, old);
        Native.DeleteObject(f);
    }

    private void Window(double x, double y, double w, double h, uint body, uint bar, string title, uint ink)
    {
        Box(x - 4, y + 10, w + 8, h + 12, 0, 20, 0.34, 34);
        Box(x, y, w, h, body, 12);
        Box(x, y, w, 40, bar, 12);
        Box(x, y + 20, w, 24, bar);
        Text(x + 20, y + 11, title, 17, ink);
        for (int i = 0; i < 3; i++) Box(x + w - 40 - i * 44, y + 20, 14, 2, ink, 0, 0.7);
    }

    private void Taskbar(uint back, uint ink, string clock)
    {
        Box(0, H - 56, W, 56, back, 0, 0.94);
        uint[] icons = [0x39C5BB, 0xF0C987, 0x6C9A8B, 0xE8E2D0, 0xA8C686, 0xD98E73];
        for (int i = 0; i < icons.Length; i++) Box(W / 2 - 162 + i * 56, H - 46, 36, 36, icons[i], 9);
        Text(W - 96, H - 42, clock, 20, ink, 400, "Segoe UI");
    }

    public static SynthLayer Create(int variant) => variant switch
    {
        1 => Laptop(), 2 => Phone(), 3 => Tablet(), 4 => ThisPc(), _ => Workstation(),
    };

    private static SynthLayer Workstation()
    {
        var c = new SynthLayer(1920, 1080);
        c.Window(120, 92, 980, 800, 0xFFFFFF, 0xF3F6F5, "北岸步道设计说明", 0x2A3B39);
        c.Text(190, 184, "北岸步道设计说明", 40, 0x10201F, 700);
        c.Text(190, 246, "第三稿    林间段与观景台", 19, 0x5C706E);
        string[] body = ["步道从旧码头开始，沿水线向北延伸两公里半，全程坡度不超过百分之三，", "轮椅和婴儿车都能走完。路面用回收木板与碎石交替铺设，下雨不积水。",
            "", "观景台放在第二个弯道外侧，比水面高出四米。这里傍晚的光线最好，", "所以栏杆用细钢索，不挡视线。台面宽六米，能同时站下二十人。", "", "夜间照明只装在扶手下方，光朝下打，不影响对岸的候鸟。"];
        for (int i = 0; i < body.Length; i++) c.Text(190, 306 + i * 40, body[i], 22, 0x2A3B39);
        c.Box(190, 612, 840, 1, 0xD5DEDC);
        string[] head = ["路段", "长度", "材料", "完成"];
        string[,] rows = { { "旧码头", "620 米", "木板", "已验收" }, { "林间段", "1,140 米", "碎石", "施工中" }, { "观景台", "85 米", "钢木", "设计中" }, { "北出口", "655 米", "碎石", "待开工" } };
        for (int k = 0; k < 4; k++)
        {
            c.Text(190 + k * 215, 630, head[k], 18, 0x71827F);
            for (int r = 0; r < 4; r++) c.Text(190 + k * 215, 670 + r * 44, rows[r, k], 21, k == 3 && r == 0 ? 0x0B8F87u : 0x10201F);
        }
        c.Window(940, 250, 860, 560, 0x10181A, 0x172224, "海面测试.mp4", 0xDCE7E5);
        c.Live = (940, 294, 860, 484);
        c.Text(964, 784, "00:28 / 01:30", 16, 0x9DB1AF, 400, "Segoe UI");
        c.Taskbar(0x10201F, 0xE9F3F2, "14:26");
        return c;
    }

    private static SynthLayer Laptop()
    {
        var c = new SynthLayer(1920, 1200);
        c.Window(90, 70, 1240, 960, 0x101A1C, 0x18262A, "scheduler.rs", 0xC9D8D6);
        c.Box(90, 114, 250, 916, 0x142024, 12);
        c.Box(330, 114, 10, 916, 0x142024);
        string[] files = ["src", "   main.rs", "   scheduler.rs", "   queue.rs", "   clock.rs", "tests", "   timing.rs", "Cargo.toml"];
        c.Box(98, 198, 234, 34, 0x1F3236, 6);
        for (int i = 0; i < files.Length; i++) c.Text(116, 132 + i * 36, files[i], 18, i == 2 ? 0xE9F3F2u : 0x8FA5A2, 400, "Consolas");
        (string, uint)[][] code = [
            [("/// Picks the next task whose deadline comes first.", 0x6C8784)],
            [("pub fn ", 0x39C5BB), ("next", 0xF2D08A), ("(&", 0xC9D8D6), ("mut ", 0x39C5BB), ("self, now: Instant) -> ", 0xC9D8D6), ("Option", 0xA8C686), ("<Task> {", 0xC9D8D6)],
            [("    while let ", 0x39C5BB), ("Some(task) = self.queue.", 0xC9D8D6), ("peek", 0xF2D08A), ("() {", 0xC9D8D6)],
            [("        if ", 0x39C5BB), ("task.deadline > now {", 0xC9D8D6)],
            [("            return ", 0x39C5BB), ("None;", 0xA8C686)],
            [("        }", 0xC9D8D6)],
            [("        let ", 0x39C5BB), ("task = self.queue.", 0xC9D8D6), ("pop", 0xF2D08A), ("()?;", 0xC9D8D6)],
            [("        if ", 0x39C5BB), ("!task.cancelled {", 0xC9D8D6)],
            [("            self.stats.", 0xC9D8D6), ("record", 0xF2D08A), ("(task.lateness(now));", 0xC9D8D6)],
            [("            return ", 0x39C5BB), ("Some(task);", 0xC9D8D6)],
            [("        }", 0xC9D8D6)], [("    }", 0xC9D8D6)], [("    None", 0xA8C686)], [("}", 0xC9D8D6)], [("", 0)],
            [("#[test]", 0x6C8784)], [("fn ", 0x39C5BB), ("skips_cancelled_tasks", 0xF2D08A), ("() {", 0xC9D8D6)],
            [("    let mut ", 0x39C5BB), ("s = Scheduler::", 0xC9D8D6), ("with_clock", 0xF2D08A), ("(fake());", 0xC9D8D6)],
            [("    assert_eq!", 0xF2D08A), ("(s.next(at(10)), None);", 0xC9D8D6)], [("}", 0xC9D8D6)]];
        for (int i = 0; i < code.Length; i++)
        {
            c.Text(364, 140 + i * 42, (i + 41).ToString(), 21, 0x4E6663, 400, "Consolas");
            double x = 420;
            foreach (var (t, col) in code[i]) { c.Text(x, 140 + i * 42, t, 22, col, 400, "Consolas"); x += t.Length * 12.1; }
        }
        c.Window(1120, 560, 700, 440, 0x0B1213, 0x18262A, "终端", 0xC9D8D6);
        string[] term = ["$ cargo test", "   Compiling lanterns v0.4.1", "    Finished in 3.18s", "running 24 tests", "test timing::keeps_order ... ok", "test timing::skips_cancelled ... ok", "test result: ok. 24 passed; 0 failed", "$ _"];
        for (int i = 0; i < term.Length; i++) c.Text(1146, 626 + i * 42, term[i], 21, i is 0 or 7 ? 0xE9F3F2u : i == 6 ? 0x39C5BBu : 0x8FA5A2, 400, "Consolas");
        c.Taskbar(0x0B1213, 0xE9F3F2, "14:26");
        return c;
    }

    private static SynthLayer Phone()
    {
        var c = new SynthLayer(1080, 2340);
        c.Text(70, 52, "14:26", 42, 0xFFFFFF, 600, "Segoe UI");
        c.Box(930, 62, 78, 36, 0xFFFFFF, 11, 0.9);
        c.Text(110, 300, "14:26", 230, 0xFFFFFF, 300, "Segoe UI Light");
        c.Text(126, 590, "12月28日  星期一", 52, 0xFFFFFF);
        c.Box(80, 730, 920, 300, 0x0C1314, 56, 0.42);
        c.Text(140, 782, "北岸  多云", 46, 0xFFFFFF, 600);
        c.Text(140, 860, "14°", 110, 0xFFFFFF, 300, "Segoe UI Light");
        c.Text(520, 872, "傍晚转晴，东南风二级", 40, 0xE4EEEC);
        string[] names = ["相册", "日历", "音乐", "地图", "备忘录", "时钟", "天气", "设置", "文件", "录音", "邮件", "阅读"];
        uint[] col = [0xF0C987, 0xF7FAF9, 0x39C5BB, 0xA8C686, 0xF2E6C9, 0x10201F, 0x7FB8B0, 0x8FA5A2, 0xE7B27A, 0x2F4B48, 0xF7FAF9, 0xD98E73];
        for (int i = 0; i < 12; i++)
        {
            double x = 100 + i % 4 * 236, y = 1180 + i / 4 * 268;
            c.Box(x, y, 168, 168, col[i], 46);
            c.Box(x + 54, y + 54, 60, 60, i is 1 or 10 or 4 or 0 ? 0x0B8F87u : 0xFFFFFF, i % 3 == 0 ? 30 : 14, 0.85);
            c.Text(x + 84 - names[i].Length * 19, y + 184, names[i], 38, 0xFFFFFF);
        }
        c.Box(400, 2290, 280, 12, 0xFFFFFF, 6, 0.8);
        return c;
    }

    private static SynthLayer Tablet()
    {
        var c = new SynthLayer(2048, 1536);
        c.Box(0, 0, 620, 1536, 0xF4F1E8, 0, 0.96);
        c.Text(64, 110, "笔记", 64, 0x2C362F, 700);
        string[] t = ["观景台草图", "木板样品清单", "候鸟记录", "周三会议", "照明方案"];
        string[] d = ["今天 13:50", "昨天", "12月24日", "12月23日", "12月20日"];
        c.Box(32, 230, 556, 150, 0xDFE8DF, 28);
        for (int i = 0; i < 5; i++) { c.Text(64, 256 + i * 172, t[i], 42, 0x2C362F, 600); c.Text(64, 320 + i * 172, d[i], 32, 0x77827A); }
        c.Box(700, 120, 1260, 1290, 0xFFFEFA, 36, 0.97);
        c.Text(770, 176, "观景台草图", 60, 0x2C362F, 700);
        // Sketch: deck, posts and rail
        c.Box(860, 900, 940, 16, 0x36584F, 8);
        for (int i = 0; i < 7; i++) c.Box(880 + i * 150, 640, 10, 260, 0x36584F, 5);
        for (int i = 0; i < 4; i++) c.Box(860, 660 + i * 56, 940, 4, 0x8DA79B, 2);
        c.Box(1000, 916, 18, 260, 0x36584F, 9); c.Box(1640, 916, 18, 260, 0x36584F, 9);
        c.Box(780, 1176, 1100, 8, 0x9CC4BC, 4); c.Box(840, 1206, 900, 6, 0x9CC4BC, 3, 0.7);
        c.Text(1260, 950, "6 米", 40, 0xB06A35, 600); c.Text(870, 1020, "4 米", 40, 0xB06A35, 600);
        c.Text(770, 1300, "栏杆用细钢索，傍晚的光从左边来", 40, 0x4B574F);
        return c;
    }

    private static SynthLayer ThisPc()
    {
        var c = new SynthLayer(1920, 1080);
        c.Window(230, 130, 1120, 720, 0xFBFCFB, 0xF0F4F3, "照片  秋天的山", 0x2A3B39);
        uint[] tones = [0x7A9A7E, 0xD9A25F, 0x4F7D79, 0xE6CFA3, 0x365C57, 0xB7C9A8, 0xC7774A, 0x90B5AE, 0xF0DDB8, 0x5E7F5C, 0x24453F, 0xDDB77A];
        for (int i = 0; i < 12; i++)
        {
            double x = 262 + i % 4 * 268, y = 204 + i / 4 * 210;
            c.Box(x, y, 250, 192, tones[i], 10);
            c.Box(x, y + 110, 250, 82, tones[(i + 4) % 12], 10); c.Box(x + 150, y + 30, 40, 40, 0xFFF6E0, 20, 0.9);
        }
        c.Window(1190, 430, 560, 430, 0x142024, 0x1B2A2E, "正在播放", 0xDCE7E5);
        c.Box(1222, 506, 220, 220, 0x39C5BB, 14); c.Box(1272, 556, 120, 120, 0x0C1314, 60, 0.85);
        c.Text(1470, 520, "缓慢的河", 32, 0xE9F3F2, 600); c.Text(1470, 570, "山谷四重奏", 20, 0x9DB1AF);
        c.Box(1222, 768, 496, 5, 0x33474A, 2.5); c.Box(1222, 768, 210, 5, 0x39C5BB, 2.5);
        c.Taskbar(0x10201F, 0xE9F3F2, "14:26");
        return c;
    }
}
