using Lumio.Core;

namespace Lumio.App.Services;

/// <summary>What is holding a session back.</summary>
public enum AdviceCause
{
    Network,
    Host,
    Decoder,
    Display,
    Bitrate,
}

/// <summary>What the person can do about an advice. A missing action means there is nothing to press.</summary>
public enum AdviceAction
{
    AutomaticBitrate,
    LowerResolution,
    LowerFps,
    SwitchCodec,
}

/// <summary>One calm suggestion with the cause behind it.</summary>
public sealed record Advice(AdviceCause Cause, string Title, string Detail, AdviceAction? Action = null, string? ActionLabel = null);

/// <summary>
/// Watches the once-a-second session statistics and says at most one thing about what is slow,
/// only when it has been bad for 4 of the last 6 seconds, never for the first 5 seconds of a session
/// or after a change, for at least 8 seconds once shown, and only after 5 good seconds again.
/// A still picture (under 5 pictures per second and under 5 % loss) is never a fault.
/// The clock is passed in; nothing here reads time, files or UI.
/// </summary>
public sealed class SessionAdvisor
{
    private const double WarmupSeconds = 5.0;
    private const double ChangeSeconds = 5.0;
    private const int WindowSamples = 6;
    private const int BadNeeded = 4;
    private const double MinimumShowSeconds = 8.0;
    private const int GoodNeeded = 5;
    private const double DismissSeconds = 120.0;

    private const double LossBadPercent = 5.0;
    private const double StillFps = 5.0;
    private const double RttAllowMs = 20.0;
    private const double SlowPaceShare = 0.9;
    private const double MonitorTolerance = 1.03;
    private const double BitrateShortfallShare = 0.7;
    private const double BitrateSignLossPercent = 1.0;

    private readonly List<Sample> _window = new(WindowSamples + 1);
    private readonly double[] _resumeAt = [double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];

    private bool _started;
    private bool _monitorSpent;
    private bool _shownMonitor;
    private double _ignoreUntil;
    private double _baseRtt = double.PositiveInfinity;
    private double _shownAt;
    private int _goodStreak;

    /// <summary>The advice being shown, or null when all is well.</summary>
    public Advice? Current { get; private set; }

    /// <summary>Call once a second with the latest statistics. Returns <see cref="Current"/>.</summary>
    /// <param name="now">Seconds from any fixed origin; only differences matter.</param>
    /// <param name="stats">The latest sample.</param>
    /// <param name="askedFps">Frame rate the person asked for.</param>
    /// <param name="monitorHz">Refresh rate of this monitor, or 0 when unknown.</param>
    /// <param name="bitrateFixed">Whether the person fixed the bitrate instead of leaving it automatic.</param>
    public Advice? Update(double now, SessionStats stats, int askedFps, double monitorHz, bool bitrateFixed)
    {
        if (!double.IsFinite(now))
            return Current;
        if (!_started)
        {
            _started = true;
            _ignoreUntil = now + WarmupSeconds;
        }

        var sample = Measure(stats, askedFps, monitorHz, bitrateFixed);
        if (now < _ignoreUntil)
            return Current;

        _window.Add(sample);
        if (_window.Count > WindowSamples)
            _window.RemoveAt(0);

        if (Current is not null)
        {
            var shown = Current.Cause;
            if (sample.Bad[(int)shown])
            {
                _goodStreak = 0;
                Current = Build(shown, sample, bitrateFixed);
            }
            else
            {
                _goodStreak++;
            }

            if (now - _shownAt >= MinimumShowSeconds && _goodStreak >= GoodNeeded)
            {
                Current = null;
                _goodStreak = 0;
                _shownMonitor = false;
            }
        }

        if (Current is null)
        {
            // With a fixed rate the rate itself is the better advice when both the rate and the network are bad.
            var bitrateEligible = sample.Bad[(int)AdviceCause.Bitrate]
                && now >= _resumeAt[(int)AdviceCause.Bitrate]
                && BadCount(AdviceCause.Bitrate) >= BadNeeded;

            var pick = default(AdviceCause?);
            var pickCost = 0.0;
            for (var i = 0; i < 5; i++)
            {
                if (!sample.Bad[i] || now < _resumeAt[i] || BadCount((AdviceCause)i) < BadNeeded)
                    continue;
                if ((AdviceCause)i == AdviceCause.Network && bitrateEligible)
                    continue;
                // Costs are milliseconds of waiting per second, so slower parts and lost pictures can be compared.
                if (pick is null || sample.Cost[i] > pickCost)
                {
                    pick = (AdviceCause)i;
                    pickCost = sample.Cost[i];
                }
            }
            if (pick is not null)
            {
                Current = Build(pick.Value, sample, bitrateFixed);
                _shownAt = now;
                _goodStreak = 0;
                if (pick.Value == AdviceCause.Display && sample.MonitorWins)
                {
                    // A monitor that cannot show all the sent pictures is mentioned once in this advisor's life.
                    _monitorSpent = true;
                    _shownMonitor = true;
                }
            }
        }
        return Current;
    }

