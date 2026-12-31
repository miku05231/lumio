using System.Text.Json;
using System.Text.RegularExpressions;
using Lumio.App.Services;
using Lumio.Core;

namespace Lumio.App;

internal sealed partial class Checks
{
    /// <summary>
    /// Checks the session advisor and the picture presets. No window is needed; the console harness under
    /// .work\tmp\app4 links the same file and runs exactly these assertions.
    /// </summary>
    internal Task AdviceAsync()
    {
        AdvisorChecks();
        PictureChecks();
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- shared helpers

    private static SessionStats AdviceStat(
        double host = 4.6, double decode = 2.2, double render = 3.8, double rtt = 6.0, double loss = 0.0,
        double fps = 60, double mbps = 16.0, int formatFps = 60, int formatKbps = 16000, VideoCodec codec = VideoCodec.Hevc)
    {
        var network = rtt / 2 + 1.5;
        var format = new VideoFormat(codec, 2560, 1440, formatFps, formatKbps);
        return new SessionStats(fps, mbps, rtt, host, network, decode, render, host + network + decode + render, loss, 0, format, "D3D11VA");
    }

    /// <summary>Runs whole seconds from..to and passes only when no advice was ever shown.</summary>
    private bool AdviceQuiet(string name, Func<double, (SessionStats Stats, int Asked, double Hz, bool Fixed)> at, double from, double to)
    {
        var advisor = new SessionAdvisor();
        var quiet = true;
        for (var t = from; t <= to + 1e-9; t += 1)
        {
            var (stats, asked, hz, fixedRate) = at(t);
            if (advisor.Update(t, stats, asked, hz, fixedRate) is not null)
            {
                quiet = false;
                break;
            }
        }
        Ok(quiet, name);
        return quiet;
    }

    private void AdviceText(string tag, Advice advice)
    {
        Ok(advice.Title.Length is >= 1 and <= 14, $"advice text ({tag}): title has 1..14 characters");
        Ok(advice.Detail.EndsWith('。') && advice.Detail.Count(c => c == '。') == 2, $"advice text ({tag}): detail is two full sentences");
        Ok(Regex.Matches(advice.Detail, "[0-9]+").Count == 1, $"advice text ({tag}): detail gives exactly one number");
        string[] banned = ["编码器", "RTT", "FEC", "rtt", "fec", "!", "！", "?", "？", "你"];
        var text = advice.Title + advice.Detail + advice.ActionLabel;
        Ok(!banned.Any(word => text.Contains(word, StringComparison.Ordinal)) && !text.Contains('\n') && !text.Contains('\r'), $"advice text ({tag}): calm, plain, no blame or exclamation");
        Ok((advice.Action is null) == (advice.ActionLabel is null) && (advice.ActionLabel is null || advice.ActionLabel.Length is >= 2 and <= 8), $"advice text ({tag}): action and its label match");
    }

    // ---------------------------------------------------------------- advisor

    private void AdvisorChecks()
    {
        var advisor = new SessionAdvisor();
        Advice? at = null;
        Ok(advisor.Current is null, "advisor: a new advisor has nothing to say");

        // ---- quiet sessions -------------------------------------------------------------

        AdviceQuiet("quiet: healthy 60 fps on a 60 Hz monitor for 30 s", _ => (AdviceStat(), 60, 60, false), 0, 30);
        AdviceQuiet("quiet: healthy 120 fps on a 120 Hz monitor for 30 s", _ => (AdviceStat(host: 4.6, decode: 2.4, render: 0.3, rtt: 4, fps: 120, formatFps: 120), 120, 120, false), 0, 30);
        AdviceQuiet("quiet: 120 fps on 120 Hz with one refresh of waiting to even out the network", _ => (AdviceStat(host: 4.6, decode: 6.4, render: 8.8, rtt: 4, fps: 118.4, formatFps: 120), 120, 120, false), 0, 30);
        AdviceQuiet("quiet: healthy 144 fps on a 144 Hz monitor for 30 s", _ => (AdviceStat(host: 5.5, decode: 4.5, render: 0.4, rtt: 4, fps: 144, formatFps: 144), 144, 144, false), 0, 30);
        AdviceQuiet("quiet: healthy 240 fps on a 240 Hz monitor for 30 s", _ => (AdviceStat(host: 3.0, decode: 2.0, render: 0.2, rtt: 2, fps: 240, formatFps: 240), 240, 240, false), 0, 30);
        AdviceQuiet("quiet: a 24 fps film while 60 fps is asked (each picture stays 41.7 ms; 20 ms render wait, 6 Mbps, fixed 20 Mbps target) never looks like a fault", _ => (AdviceStat(host: 5.0, render: 20, fps: 24, mbps: 6, formatKbps: 20000), 60, 60, true), 0, 30);
        AdviceQuiet("quiet: a 24 fps film watched at 30 fps asked (20 ms render wait, 5 Mbps, auto rate)", _ => (AdviceStat(host: 5.0, render: 20, fps: 24, mbps: 5, formatFps: 30, formatKbps: 6000), 30, 60, false), 0, 30);
        AdviceQuiet("quiet: a still screen (0.4 fps, 0.4 % loss) never complains, even at 40 ms host, 30 ms decode, 30 ms render, 30 Hz monitor and a fixed 20 Mbps rate that is not reached", _ => (AdviceStat(host: 40, decode: 30, render: 30, rtt: 150, loss: 0.4, fps: 0.4, mbps: 0.02, formatKbps: 20000), 60, 30, true), 0, 30);
        AdviceQuiet("quiet: 1 fps with 4.9 % loss is still a still picture (few pictures, under 5 % loss)", _ => (AdviceStat(loss: 4.9, fps: 1, mbps: 0.1), 60, 60, false), 0, 25);
        AdviceQuiet("quiet: 30 fps asked and shown on a 30 Hz monitor (20 ms render wait, 33.3 ms frame)", _ => (AdviceStat(host: 10, decode: 5, render: 20, fps: 30, formatFps: 30), 30, 30, false), 0, 25);
        AdviceQuiet("quiet: 60 fps on a 59.94 Hz monitor", _ => (AdviceStat(), 60, 59.94, false), 0, 25);
        AdviceQuiet("quiet: monitor rate unknown (0 Hz) does not cause monitor advice", _ => (AdviceStat(render: 5), 60, 0, false), 0, 25);
        AdviceQuiet("quiet: automatic bitrate at 8 Mbps when the format says 20 Mbps (automatic rate may be below the target)", _ => (AdviceStat(mbps: 8, formatKbps: 20000), 60, 60, false), 0, 20);
        AdviceQuiet("quiet: loss 4 % for 30 s: repaired by the protection, nobody sees it, no advice", _ => (AdviceStat(loss: 4.0), 60, 60, false), 0, 30);
        AdviceQuiet("quiet: loss 4.9 % for 25 s is under the 5 % line", _ => (AdviceStat(loss: 4.9), 60, 60, false), 0, 25);
        AdviceQuiet("quiet: fixed 40 Mbps with a simple picture at 60 fps and 6 Mbps arriving, no loss: quiet for 60 s", _ => (AdviceStat(fps: 60, mbps: 6, formatKbps: 40000), 60, 60, true), 0, 60);
        AdviceQuiet("quiet: fixed 40 Mbps arriving 6 Mbps with 0.9 % loss: just under the 1 % network sign", _ => (AdviceStat(mbps: 6, formatKbps: 40000, loss: 0.9), 60, 60, true), 0, 25);
        AdviceQuiet("quiet: fixed 20 Mbps arriving 8 Mbps with 0.9 % loss: under the 1 % sign, under 5 % loss, no advice", _ => (AdviceStat(mbps: 8, formatKbps: 20000, loss: 0.9), 60, 60, true), 0, 25);
        AdviceQuiet("quiet: fixed 20 Mbps with 14.0 Mbps arriving (exactly 70 %) and 3 % loss for 25 s", _ => (AdviceStat(mbps: 14.0, formatKbps: 20000, loss: 3), 60, 60, true), 0, 25);
        AdviceQuiet("quiet: fixed bandwidth flag with a format rate of 0 (unknown target)", _ => (AdviceStat(mbps: 8, formatKbps: 0), 60, 60, true), 0, 25);
        AdviceQuiet("quiet: fixed 6 Mbps with 5.9 Mbps arriving (98 %)", _ => (AdviceStat(mbps: 5.9, formatKbps: 6000), 60, 60, true), 0, 25);
        AdviceQuiet("quiet: fixed 20 Mbps with 30 of 60 fps shown and 8 Mbps arriving, no loss: too few pictures to blame the rate", _ => (AdviceStat(fps: 30, mbps: 8, formatKbps: 20000), 60, 60, true), 0, 25);
        AdviceQuiet("quiet: host exactly one frame time (16.67 ms at 60 fps) is not above a frame", _ => (AdviceStat(host: 1000.0 / 60.0), 60, 60, false), 0, 25);
        AdviceQuiet("quiet: HEVC with 9 ms decode at 120 fps with 119 of 120 pictures shown (a pipeline time is not a per-picture time)", _ => (AdviceStat(host: 4.6, decode: 9, render: 0.3, rtt: 4, fps: 119, formatFps: 120), 120, 120, false), 0, 30);
        AdviceQuiet("quiet: HEVC with 9 ms decode at 120 fps with 108 shown (exactly 90 %)", _ => (AdviceStat(host: 4.6, decode: 9, render: 0.3, rtt: 4, fps: 108, formatFps: 120), 120, 120, false), 0, 25);
        AdviceQuiet("quiet: decode 18 ms at 60 fps with 59 shown (full pace, under two frames)", _ => (AdviceStat(decode: 18, fps: 59), 60, 60, false), 0, 30);
        AdviceQuiet("quiet: decode 18 ms at 60 fps with 54 shown (exactly 90 %)", _ => (AdviceStat(decode: 18, fps: 54), 60, 60, false), 0, 25);
        AdviceQuiet("quiet: decode 16.6 ms at 60 fps with 50 shown (just under one frame)", _ => (AdviceStat(decode: 16.6, fps: 50), 60, 60, false), 0, 25);
        AdviceQuiet("quiet: decode 33.3 ms at 60 fps with 60 shown (just under two frames)", _ => (AdviceStat(decode: 33.3), 60, 60, false), 0, 25);
        AdviceQuiet("quiet: render wait exactly one frame time (16.67 ms at 60 fps) is not above a frame", _ => (AdviceStat(render: 1000.0 / 60.0), 60, 60, false), 0, 25);
        AdviceQuiet("quiet: round trip at exactly 2 x usual + 20 ms (40.4 ms after a usual 10 ms) for 25 s", t => (AdviceStat(rtt: t < 10 ? 10 : 40.4), 60, 60, false), 0, 25);
        AdviceQuiet("quiet: round trip slowly rising 1 ms per second from 10 to 60 ms is never far above its usual value", t => (AdviceStat(rtt: 10 + Math.Max(0, t - 10)), 60, 60, false), 0, 60);

        // ---- Network: lost data ---------------------------------------------------------

        advisor = new SessionAdvisor();
        var any = false;
        for (var t = 0; t <= 7; t++)
        {
            at = advisor.Update(t, AdviceStat(loss: 6), 60, 60, false);
            if (at is not null) any = true;
        }
        Ok(!any && at is null, "network loss 6 %: the first 5 s and the first 3 bad seconds stay quiet (nothing through 7 s)");
        at = advisor.Update(8, AdviceStat(loss: 6), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Network, Title: "网络不稳定", Detail: "最近有 6% 的数据没有送到。靠近路由器或改用网线会更好。", Action: null, ActionLabel: null }, "network loss 6 % with automatic rate: Network advice at 8 s with 6 %, what helps, and no button (the rate adapts by itself)");
        if (at is not null)
            AdviceText("network loss, automatic rate", at);

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(loss: 8, mbps: 19.5, formatKbps: 20000), 60, 60, true);
        Ok(at is { Cause: AdviceCause.Network, Title: "网络不稳定", Action: AdviceAction.AutomaticBitrate, ActionLabel: "改用自动码率" }, "network loss 8 % with fixed bitrate: Network advice suggests automatic rate at 8 s");
        if (at is not null)
            AdviceText("network loss, fixed bitrate", at);

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 12; t++)
            advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        var still = AdviceStat(host: 4.6, decode: 2.2, render: 3.8, rtt: 6, fps: 0.5, mbps: 0.1);
        Advice? at16 = null;
        for (var t = 13; t <= 16; t++)
            at16 = advisor.Update(t, still, 60, 60, false);
        var at17 = advisor.Update(17, still, 60, 60, false);
        Ok(at16 is { Cause: AdviceCause.Network }, "a still screen keeps a shown advice until it has been up 8 s");
        Ok(at17 is null, "a still screen counts as good: the advice closes after 5 good seconds");

        AdviceQuiet("network loss: a 2 s dropout (15 % at 20 and 21 s) never shows", t => (t is 20 or 21 ? AdviceStat(loss: 15) : AdviceStat(), 60, 60, false), 0, 40);
        AdviceQuiet("network loss: 3 bad seconds in every 6 (10, 12, 14 s) never shows", t => (t is 10 or 12 or 14 ? AdviceStat(loss: 8) : AdviceStat(), 60, 60, false), 0, 22);

        advisor = new SessionAdvisor();
        Advice? before = null, shown = null;
        for (var t = 0; t <= 13; t++)
        {
            var s = t == 10 || t is 12 or 13 ? AdviceStat(loss: 8) : AdviceStat();
            before = advisor.Update(t, s, 60, 60, false);
        }
        Ok(before is null, "network loss: only 3 bad seconds in the last 6 before the 4th (10, 12, 13 s): quiet at 13 s");
        shown = advisor.Update(14, AdviceStat(loss: 8), 60, 60, false);
        Ok(shown is { Cause: AdviceCause.Network }, "network loss: the 4th bad second within the last 6 (14 s) shows the advice");

        advisor = new SessionAdvisor();
        Advice? l7 = null, l8 = null;
        for (var t = 0; t <= 8; t++)
        {
            var v = advisor.Update(t, AdviceStat(loss: 5), 60, 60, false);
            if (t == 7) l7 = v;
            if (t == 8) l8 = v;
        }
        Ok(l7 is null && l8 is { Cause: AdviceCause.Network, Title: "网络不稳定" }, "network loss at exactly 5.0 %: quiet through 7 s, Network advice at 8 s");
        Ok(l8 is { Detail: var lossText } && lossText.StartsWith("最近有 5% 的数据没有送到。", StringComparison.Ordinal), "network loss at exactly 5.0 %: the number reads 5 %");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(fps: 2, loss: 12, mbps: 2), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Network, Title: "网络不稳定", Detail: "最近有 12% 的数据没有送到。靠近路由器或改用网线会更好。", Action: null, ActionLabel: null }, "loss 12 % with only 2 fps: Network advice at 8 s (high loss with few pictures is exactly what must be reported)");
        if (at is not null)
            AdviceText("network loss, few pictures", at);

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(fps: 1, loss: 5), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Network, Title: "网络不稳定" }, "loss at exactly 5 % with 1 fps is a network fault, not a still picture (Network advice at 8 s)");

        // ---- Network: round trip far above its usual value ------------------------------

        advisor = new SessionAdvisor();
        Advice? r13 = null;
        for (var t = 0; t <= 13; t++)
        {
            var s = t <= 10 ? AdviceStat(rtt: 8) : AdviceStat(rtt: 80);
            r13 = advisor.Update(t, s, 60, 60, false);
        }
        Ok(r13 is null, "round trip 80 ms after a usual 8 ms: the first 3 bad seconds stay quiet (nothing through 13 s)");
        var r14 = advisor.Update(14, AdviceStat(rtt: 80), 60, 60, false);
        Ok(r14 is { Cause: AdviceCause.Network, Title: "网络延迟偏高" }, "round trip 80 ms after a usual 8 ms: Network advice at 14 s");
        Ok(r14 is { Detail: "画面比平时多等了约 36 毫秒。靠近路由器或改用网线会更好。", Action: null, ActionLabel: null }, "round trip advice with an automatic rate: one-way extra of 36 ms, what helps, and no button");
        if (r14 is not null)
            AdviceText("network round trip, automatic rate", r14);

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 14; t++)
            at = advisor.Update(t, t <= 10 ? AdviceStat(rtt: 8, mbps: 19, formatKbps: 20000) : AdviceStat(rtt: 80, mbps: 19, formatKbps: 20000), 60, 60, true);
        Ok(at is { Cause: AdviceCause.Network, Title: "网络延迟偏高", Action: AdviceAction.AutomaticBitrate, ActionLabel: "改用自动码率" }, "round trip advice with a fixed bitrate: changing to automatic rate helps");
        if (at is not null)
            AdviceText("network round trip, fixed bitrate", at);

        advisor = new SessionAdvisor();
        Advice? s12 = null;
        for (var t = 0; t <= 12; t++)
            s12 = advisor.Update(t, t < 10 ? AdviceStat(rtt: 10) : AdviceStat(rtt: 45), 60, 60, false);
        Ok(s12 is null, "round trip 45 ms after a usual 10 ms: quiet through 12 s");
        var s13 = advisor.Update(13, AdviceStat(rtt: 45), 60, 60, false);
        Ok(s13 is { Cause: AdviceCause.Network, Title: "网络延迟偏高", Detail: var rttText } && rttText.Contains("约 17 毫秒", StringComparison.Ordinal), "round trip 45 ms after a usual 10 ms: Network advice at 13 s with the extra wait (17 ms)");

        advisor = new SessionAdvisor();
        Advice? wave13 = null;
        for (var t = 0; t <= 13; t++)
            wave13 = advisor.Update(t, t < 10 ? AdviceStat(rtt: 10) : AdviceStat(rtt: 45, loss: 8), 60, 60, false);
        Ok(wave13 is { Cause: AdviceCause.Network, Title: "网络延迟偏高", Detail: var waveText } && waveText.Contains("约 17 毫秒", StringComparison.Ordinal), "loss 8 % with a big round trip after a usual 10 ms: the bigger extra wait is named (RTT text, 17 ms)");

        // ---- Host -----------------------------------------------------------------------

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(host: 28), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Host, Title: "对方电脑跟不上", Detail: "对方电脑每张画面要花 28 毫秒准备，来不及送出去。降低分辨率会更好。", Action: AdviceAction.LowerResolution, ActionLabel: "降低分辨率" }, "host 28 ms at 60 fps: Host advice at 8 s with 28 ms and lower resolution");
        if (at is not null)
            AdviceText("host", at);

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(host: 20, decode: 2.4, render: 0.3, rtt: 4, fps: 120, formatFps: 120), 120, 120, false);
        Ok(at is { Cause: AdviceCause.Host, Detail: var host120 } && host120.Contains("20 毫秒", StringComparison.Ordinal), "host 20 ms at 120 fps (frame 8.3 ms): Host advice with 20 ms at 8 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(host: 24, decode: 20, fps: 50), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Host, Detail: var hostVsDecoder } && hostVsDecoder.Contains("24 毫秒", StringComparison.Ordinal), "host 24 ms (1440 ms/s) and decode 20 ms with 50 of 60 fps shown (1200 ms/s): the larger waiting time wins (Host)");

        // ---- Decoder --------------------------------------------------------------------

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(decode: 20, fps: 50), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Decoder, Title: "这台设备处理偏慢", Detail: "这台设备处理每张画面要花 20 毫秒，有些跟不上。换一种视频格式会更好。", Action: AdviceAction.SwitchCodec, ActionLabel: "换一种视频格式" }, "decode 20 ms (one frame) at 60 fps with 50 of 60 pictures shown and HEVC: Decoder advice at 8 s suggests another video format");
        if (at is not null)
            AdviceText("decoder, switch format", at);

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(decode: 20, fps: 50, codec: VideoCodec.H264), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Decoder, Title: "这台设备处理偏慢", Detail: "这台设备处理每张画面要花 20 毫秒，有些跟不上。降低分辨率会更好。", Action: AdviceAction.LowerResolution, ActionLabel: "降低分辨率" }, "decode 20 ms at 60 fps with 50 of 60 shown and H.264: Decoder advice at 8 s suggests lower resolution");
        if (at is not null)
            AdviceText("decoder, lower resolution", at);

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(host: 4.6, decode: 9, render: 0.3, rtt: 4, fps: 100, formatFps: 120), 120, 120, false);
        Ok(at is { Cause: AdviceCause.Decoder, Title: "这台设备处理偏慢", Action: AdviceAction.SwitchCodec }, "HEVC 9 ms decode at 120 fps with 100 of 120 shown: Decoder advice at 8 s (over one frame and under 90 % shown)");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(decode: 1000.0 / 60.0, fps: 50), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Decoder }, "decode at exactly one frame (16.67 ms at 60 fps) with 50 of 60 shown: Decoder advice at 8 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(decode: 2000.0 / 60.0), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Decoder, Title: "这台设备处理偏慢", Detail: var twoFrames } && twoFrames.Contains("33 毫秒", StringComparison.Ordinal), "decode at exactly two frames (33.33 ms at 60 fps) with all 60 shown: Decoder advice at 8 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(host: 4.6, decode: 1000.0 / 120.0, render: 0.3, rtt: 4, fps: 107, formatFps: 120), 120, 120, false);
        Ok(at is { Cause: AdviceCause.Decoder }, "decode at exactly one frame (8.33 ms at 120 fps) with 107 of 120 shown (under 90 %): Decoder advice at 8 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(host: 30, decode: 40), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Decoder, Title: "这台设备处理偏慢", Detail: var fortyMs } && fortyMs.Contains("40 毫秒", StringComparison.Ordinal), "decode 40 ms (2.4 frames) at 60 fps with host 30 ms: Decoder advice at 8 s (two frames are too slow at any pace)");
        if (at is not null)
            AdviceText("decoder, two frames", at);

        // ---- Display --------------------------------------------------------------------

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(render: 17), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Display, Title: "画面显示有点慢", Detail: "每张画面显示前要等 17 毫秒，看起来会不太连贯。降低帧率会更好。", Action: AdviceAction.LowerFps, ActionLabel: "降低帧率" }, "render wait 17 ms (just over a frame at 60 fps): Display advice at 8 s with 17 ms and lower frame rate");
        if (at is not null)
            AdviceText("display, render wait", at);

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(host: 18, render: 25), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Display, Title: "画面显示有点慢", Detail: "每张画面显示前要等 25 毫秒，看起来会不太连贯。降低帧率会更好。", Action: AdviceAction.LowerFps, ActionLabel: "降低帧率" }, "host 18 ms with render 25 ms: Display advice wins because the host share is not the largest part");
        if (at is not null)
            AdviceText("display, render wait", at);

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(fps: 50, decode: 18, render: 25), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Display, Title: "画面显示有点慢" }, "decode 18 ms with 50 of 60 fps shown (1080 ms/s) and render 25 ms (1500 ms/s): the larger waiting time wins (Display)");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(fps: 30, render: 8), 60, 30, false);
        Ok(at is { Cause: AdviceCause.Display, Title: "屏幕刷新跟不上", Detail: "这块屏幕每秒只能显示 30 张画面，跟不上现在送来的数量。降低帧率会更好。", Action: AdviceAction.LowerFps, ActionLabel: "降低帧率" }, "60 fps sent to a 30 Hz monitor: Display advice at 8 s names 30 pictures and lower frame rate");
        if (at is not null)
            AdviceText("display, monitor rate", at);

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(fps: 30, render: 8, formatFps: 90), 90, 30, false);
        Ok(at is { Cause: AdviceCause.Display, Title: "屏幕刷新跟不上", Detail: var monitor90 } && monitor90.Contains("只能显示 30 张", StringComparison.Ordinal), "90 fps sent to a 30 Hz monitor: Display advice at 8 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(host: 5.5, decode: 4.5, render: 1.0, rtt: 4, fps: 120, formatFps: 144), 144, 120, false);
        Ok(at is { Cause: AdviceCause.Display, Title: "屏幕刷新跟不上", Detail: var monitor120 } && monitor120.Contains("只能显示 120 张", StringComparison.Ordinal), "144 fps asked on a 120 Hz monitor: Display advice at 8 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(fps: 30, render: 25), 60, 30, false);
        Ok(at is { Cause: AdviceCause.Display, Title: "屏幕刷新跟不上", Detail: var bothBad } && bothBad.Contains("这块屏幕每秒只能显示 30 张", StringComparison.Ordinal), "30 Hz monitor and 25 ms render wait together: the monitor text is used");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(fps: 30, render: 8, mbps: 8, formatKbps: 20000), 60, 30, true);
        Ok(at is { Cause: AdviceCause.Display, Title: "屏幕刷新跟不上", Action: AdviceAction.LowerFps }, "30 Hz screen at 30 fps with a fixed 20 Mbps target and 8 Mbps arriving: the monitor advice shows, not a bitrate advice");

        // ---- Display: the monitor remark is made at most once ---------------------------

        var fast = AdviceStat(host: 5.5, decode: 4.5, render: 1.0, rtt: 4, fps: 120, formatFps: 120);
        advisor = new SessionAdvisor();
        Advice? once = null;
        for (var t = 0; t <= 8; t++)
            once = advisor.Update(t, fast, 120, 60, false);
        Ok(once is { Cause: AdviceCause.Display, Title: "屏幕刷新跟不上", Action: AdviceAction.LowerFps }, "monitor once: a 120 fps stream on a 60 Hz monitor shows the refresh advice at 8 s");

        advisor.Changed(10);
        var again = false;
        for (var t = 11; t <= 35; t++)
        {
            if (advisor.Update(t, fast, 120, 60, false) is not null)
                again = true;
            if (t == 22)
                advisor.Changed(22);
        }
        Ok(advisor.Current is null && !again, "monitor once: after a change it never comes back, even with another change and 25 s of the same stream");

        for (var t = 46; t <= 49; t++)
            at = advisor.Update(t, AdviceStat(render: 25), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Display, Title: "画面显示有点慢", Action: AdviceAction.LowerFps }, "monitor once: the other Display cause (25 ms render wait) still shows after the monitor remark was spent");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            once = advisor.Update(t, fast, 120, 60, false);
        Ok(once is { Cause: AdviceCause.Display, Title: "屏幕刷新跟不上" }, "monitor once: a second advisor says it again once (120 fps on 60 Hz, at 8 s)");
        var closed = false;
        for (var t = 9; t <= 16; t++)
            closed = advisor.Update(t, AdviceStat(), 60, 60, false) is null;
        Ok(closed && advisor.Current is null, "monitor once: it closes after 5 good seconds once shown for 8 s (60 fps on 60 Hz from 9 s: quiet at 16 s)");
        again = false;
        for (var t = 17; t <= 45; t++)
        {
            if (advisor.Update(t, fast, 120, 60, false) is not null)
                again = true;
        }
        Ok(!again && advisor.Current is null, "monitor once: after it closed it never comes back (120 fps on 60 Hz again for 29 s)");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            once = advisor.Update(t, fast, 120, 60, false);
        advisor.Dismiss(9);
        again = false;
        for (var t = 10; t <= 40; t++)
        {
            if (advisor.Update(t, fast, 120, 60, false) is not null)
                again = true;
        }
        Ok(once is { Cause: AdviceCause.Display, Title: "屏幕刷新跟不上" } && !again && advisor.Current is null, "monitor once: a dismissed refresh advice is gone for good too (nothing in 31 s of the same stream)");

        advisor = new SessionAdvisor();
        Advice? m11 = null, m12 = null;
        for (var t = 0; t <= 3; t++)
            advisor.Update(t, fast, 120, 60, false);
        advisor.Changed(4);
        for (var t = 5; t <= 12; t++)
        {
            var v = advisor.Update(t, fast, 120, 60, false);
            if (t == 11) m11 = v;
            if (t == 12) m12 = v;
        }
        Ok(m11 is null && m12 is { Cause: AdviceCause.Display, Title: "屏幕刷新跟不上" }, "monitor once: a change before the remark was ever shown does not use it up (shown at 12 s)");

        // ---- Bitrate: a fixed rate plus a sign from the network in the same second ------

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(mbps: 8, formatKbps: 20000, loss: 2), 60, 60, true);
        Ok(at is { Cause: AdviceCause.Bitrate, Title: "码率设得偏高", Detail: "网络送不到设定的码率，现在只收到 40%。改用自动码率会更好。", Action: AdviceAction.AutomaticBitrate, ActionLabel: "改用自动码率" }, "fixed 20 Mbps with 8 Mbps arriving and 2 % loss: Bitrate advice at 8 s names 40 % and automatic rate (1 % loss is the sign; 2 % is not Network's own 5 %)");
        if (at is not null)
            AdviceText("bitrate", at);

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(mbps: 13.9, formatKbps: 20000, loss: 1.5), 60, 60, true);
        Ok(at is { Cause: AdviceCause.Bitrate, Detail: var bitrate69 } && bitrate69.Contains("只收到 69%", StringComparison.Ordinal), "fixed 20 Mbps with 13.9 Mbps arriving (69.5 %) and 1.5 % loss: Bitrate advice at 8 s rounds the arrived share down to 69 %");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(mbps: 6, formatKbps: 40000, loss: 1.0), 60, 60, true);
        Ok(at is { Cause: AdviceCause.Bitrate, Title: "码率设得偏高", Detail: "网络送不到设定的码率，现在只收到 15%。改用自动码率会更好。" }, "fixed 40 Mbps with 6 Mbps arriving and exactly 1 % loss: Bitrate advice at 8 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(mbps: 8, formatKbps: 20000, loss: 8), 60, 60, true);
        Ok(at is { Cause: AdviceCause.Bitrate, Title: "码率设得偏高" }, "fixed 20 Mbps arriving 8 Mbps with 8 % loss: both Network and Bitrate are bad, Bitrate wins at 8 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(mbps: 8, formatKbps: 20000, loss: 70), 60, 60, true);
        Ok(at is { Cause: AdviceCause.Bitrate, Title: "码率设得偏高", Detail: var bitrateWins } && bitrateWins.Contains("只收到 40%", StringComparison.Ordinal), "fixed 20 Mbps arriving 8 Mbps with 70 % loss: Bitrate still wins although Network would cost more (700 vs 600 ms/s)");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(mbps: 8, formatKbps: 20000, loss: 8), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Network, Title: "网络不稳定", Action: null, ActionLabel: null }, "automatic rate with 8 Mbps arriving of a 20 Mbps format and 8 % loss: Network advice at 8 s, no action (the rate adapts by itself)");

        advisor = new SessionAdvisor();
        Advice? br13 = null;
        for (var t = 0; t <= 13; t++)
            br13 = advisor.Update(t, t <= 10 ? AdviceStat(rtt: 8, mbps: 8, formatKbps: 20000) : AdviceStat(rtt: 80, mbps: 8, formatKbps: 20000), 60, 60, true);
        var br14 = advisor.Update(14, AdviceStat(rtt: 80, mbps: 8, formatKbps: 20000), 60, 60, true);
        Ok(br13 is null && br14 is { Cause: AdviceCause.Bitrate, Title: "码率设得偏高" }, "fixed 20 Mbps arriving 8 Mbps with round trips 8 → 80 ms: both Network and Bitrate are bad, Bitrate wins at 14 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(mbps: 14.0, formatKbps: 20000, loss: 8), 60, 60, true);
        Ok(at is { Cause: AdviceCause.Network, Title: "网络不稳定", Action: AdviceAction.AutomaticBitrate, ActionLabel: "改用自动码率" }, "fixed 20 Mbps arriving 14.0 Mbps (exactly 70 %) with 8 % loss: the rate is not blamed, Network advice suggests automatic rate at 8 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(mbps: 13.99, formatKbps: 20000, loss: 3), 60, 60, true);
        Ok(at is { Cause: AdviceCause.Bitrate, Detail: var bitrateUnder } && bitrateUnder.Contains("只收到 69%", StringComparison.Ordinal), "fixed 20 Mbps arriving 13.99 Mbps (just under 70 %) with 3 % loss: Bitrate advice at 8 s");

        // ---- calm: stays, closes, dismissal, changes, one cause at a time ----------------

        advisor = new SessionAdvisor();
        Advice? stay = null;
        for (var t = 0; t <= 8; t++)
            stay = advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        Ok(stay is { Cause: AdviceCause.Network }, "minimum time: loss 8 % shows Network at 8 s");
        Advice? at15 = null, at16b = null;
        for (var t = 9; t <= 16; t++)
        {
            var v = advisor.Update(t, AdviceStat(), 60, 60, false);
            if (t == 15) at15 = v;
            if (t == 16) at16b = v;
        }
        Ok(at15 is { Cause: AdviceCause.Network }, "minimum time: when loss ends at 9 s the advice is still shown at 15 s");
        Ok(at16b is null, "minimum time: the advice closes at 16 s, exactly 8 s after it appeared");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 30; t++)
            advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        Advice? at34 = null, at35 = null;
        for (var t = 31; t <= 35; t++)
        {
            var v = advisor.Update(t, AdviceStat(), 60, 60, false);
            if (t == 34) at34 = v;
            if (t == 35) at35 = v;
        }
        Ok(at34 is { Cause: AdviceCause.Network }, "five good seconds: 4 good seconds are not enough (still shown at 34 s after a long run of loss)");
        Ok(at35 is null, "five good seconds: the 5th good second closes a long-shown advice (35 s)");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 8; t++)
            advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        Advice? streak12 = null;
        for (var t = 9; t <= 12; t++)
            streak12 = advisor.Update(t, AdviceStat(), 60, 60, false);
        var bad13 = advisor.Update(13, AdviceStat(loss: 8), 60, 60, false);
        var bad14 = advisor.Update(14, AdviceStat(loss: 8), 60, 60, false);
        Ok(streak12 is { Cause: AdviceCause.Network } && bad13 is { Cause: AdviceCause.Network } && bad14 is { Cause: AdviceCause.Network }, "good streak: 4 good seconds followed by a bad one keep the advice and restart the count");
        Advice? fresh18 = null, fresh19 = null;
        for (var t = 15; t <= 19; t++)
        {
            var v = advisor.Update(t, AdviceStat(), 60, 60, false);
            if (t == 18) fresh18 = v;
            if (t == 19) fresh19 = v;
        }
        Ok(fresh18 is { Cause: AdviceCause.Network }, "good streak: after restarting, 4 fresh good seconds still keep the advice (18 s)");
        Ok(fresh19 is null, "good streak: after restarting, the 5th fresh good second closes it (19 s)");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 9; t++)
            advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        advisor.Dismiss(10);
        Ok(advisor.Current is null, "dismiss: the advice disappears at once");
        Advice? d129 = null, d130 = null;
        for (var t = 11; t <= 130; t++)
        {
            var v = advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
            if (t == 129) d129 = v;
            if (t == 130) d130 = v;
        }
        Ok(d129 is null, "dismiss: the same cause does not come back within 2 minutes (quiet at 129 s)");
        Ok(d130 is { Cause: AdviceCause.Network }, "dismiss: the same cause may come back at exactly 130 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 9; t++)
            advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        advisor.Dismiss(10);
        Advice? recurring129 = null;
        for (var t = 11; t <= 129; t++)
            recurring129 = advisor.Update(t, t <= 20 ? AdviceStat() : AdviceStat(loss: 8), 60, 60, false);
        Ok(recurring129 is null, "dismiss: the same cause quietly returns after 10 good seconds but is still held back at 129 s");
        var recurring130 = advisor.Update(130, AdviceStat(loss: 8), 60, 60, false);
        Ok(recurring130 is { Cause: AdviceCause.Network }, "dismiss: the returning cause shows at 130 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 9; t++)
            advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        advisor.Dismiss(10);
        Advice? host13 = null, host14 = null;
        for (var t = 11; t <= 14; t++)
        {
            var v = advisor.Update(t, AdviceStat(host: 30), 60, 60, false);
            if (t == 13) host13 = v;
            if (t == 14) host14 = v;
        }
        Ok(host13 is null && host14 is { Cause: AdviceCause.Host }, "dismiss silences only the same cause: a Host problem (30 ms) shows at 14 s");

        advisor = new SessionAdvisor();
        advisor.Dismiss(5);
        for (var t = 0; t <= 8; t++)
            at = advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Network }, "dismiss with nothing shown is a harmless no-op: loss advice still shows at 8 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 9; t++)
            at = advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        Ok(at is { Cause: AdviceCause.Network }, "change: Network advice is shown at 8 s before the change");
        advisor.Changed(10);
        Ok(advisor.Current is null, "change: the shown advice ends at once");
        Advice? c17 = null, c18 = null;
        for (var t = 11; t <= 18; t++)
        {
            var v = advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
            if (t == 17) c17 = v;
            if (t == 18) c18 = v;
        }
        Ok(c17 is null, "change: the next 5 seconds count for nothing (nothing at 17 s even though loss is back)");
        Ok(c18 is { Cause: AdviceCause.Network }, "change: 4 bad samples after the 5 ignored seconds show again at 18 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 9; t++)
            advisor.Update(t, AdviceStat(), 60, 60, false);
        for (var t = 10; t <= 12; t++)
            advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        Ok(advisor.Current is null, "change: 3 bad seconds before the change show nothing yet");
        advisor.Changed(12.5);
        Advice? e17 = null, e20 = null, e21 = null;
        for (var t = 13; t <= 21; t++)
        {
            var v = advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
            if (t == 17) e17 = v;
            if (t == 20) e20 = v;
            if (t == 21) e21 = v;
        }
        Ok(e17 is null && e20 is null, "change: history starts over and the 5 ignored seconds do not count (nothing at 17 or 20 s)");
        Ok(e21 is { Cause: AdviceCause.Network }, "change: 4 fresh bad samples after the warm-up show at 21 s");

        advisor = new SessionAdvisor();
        for (var t = 0; t <= 9; t++)
            advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        advisor.Dismiss(10);
        advisor.Changed(11);
        Advice? k129 = null, k130 = null;
        for (var t = 12; t <= 130; t++)
        {
            var v = advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
            if (t == 129) k129 = v;
            if (t == 130) k130 = v;
        }
        Ok(k129 is null, "dismiss then change: the 2 minutes still hold (quiet at 129 s)");
        Ok(k130 is { Cause: AdviceCause.Network }, "dismiss then change: the cause shows again at 130 s");

        advisor = new SessionAdvisor();
        Advice? sw15 = null;
        for (var t = 0; t <= 11; t++)
            advisor.Update(t, AdviceStat(loss: 8), 60, 60, false);
        for (var t = 12; t <= 19; t++)
        {
            var v = advisor.Update(t, AdviceStat(loss: t <= 15 ? 8 : 0, host: 30), 60, 60, false);
            if (t == 15) sw15 = v;
        }
        Ok(sw15 is { Cause: AdviceCause.Network }, "one cause at a time: Host 30 ms is costlier from 12 s but the shown Network advice does not switch");
        var after = advisor.Update(20, AdviceStat(loss: 0, host: 30), 60, 60, false);
        Ok(after is { Cause: AdviceCause.Host }, "one cause at a time: Network is good from 16 s; after 5 good seconds (20 s) it closes and the waiting Host advice shows");

        // ---- robustness ----------------------------------------------------------------

        advisor = new SessionAdvisor();
        var weirdFormat = new VideoFormat(VideoCodec.Hevc, 0, 0, 0, 0);
        var weird = new SessionStats(double.NaN, double.PositiveInfinity, double.NaN, double.NegativeInfinity, double.NaN, double.NaN, double.PositiveInfinity, double.NaN, double.NaN, 0, weirdFormat, "D3D11VA");
        var threw = false;
        var said = false;
        try
        {
            for (var t = 0; t <= 12; t++)
            {
                if (advisor.Update(t, weird, 0, double.NaN, true) is not null)
                    said = true;
            }
        }
        catch (Exception)
        {
            threw = true;
        }
        Ok(!threw && !said, "robustness: non-finite statistics, frame rate 0 and an unknown monitor cause no exception and no advice");

        advisor = new SessionAdvisor();
        var negative = new SessionStats(-1, -4, -2, -5, -9, -3, -1, -20, -1, 0, new VideoFormat(VideoCodec.H264, 0, 0, -5, -100), "D3D11VA");
        threw = false;
        said = false;
        try
        {
            for (var t = 0; t <= 12; t++)
            {
                if (advisor.Update(t, negative, 60, -30, true) is not null)
                    said = true;
            }
        }
        catch (Exception)
        {
            threw = true;
        }
        Ok(!threw && !said, "robustness: negative statistics and an odd monitor rate cause no exception and no advice");

        advisor = new SessionAdvisor();
        var partly = new SessionStats(60, double.NaN, double.NaN, double.NaN, 0, double.NaN, double.NaN, 0, double.NaN, 0, new VideoFormat(VideoCodec.Hevc, 0, 0, 60, 0), "D3D11VA");
        threw = false;
        said = false;
        try
        {
            for (var t = 0; t <= 12; t++)
            {
                if (advisor.Update(t, partly, 60, 60, true) is not null)
                    said = true;
            }
        }
        catch (Exception)
        {
            threw = true;
        }
        Ok(!threw && !said, "robustness: missing measurements at a normal frame rate (non-finite values, target 0) cause no exception and no advice");
    }

    // ---------------------------------------------------------------- picture modes

    private static DevicePicture PictureGame(int hz, params VideoCodec[] shared) => PictureModes.Resolve(PictureMode.Game, 2560, 1440, hz, shared);

    private void PictureChecks()
    {
        // ---- presets
        Ok(PictureModes.All.SequenceEqual(new[] { PictureMode.Clear, PictureMode.Game, PictureMode.Saver, PictureMode.Custom }), "picture modes: four presets in picker order (Clear, Game, Saver, Custom)");
        Ok(PictureModes.Label(PictureMode.Clear) == "清晰" && PictureModes.Label(PictureMode.Game) == "游戏" && PictureModes.Label(PictureMode.Saver) == "省流量" && PictureModes.Label(PictureMode.Custom) == "自定义", "picture modes: Chinese labels");

        var clear = PictureModes.Resolve(PictureMode.Clear, 2560, 1440, 60, [VideoCodec.Hevc, VideoCodec.H264]);
        Ok(clear == new DevicePicture(PictureMode.Clear, "native", 60, 0, "auto"), "clear: native, 60 fps, automatic rate and codec (office and balanced merged)");
        var saver = PictureModes.Resolve(PictureMode.Saver, 3840, 2160, 144, [VideoCodec.Av1]);
        Ok(saver == new DevicePicture(PictureMode.Saver, "1920x1080", 30, 6000, "auto"), "saver: 1920x1080, 30 fps, 6 Mbps, automatic codec");
        var custom = PictureModes.Resolve(PictureMode.Custom, 2560, 1440, 60, null);
        Ok(custom == new DevicePicture(PictureMode.Custom, "native", 60, 0, "auto"), "custom: neutral values with the Custom mode");
        Ok(PictureModes.Resolve((PictureMode)99, 0, 0, 60) == new DevicePicture(PictureMode.Custom, "native", 60, 0, "auto"), "picture modes: an unknown mode number resolves to the Custom defaults");

        var g60 = PictureGame(60);
        Ok(g60 == new DevicePicture(PictureMode.Game, "local", 60, 0, "auto"), "game on 60 Hz with unknown codecs: local resolution, 60 fps, automatic rate and codec");
        Ok(PictureGame(30).Fps == 30 && PictureGame(75).Fps == 60 && PictureGame(90).Fps == 90 && PictureGame(100).Fps == 90, "game rates follow the monitor: 30→30, 75→60, 90→90, 100→90");
        Ok(PictureGame(59).Fps == 60 && PictureGame(119).Fps == 120 && PictureGame(143).Fps == 144, "game rates: monitors reported slightly low (59, 119, 143 Hz) still get 60, 120 and 144 fps");
        Ok(PictureGame(120).Fps == 120 && PictureGame(144).Fps == 144 && PictureGame(165).Fps == 144 && PictureGame(240).Fps == 144, "game rates cap at 144 fps: 120→120, 144→144, 165→144, 240→144");
        Ok(PictureGame(0).Fps == 60 && PictureGame(-5).Fps == 60 && PictureGame(24).Fps == 30, "game with an unknown monitor rate: 60 fps; below 30 Hz: 30 fps");
        Ok(PictureGame(60, VideoCodec.Av1, VideoCodec.Hevc, VideoCodec.H264).Codec == "h264", "game codec: H.264 when both sides can do all three (the least delay)");
        Ok(PictureGame(60, VideoCodec.Av1, VideoCodec.Hevc).Codec == "hevc", "game codec: HEVC when H.264 is not shared by both sides");
        Ok(PictureGame(60, VideoCodec.Av1).Codec == "av1", "game codec: AV1 when it is the only shared codec");
        Ok(PictureGame(60).Codec == "auto" && PictureGame(60, (VideoCodec)99).Codec == "auto" && PictureModes.Resolve(PictureMode.Game, 0, 0, 60, null).Codec == "auto", "game codec: automatic when no usable shared codec is known");
        Ok(PictureGame(144, VideoCodec.Hevc, VideoCodec.H264) == new DevicePicture(PictureMode.Game, "local", 144, 0, "h264"), "game on 144 Hz with shared HEVC and H.264: local resolution, 144 fps, H.264, automatic rate");

        // ---- identify
        Ok(PictureModes.Identify("native", 60, 0, "auto", 2560, 1440, 120) == PictureMode.Clear, "identify: native, 60 fps, automatic rate, automatic codec is Clear");
        Ok(PictureModes.Identify("native", 60, 0, "h264", 2560, 1440, 60) == PictureMode.Custom, "identify: native, 60 fps, automatic rate, H.264 is Custom (Clear uses automatic codec)");
        Ok(PictureModes.Identify("1920x1080", 30, 6000, "auto", 2560, 1440, 60) == PictureMode.Saver, "identify: 1920x1080, 30 fps, 6 Mbps, automatic is Saver");
        Ok(PictureModes.Identify("local", 60, 0, "auto", 2560, 1440, 60) == PictureMode.Game, "identify: local, 60 fps, automatic rate and codec on 60 Hz is Game");
        Ok(PictureModes.Identify("local", 144, 0, "h264", 2560, 1440, 144, [VideoCodec.H264]) == PictureMode.Game && PictureModes.Identify("local", 120, 0, "hevc", 0, 0, 120, [VideoCodec.Hevc, VideoCodec.Av1]) == PictureMode.Game, "identify: Game with the monitor's top rate and the shared codec it resolves to");
        Ok(PictureModes.Identify("local", 60, 0, "auto", 0, 0, 59) == PictureMode.Game && PictureModes.Identify("local", 30, 0, "auto", 0, 0, 30) == PictureMode.Game, "identify: Game on a 59 Hz monitor (60 fps) and on a 30 Hz monitor (30 fps)");
        Ok(PictureModes.Identify("local", 60, 0, "h264", 2560, 1440, 60) == PictureMode.Custom, "identify: local with H.264 on 60 Hz is Custom while codecs are unknown (Game would resolve to automatic)");
        Ok(PictureModes.Identify("2560x1440", 60, 0, "auto", 2560, 1440, 60) == PictureMode.Custom, "identify: 2560x1440 at 60 fps is Custom");
        Ok(PictureModes.Identify("bogus", 60, 0, "auto", 0, 0, 60) == PictureMode.Custom && PictureModes.Identify(null, 45, -1, "vp9", 0, 0, 60) == PictureMode.Custom && PictureModes.Identify("native", 60, 0, "AUTO", 0, 0, 60) == PictureMode.Custom, "identify: unknown or wrongly spelled values are Custom, never a throw");
        Ok(PictureModes.Identify(new DevicePicture(PictureMode.Saver, "1920x1080", 30, 6000, "auto"), 0, 0, 60) == PictureMode.Saver && PictureModes.Identify((DevicePicture?)null, 0, 0, 60) == PictureMode.Custom, "identify: the picture overload names Saver and treats null as Custom");
        Ok(PictureModes.Identify(new DevicePicture(PictureMode.Custom, "native", 60, 0, "auto"), 0, 0, 60) == PictureMode.Clear, "identify: values equal to Clear are named Clear even when stored with the Custom mode");

        // ---- memory per device
        var settings = new LumioSettings();
        var devices = new Dictionary<string, DevicePicture>();
        var none = new DevicePicture(PictureMode.Clear, "native", 60, 0, "auto");
        var first = PictureModes.Get(devices, "tv", settings);
        Ok(first == none, "memory: a device without an entry uses the general settings (defaults are native, 60 fps, automatic rate and codec, named Clear)");
        Ok(PictureModes.Get(null, "tv", settings) == none && PictureModes.Get(devices, null, settings) == none && PictureModes.Get(devices, "", settings) == none, "memory: a missing dictionary, missing device id or empty id falls back to defaults without throwing");
        Ok(PictureModes.Get(new Dictionary<string, DevicePicture>(), "tv", null) == none, "memory: missing settings fall back to the built-in defaults");

        settings.Fps = 30;
        settings.Resolution = "1920x1080";
        settings.BitrateKbps = 6000;
        Ok(PictureModes.Get(devices, "tv", settings) == new DevicePicture(PictureMode.Saver, "1920x1080", 30, 6000, "auto"), "memory: a device without an entry follows a change of the general settings (and is named Saver)");
        settings.Resolution = "local";
        settings.Fps = 120;
        settings.BitrateKbps = 0;
        settings.Codec = "hevc";
        Ok(PictureModes.Get(devices, "tv", settings) == new DevicePicture(PictureMode.Custom, "local", 120, 0, "hevc"), "memory: general settings that match no preset follow as Custom");
        settings.Resolution = "vga";
        settings.Fps = 45;
        settings.BitrateKbps = -1;
        settings.Codec = "vp9";
        Ok(PictureModes.Get(devices, "tv", settings) == none, "memory: broken general settings fall back to the built-in defaults field by field");
        settings = new LumioSettings();

        var gamePicture = PictureGame(144, VideoCodec.Hevc, VideoCodec.H264);
        PictureModes.Set(devices, "desk", gamePicture);
        Ok(PictureModes.Get(devices, "desk", settings) == gamePicture && gamePicture.Mode == PictureMode.Game, "memory: a saved Game preset comes back unchanged");
        var customPicture = new DevicePicture(PictureMode.Custom, "2560x1440", 90, 12000, "av1");
        PictureModes.Set(devices, "laptop", customPicture);
        Ok(PictureModes.Get(devices, "laptop", settings) == customPicture, "memory: saved custom values come back as Custom");
        Ok(PictureModes.Get(devices, "phone", settings) == none && devices.Count == 2, "memory: a new device uses the general settings and does not disturb saved entries");
        settings.Resolution = "1920x1080";
        settings.Fps = 30;
        settings.BitrateKbps = 6000;
        Ok(PictureModes.Get(devices, "desk", settings) == gamePicture && PictureModes.Get(devices, "phone", settings) == new DevicePicture(PictureMode.Saver, "1920x1080", 30, 6000, "auto"), "memory: a saved preset ignores general changes while a device without one follows them");
        settings = new LumioSettings();

        var manual = new DevicePicture(PictureMode.Custom, "1920x1080", 60, 8500, "hevc");
        var manualMap = new Dictionary<string, DevicePicture> { ["m"] = manual };
        Ok(PictureModes.Get(manualMap, "m", null) == manual, "memory: a custom picture with a manual rate between 2 and 150 Mbps is kept");
        Ok(PictureModes.Get(new Dictionary<string, DevicePicture> { ["g"] = new(PictureMode.Game, "local", 144, 0, "hevc") }, "g", null) == new DevicePicture(PictureMode.Game, "local", 144, 0, "hevc") && PictureModes.Get(new Dictionary<string, DevicePicture> { ["g"] = new(PictureMode.Game, "local", 30, 0, "auto") }, "g", null) == new DevicePicture(PictureMode.Game, "local", 30, 0, "auto"), "memory: valid Game entries on any allowed rate and codec are kept");

        var brokenMap = new Dictionary<string, DevicePicture>
        {
            ["mode"] = new((PictureMode)99, "native", 60, 0, "auto"),
            ["resolution"] = new(PictureMode.Clear, "vga", 60, 0, "auto"),
            ["fps"] = new(PictureMode.Clear, "native", 45, 0, "auto"),
            ["bitrate-high"] = new(PictureMode.Clear, "native", 60, 500000, "auto"),
            ["bitrate-low"] = new(PictureMode.Clear, "native", 60, 1500, "auto"),
            ["codec"] = new(PictureMode.Clear, "native", 60, 0, "vp9"),
            ["null-picture"] = null!,
            ["null-resolution"] = new(PictureMode.Clear, null!, 60, 0, "auto"),
            ["null-codec"] = new(PictureMode.Custom, "native", 60, 0, null!),
        };
        var allBrokenFallBack = true;
        // Get moves the used device to the newest position, so the keys are copied before iterating.
        foreach (var id in brokenMap.Keys.ToList())
        {
            if (PictureModes.Get(brokenMap, id, null) != none)
                allBrokenFallBack = false;
        }
        Ok(allBrokenFallBack, "memory: broken stored entries (unknown mode, bad resolution, fps 45, rate 1500 or 500000, codec vp9, null picture or strings) fall back to defaults");

        var lieMap = new Dictionary<string, DevicePicture>
        {
            ["clear-lie"] = new(PictureMode.Clear, "native", 60, 0, "h264"),
            ["clear-lie2"] = new(PictureMode.Clear, "native", 60, 0, "hevc"),
            ["saver-lie"] = new(PictureMode.Saver, "1920x1080", 60, 6000, "auto"),
            ["game-lie"] = new(PictureMode.Game, "native", 120, 0, "h264"),
            ["game-rate-lie"] = new(PictureMode.Game, "local", 240, 0, "h264"),
            ["game-rate-lie2"] = new(PictureMode.Game, "local", 60, 8000, "h264"),
        };
        var allLiesFallBack = true;
        foreach (var id in lieMap.Keys.ToList())
        {
            if (PictureModes.Get(lieMap, id, null) != none)
                allLiesFallBack = false;
        }
        Ok(allLiesFallBack, "memory: a stored preset whose values do not match that preset falls back to defaults");
        Ok(PictureModes.Get(lieMap, "clear-lie", new LumioSettings { Resolution = "1920x1080", Fps = 30, BitrateKbps = 6000 }) == new DevicePicture(PictureMode.Saver, "1920x1080", 30, 6000, "auto"), "memory: a broken entry falls back to the general settings, not to hard-wired values");

        var keepMap = new Dictionary<string, DevicePicture> { ["mine"] = new(PictureMode.Custom, "native", 60, 0, "auto") };
        Ok(PictureModes.Get(keepMap, "mine", null) == new DevicePicture(PictureMode.Custom, "native", 60, 0, "auto"), "memory: a Custom entry that happens to equal Clear stays Custom");

        // ---- Set / Forget / limits
        var threw = false;
        try
        {
            PictureModes.Set(null, "x", gamePicture);
            PictureModes.Set(devices, null, gamePicture);
            PictureModes.Set(devices, "", gamePicture);
            PictureModes.Set(devices, "x", null);
        }
        catch (Exception)
        {
            threw = true;
        }
        Ok(!threw && devices.Count == 2 && !devices.ContainsKey("x") && !devices.ContainsKey(""), "memory: Set with a missing dictionary, missing device id or missing picture is a harmless no-op");

        Ok(PictureModes.Forget(devices, "laptop") && devices.Count == 1 && !devices.ContainsKey("laptop"), "memory: Forget removes a saved picture and returns true");
        Ok(!PictureModes.Forget(devices, "laptop") && !PictureModes.Forget(devices, null) && !PictureModes.Forget(devices, "") && !PictureModes.Forget(null, "desk"), "memory: Forget of a missing device, missing id or missing dictionary returns false");
        Ok(PictureModes.Get(devices, "laptop", settings) == none && devices.Count == 1, "memory: a forgotten device uses the general settings again");

        var clearPicture = PictureModes.Resolve(PictureMode.Clear, 2560, 1440, 60);
        PictureModes.Set(devices, "monitor", clearPicture);
        Ok(PictureModes.Get(devices, "monitor", settings) == clearPicture && clearPicture.Mode == PictureMode.Clear, "memory: a saved Clear preset comes back unchanged");

        Ok(PictureModes.MaxDevices == 100, "memory: at most 100 devices keep their own picture");
        var many = new Dictionary<string, DevicePicture>();
        for (var i = 0; i < 100; i++)
            PictureModes.Set(many, $"dev{i}", new DevicePicture(PictureMode.Custom, "1920x1080", 60, 8000 + i, "hevc"));
        Ok(many.Count == 100 && many.ContainsKey("dev0") && many.ContainsKey("dev99"), "memory: 100 devices are all kept");
        PictureModes.Set(many, "dev100", new DevicePicture(PictureMode.Custom, "1920x1080", 60, 8100, "hevc"));
        Ok(many.Count == 100 && !many.ContainsKey("dev0") && many.ContainsKey("dev1") && many.ContainsKey("dev100"), "memory: the 101st device drops the least recently used entry (dev0)");

        var lru = new Dictionary<string, DevicePicture>();
        for (var i = 0; i < 100; i++)
            PictureModes.Set(lru, $"dev{i}", new DevicePicture(PictureMode.Custom, "1920x1080", 60, 8000 + i, "hevc"));
        var used0 = PictureModes.Get(lru, "dev0", null);
        PictureModes.Set(lru, "dev100", new DevicePicture(PictureMode.Custom, "1920x1080", 60, 8100, "hevc"));
        Ok(used0 is not null && lru.Count == 100 && lru.ContainsKey("dev0") && !lru.ContainsKey("dev1") && lru.ContainsKey("dev100"), "memory: using an old device (Get) makes it the newest, so dev1 is dropped instead of dev0");

        var upd = new Dictionary<string, DevicePicture>();
        for (var i = 0; i < 100; i++)
            PictureModes.Set(upd, $"dev{i}", new DevicePicture(PictureMode.Custom, "1920x1080", 60, 8000 + i, "hevc"));
        var newer = new DevicePicture(PictureMode.Custom, "1280x720", 30, 4000, "h264");
        PictureModes.Set(upd, "dev0", newer);
        PictureModes.Set(upd, "dev100", new DevicePicture(PictureMode.Custom, "1920x1080", 60, 8100, "hevc"));
        Ok(upd.Count == 100 && upd.TryGetValue("dev0", out var kept0) && kept0 == newer && !upd.ContainsKey("dev1") && upd.ContainsKey("dev100"), "memory: saving an existing device updates it, makes it the newest, and drops dev1 when a 101st arrives");

        var over = new Dictionary<string, DevicePicture>();
        for (var i = 0; i < 105; i++)
            over[$"d{i}"] = new DevicePicture(PictureMode.Custom, "1920x1080", 60, 8000 + i, "hevc");
        PictureModes.Set(over, "new", new DevicePicture(PictureMode.Custom, "1920x1080", 60, 9000, "hevc"));
        Ok(over.Count == 100 && !over.ContainsKey("d4") && !over.ContainsKey("d5") && over.ContainsKey("d6") && over.ContainsKey("new"), "memory: a pre-filled map over 100 is trimmed to the newest 100 on the next save");

        var brokenLru = new Dictionary<string, DevicePicture>();
        for (var i = 0; i < 100; i++)
            brokenLru[$"dev{i}"] = new DevicePicture(PictureMode.Custom, "1920x1080", 60, 8000 + i, "hevc");
        brokenLru["dev0"] = new DevicePicture((PictureMode)42, "1920x1080", 60, 8000, "hevc");
        var fallback0 = PictureModes.Get(brokenLru, "dev0", null);
        PictureModes.Set(brokenLru, "dev100", new DevicePicture(PictureMode.Custom, "1920x1080", 60, 8100, "hevc"));
        Ok(fallback0 == none && brokenLru.Count == 100 && brokenLru.ContainsKey("dev0") && !brokenLru.ContainsKey("dev1"), "memory: a broken entry still counts as the device being used (dev0 stays, dev1 leaves)");

        // ---- JSON: names in the file, unknown names read as Custom ----------------------
        var jsonOptions = new JsonSerializerOptions();
        var saved = new Dictionary<string, DevicePicture>
        {
            ["good"] = new(PictureMode.Clear, "native", 60, 0, "auto"),
            ["game"] = new(PictureMode.Game, "local", 144, 0, "h264"),
            ["saver"] = new(PictureMode.Saver, "1920x1080", 30, 6000, "auto"),
        };
        var json = JsonSerializer.Serialize(saved, jsonOptions);
        Ok(json.Contains("\"Mode\":\"Clear\"", StringComparison.Ordinal) && json.Contains("\"Mode\":\"Game\"", StringComparison.Ordinal) && json.Contains("\"Mode\":\"Saver\"", StringComparison.Ordinal) && !json.Contains("\"Mode\":0", StringComparison.Ordinal), "json: modes are written by name (Clear, Game, Saver), not as numbers");
        var back = JsonSerializer.Deserialize<Dictionary<string, DevicePicture>>(json, jsonOptions);
        Ok(back is not null && back.Count == 3 && back["good"] == saved["good"] && back["game"] == saved["game"] && back["saver"] == saved["saver"], "json: saved devices come back unchanged");
        Ok(Attribute.IsDefined(typeof(PictureMode), typeof(System.Text.Json.Serialization.JsonConverterAttribute)), "json: PictureMode carries a converter attribute");

        var raw = """
            {"good":{"Mode":"Game","Resolution":"local","Fps":144,"BitrateKbps":0,"Codec":"h264"},"bad-name":{"Mode":"Office","Resolution":"native","Fps":60,"BitrateKbps":0,"Codec":"auto"},"bad-old":{"Mode":"Balanced","Resolution":"native","Fps":60,"BitrateKbps":0,"Codec":"auto"},"bad-number":{"Mode":7,"Resolution":"native","Fps":60,"BitrateKbps":0,"Codec":"auto"},"bad-null":{"Mode":null,"Resolution":"native","Fps":60,"BitrateKbps":0,"Codec":"auto"},"bad-value":{"Mode":"Clear","Resolution":"vga","Fps":45,"BitrateKbps":-3,"Codec":"vp9"}}
            """;
        Dictionary<string, DevicePicture>? mixed = null;
        var jsonThrew = false;
        try
        {
            mixed = JsonSerializer.Deserialize<Dictionary<string, DevicePicture>>(raw, jsonOptions);
        }
        catch (Exception)
        {
            jsonThrew = true;
        }
        Ok(!jsonThrew && mixed is not null && mixed.Count == 6, "json: a dictionary with broken entries next to a good one still reads whole");
        Ok(mixed is not null && mixed.TryGetValue("good", out var goodSaved) && goodSaved == new DevicePicture(PictureMode.Game, "local", 144, 0, "h264"), "json: the good entry next to broken ones is unchanged");
        Ok(mixed is not null && mixed.TryGetValue("bad-name", out var badName) && badName.Mode == PictureMode.Custom && badName.Resolution == "native" && badName.Fps == 60, "json: an unknown mode name (Office) reads as Custom instead of failing the whole file");
        Ok(mixed is not null && mixed.TryGetValue("bad-old", out var badOld) && badOld.Mode == PictureMode.Custom, "json: the retired name Balanced reads as Custom");
        Ok(mixed is not null && mixed.TryGetValue("bad-number", out var badNumber) && badNumber.Mode == PictureMode.Custom && mixed.TryGetValue("bad-null", out var badNull) && badNull.Mode == PictureMode.Custom, "json: a numeric or null mode reads as Custom");
        Ok(mixed is not null && mixed.TryGetValue("bad-value", out var badValue) && badValue.Mode == PictureMode.Clear && PictureModes.Get(mixed, "bad-value", null) == none, "json: an entry with a valid name but broken values is read, then Get falls back to the default picture");
        Ok(mixed is not null && mixed.TryGetValue("bad-name", out var badNamed) && PictureModes.Get(mixed, "bad-name", null) == badNamed && badNamed.Mode == PictureMode.Custom, "json: Get keeps the unknown-name entry as Custom (its values are valid)");
        Ok(mixed is not null && PictureModes.Get(mixed, "good", null) == new DevicePicture(PictureMode.Game, "local", 144, 0, "h264"), "json: after reading a mixed dictionary the good device still resolves to its saved Game picture");

        var unknownWritten = JsonSerializer.Serialize(new DevicePicture((PictureMode)99, "native", 60, 0, "auto"), jsonOptions);
        Ok(unknownWritten.Contains("\"Mode\":\"Custom\"", StringComparison.Ordinal), "json: an undefined mode value is written as Custom");
    }
}