    /// <summary>
    /// The session changed (settings, resolution, codec...). The current advice ends, the next 5 seconds count for nothing,
    /// and the history starts over. The learned round trip, dismissal times and the one-time monitor remark are kept.
    /// </summary>
    public void Changed(double now)
    {
        Current = null;
        _goodStreak = 0;
        _shownMonitor = false;
        _window.Clear();
        if (!double.IsFinite(now))
            return;
        if (!_started)
        {
            _started = true;
            _ignoreUntil = now + WarmupSeconds;
        }
        else
        {
            _ignoreUntil = Math.Max(_ignoreUntil, now + ChangeSeconds);
        }
    }

    /// <summary>The person put the current advice away; the same cause stays quiet for 2 minutes.</summary>
    public void Dismiss(double now)
    {
        if (Current is null)
            return;
        if (double.IsFinite(now))
        {
            var cause = (int)Current.Cause;
            _resumeAt[cause] = Math.Max(_resumeAt[cause], now + DismissSeconds);
        }
        Current = null;
        _goodStreak = 0;
        _shownMonitor = false;
    }

    private int BadCount(AdviceCause cause)
    {
        var index = (int)cause;
        var count = 0;
        foreach (var sample in _window)
        {
            if (sample.Bad[index])
                count++;
        }
        return count;
    }

    // ---------------------------------------------------------------- measuring

    private sealed class Sample
    {
        public readonly bool[] Bad = new bool[5];
        public readonly double[] Cost = new double[5];

        public VideoCodec Codec;
        public double LossPercent;
        public double RttExcessMs;
        public double HostMs;
        public double DecodeMs;
        public double RenderMs;
        public double MonitorHz;
        public double ArrivedPercent;
        public bool LossWins;
        public bool MonitorWins;
    }

    private Sample Measure(SessionStats stats, int askedFps, double monitorHz, bool bitrateFixed)
    {
        var sample = new Sample();
        var format = stats.Format;
        var formatFps = format is not null && format.Fps > 0 ? format.Fps : 0;
        var requestedFps = askedFps is > 0 and <= 1000 ? (double)askedFps : formatFps > 0 ? formatFps : 60.0;
        var streamFps = formatFps > 0 ? formatFps : requestedFps;
        var frameMs = 1000.0 / requestedFps;
        // Pictures actually presented per second (0 when the presenter has nothing fresh to report).
        var presentedFps = Positive(stats.Fps);

        var loss = Positive(stats.LossPercent);
        var rtt = Positive(stats.RttMs);
        var host = Positive(stats.HostMs);
        var network = Positive(stats.NetworkMs);
        var decode = Positive(stats.DecodeMs);
        var render = Positive(stats.RenderMs);
        var hz = double.IsFinite(monitorHz) && monitorHz > 0 ? monitorHz : 0;
        var mbpsKnown = double.IsFinite(stats.Mbps) && stats.Mbps >= 0;
        var mbps = mbpsKnown ? stats.Mbps : 0;

        // The usual round trip creeps toward the latest value, exactly like the rate controller does.
        // It learns even while the screen is still or the warm-up is running, so a still start does not look like a spike.
        if (rtt > 0)
            _baseRtt = Math.Min(_baseRtt * 1.02, rtt);

        // A still picture (few pictures and almost no loss) is not a fault: it carries no bad cause and counts as a good sample.
        // With high loss the few pictures are exactly the symptom to report, so that sample is measured normally.
        if (presentedFps < StillFps && loss < LossBadPercent)
            return sample;

        sample.Codec = format?.Codec ?? VideoCodec.H264;

        // ---- Network: lost data, or a round trip far above its usual value.
        var lossBad = loss >= LossBadPercent;
        var rttBad = rtt > 0 && rtt > 2 * _baseRtt + RttAllowMs;
        var lossCost = lossBad ? loss * 10.0 : 0;
        var rttExcess = rttBad ? Math.Max(0, rtt - _baseRtt) / 2.0 : 0;
        var rttCost = rttBad ? rttExcess * requestedFps : 0;
        sample.Bad[(int)AdviceCause.Network] = lossBad || rttBad;
        sample.Cost[(int)AdviceCause.Network] = lossCost + rttCost;
        sample.LossPercent = loss;
        sample.RttExcessMs = rttExcess;
        sample.LossWins = lossBad && (!rttBad || lossCost >= rttCost);

        // ---- Host: the sender's share is the biggest part and longer than a frame.
        var hostBad = host > frameMs && host > network && host > decode && host > render;
        sample.HostMs = host;
        sample.Bad[(int)AdviceCause.Host] = hostBad;
        sample.Cost[(int)AdviceCause.Host] = hostBad ? host * requestedFps : 0;

        // Pictures shown at nearly the asked pace. A film (24 fps) asked at 60 fps or a monitor that cannot
        // show more is not a decoder or bitrate fault, so both checks need the pace to hold.
        var fullPace = presentedFps >= requestedFps * SlowPaceShare;

        // ---- Decoder: the decode time goes through a pipeline, so one frame per picture is only a problem
        // when the pictures are also late: fewer than 90 % of the asked ones are shown. Two frame times are
        // too slow for the asked rate no matter what is shown.
        var decodeBad = (decode >= frameMs && !fullPace) || decode >= 2.0 * frameMs;
        sample.DecodeMs = decode;
        sample.Bad[(int)AdviceCause.Decoder] = decodeBad;
        sample.Cost[(int)AdviceCause.Decoder] = decodeBad ? decode * requestedFps : 0;

        // ---- Display: a long wait to show, or a monitor that cannot show as many pictures as are sent.
        // The wait is compared with the interval between the pictures actually shown, because a wait can never
        // be longer than that without missing a picture: a 24 fps film asked at 60 fps leaves 41.7 ms per picture
        // (20 ms render wait is normal there and must not be reported as stutter), while 120 fps leaves 8.3 ms.
        // The monitor remark is told at most once in this advisor's life: after it was closed or went away it stays quiet.
        var cadenceFps = presentedFps > 0 && presentedFps < requestedFps ? presentedFps : requestedFps;
        // A fast stream may hold a picture back for one refresh on purpose, to even out the network.
        var renderBad = render > 1000.0 / cadenceFps * (streamFps >= 95 ? 2 : 1);
        var monitorMismatch = hz > 0 && streamFps > hz * MonitorTolerance;
        var monitorBad = monitorMismatch && (!_monitorSpent || _shownMonitor);
        sample.RenderMs = render;
        sample.MonitorHz = hz;
        sample.MonitorWins = monitorBad;
        sample.Bad[(int)AdviceCause.Display] = renderBad || monitorBad;
        sample.Cost[(int)AdviceCause.Display] =
            (renderBad || monitorBad ? render * requestedFps : 0) + (monitorBad ? (1.0 - hz / streamFps) * 1000.0 : 0);

        // ---- Bitrate: a fixed rate far above what arrives, together with a sign from the network in the
        // same second (loss of 1 % or more, or a round trip far above its usual value). A simple picture does
        // not fill a fixed rate even at full pace, so arriving far below the target alone proves nothing.
        // Only judged while pictures flow at (nearly) the asked pace as well: a 24 fps film or a 30 Hz screen
        // carries proportionally fewer bits, and the fixed rate is not the reason for that.
        var targetKbps = format?.BitrateKbps ?? 0;
        var networkSign = loss >= BitrateSignLossPercent || rttBad;
        var bitrateBad = false;
        if (bitrateFixed && targetKbps > 0 && mbpsKnown && fullPace)
        {
            var targetMbps = targetKbps / 1000.0;
            var arrived = sample.ArrivedPercent = mbps / targetMbps * 100.0;
            bitrateBad = arrived < BitrateShortfallShare * 100.0 && networkSign;
            sample.Cost[(int)AdviceCause.Bitrate] = bitrateBad ? (100.0 - arrived) * 10.0 : 0;
        }
        sample.Bad[(int)AdviceCause.Bitrate] = bitrateBad;
        return sample;
    }

    private static double Positive(double value) => double.IsFinite(value) && value > 0 ? value : 0;

    // ---------------------------------------------------------------- words

    private static Advice Build(AdviceCause cause, Sample sample, bool bitrateFixed) => cause switch
    {
        AdviceCause.Network => NetworkAdvice(sample, bitrateFixed),
        AdviceCause.Host => new Advice(AdviceCause.Host, "对方电脑跟不上",
            $"对方电脑每张画面要花 {Number(sample.HostMs, 1, 9999)} 毫秒准备，来不及送出去。降低分辨率会更好。",
            AdviceAction.LowerResolution, "降低分辨率"),
        AdviceCause.Decoder => DecoderAdvice(sample),
        AdviceCause.Display => DisplayAdvice(sample),
        _ => new Advice(AdviceCause.Bitrate, "码率设得偏高",
            $"网络送不到设定的码率，现在只收到 {Number(sample.ArrivedPercent, 0, 100, floor: true)}%。改用自动码率会更好。",
            AdviceAction.AutomaticBitrate, "改用自动码率"),
    };

    private static Advice NetworkAdvice(Sample sample, bool bitrateFixed)
    {
        // An automatic rate adapts by itself, so there is nothing to press; a button would switch that off.
        var action = bitrateFixed ? AdviceAction.AutomaticBitrate : (AdviceAction?)null;
        var label = bitrateFixed ? "改用自动码率" : null;
        if (sample.LossWins)
        {
            var percent = Number(sample.LossPercent, 1, 100);
            return new Advice(AdviceCause.Network, "网络不稳定",
                $"最近有 {percent}% 的数据没有送到。靠近路由器或改用网线会更好。", action, label);
        }
        var ms = Number(sample.RttExcessMs, 1, 9999);
        return new Advice(AdviceCause.Network, "网络延迟偏高",
            $"画面比平时多等了约 {ms} 毫秒。靠近路由器或改用网线会更好。", action, label);
    }

    private static Advice DecoderAdvice(Sample sample)
    {
        var ms = Number(sample.DecodeMs, 1, 9999);
        if (sample.Codec == VideoCodec.H264)
        {
            return new Advice(AdviceCause.Decoder, "这台设备处理偏慢",
                $"这台设备处理每张画面要花 {ms} 毫秒，有些跟不上。降低分辨率会更好。",
                AdviceAction.LowerResolution, "降低分辨率");
        }
        return new Advice(AdviceCause.Decoder, "这台设备处理偏慢",
            $"这台设备处理每张画面要花 {ms} 毫秒，有些跟不上。换一种视频格式会更好。",
            AdviceAction.SwitchCodec, "换一种视频格式");
    }

    private static Advice DisplayAdvice(Sample sample)
    {
        if (sample.MonitorWins)
        {
            var hz = Number(sample.MonitorHz, 1, 1000);
            return new Advice(AdviceCause.Display, "屏幕刷新跟不上",
                $"这块屏幕每秒只能显示 {hz} 张画面，跟不上现在送来的数量。降低帧率会更好。",
                AdviceAction.LowerFps, "降低帧率");
        }
        var ms = Number(sample.RenderMs, 1, 9999);
        return new Advice(AdviceCause.Display, "画面显示有点慢",
            $"每张画面显示前要等 {ms} 毫秒，看起来会不太连贯。降低帧率会更好。",
            AdviceAction.LowerFps, "降低帧率");
    }

    private static int Number(double value, int min, int max, bool floor = false)
    {
        var rounded = floor ? Math.Floor(value) : Math.Round(value);
        return (int)Math.Clamp(rounded, min, max);
    }
}
