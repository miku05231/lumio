namespace Lumio.Core;

/// <summary>
/// Host bitrate and FEC control from the one-second viewer reports (PROTOCOL.md 5).
/// One call per report plus <see cref="Congested"/>; no clocks, no threads.
/// The same integer arithmetic runs in RateController.kt on Android, and both sides
/// replay docs/rate-vectors.json in their tests.
/// </summary>
/// <remarks>
/// Model: the bitrate is a wire budget in kbit/s, FEC parity included, as on Android.
/// A bad report falls at once to what really arrived (or by a fifth when there is no
/// arrival figure), remembers the rate that was offered when the link went bad, and
/// climbs back quickly to a little below it; above the measured capacity it only
/// probes gently. A single lost-frame second without delay is plain loss: raise FEC
/// and keep the rate. A viewer's render wait (queueMs) is in the report but never
/// moves the rate: waiting for the display is not congestion on the link.
/// What arrived only measures the link when the link was in use. When the shards the
/// report offers are under 60% of the rate that report belongs to, RTT delay changes
/// nothing by itself, and only lost-frame seconds in a row cut: by a fifth, never
/// below 1.5x what was offered, without learning a capacity. The remembered failure
/// rate is forgotten after <see cref="ForgetSeconds"/> quiet reports, so the
/// controller can explore again when a network changes.
/// </remarks>
sealed class RateController
{
    public const int FloorKbps = 2000, MinManualKbps = 500, MaxManualKbps = 500_000;
    public const int MinFecPercent = 5, MaxFecPercent = 40;
    /// <summary>Share of the wire budget spent on protection before the first report.</summary>
    public const int InitialFecPercent = 10;
    /// <summary>Quiet reports after which the remembered failure rate is forgotten.</summary>
    public const int ForgetSeconds = 20;

    int _maximum;
    long _bitrate;
    int _fec = 10;
    double _baseRtt = double.MaxValue, _lastRtt;
    int _thinBad, _spike, _bad, _quiet;
    int _failKbps, _capKbps, _aboveCap;
    int _hist1, _hist2;

    public bool Automatic { get; private set; }
    public int BitrateKbps => (int)_bitrate;
    public int FecPercent => _fec;
    public double LossPercent { get; private set; }
    /// <summary>Rate offered when the link last went bad; 0 when none is remembered.</summary>
    public int RememberedKbps => _failKbps;
    /// <summary>Wire rate measured at the last overloaded report; 0 when unknown.</summary>
    public int MeasuredKbps => _capKbps;

    public RateController(int maximumKbps, bool automatic) => SetMaximum(maximumKbps, automatic);

    public static int AutomaticMaximum(VideoCodec codec, int width, int height, int fps)
    {
        double bpp = codec switch { VideoCodec.H264 => 0.10, VideoCodec.Hevc => 0.07, _ => 0.055 };
        double counted = fps <= 60 ? fps : 60 + (fps - 60) * 0.6;
        return (int)Math.Clamp(width * (double)height * counted * bpp / 1000, 5000, 120_000);
    }

    public void SetMaximum(int kbps, bool automatic)
    {
        Automatic = automatic;
        _maximum = Math.Clamp(kbps, automatic ? FloorKbps : MinManualKbps, MaxManualKbps);
        _bitrate = _maximum;
        _thinBad = _spike = _bad = _quiet = 0;
        _failKbps = _capKbps = _aboveCap = 0;
        _hist1 = _hist2 = _maximum;
    }

    /// <summary>The payload rate handed to the encoder: wire budget minus audio and FEC, never below 1 Mbit/s.</summary>
    public int EncoderKbps(bool audio) => EncoderFor(BitrateKbps, _fec, audio);

    /// <summary>Payload rate for a wire budget, the same conversion Android's encoderKbps() uses.</summary>
    public static int EncoderFor(int kbps, int fecPercent, bool audio)
    {
        long budget = kbps - (audio ? 160 : 0);
        if (budget < 0) budget = 0;
        long encoder = budget * 100 / (100 + fecPercent);
        if (encoder < 1000) encoder = 1000;
        return (int)encoder;
    }

    /// <summary>One report per second. Returns true when bitrate or FEC share changed.</summary>
    public bool Report(long framesOk, long framesLost, long shardsLost, long shardsTotal, double queueMs, double rttMs, int shardBytes = Datagram.DefaultSize)
    {
        if (framesOk < 0) framesOk = 0;
        if (framesLost < 0) framesLost = 0;
        if (shardsLost < 0) shardsLost = 0;
        if (shardsTotal < 0) shardsTotal = 0;
        if (!double.IsFinite(queueMs) || queueMs < 0) queueMs = 0;
        if (!double.IsFinite(rttMs) || rttMs < 0) rttMs = 0;
        if (shardBytes < 1) shardBytes = Datagram.DefaultSize;

        int before = BitrateKbps;
        int air = _hist2;
        long frames = framesOk + framesLost;
        double loss = shardsTotal > 0 ? Math.Clamp((double)shardsLost / shardsTotal, 0.0, 1.0) : 0.0;
        LossPercent = loss * 100.0;

        // Protection follows shard loss: up at once, down one point per quiet second.
        int wanted = Math.Clamp((int)(loss * 300.0) + MinFecPercent, MinFecPercent, MaxFecPercent);
        int fec = wanted > _fec ? wanted : Math.Max(wanted, _fec - 1);
        bool changed = fec != _fec;
        _fec = fec;

        // RTT well above the quiet baseline and not falling means a queue is building or standing
        // on the path. A falling RTT is a queue draining after a cut: do not cut again for it.
        // queueMs is the viewer's wait for its display; it is deliberately not read here.
        if (rttMs > 0) _baseRtt = Math.Min(_baseRtt * 1.02, rttMs);
        bool rising = _lastRtt == 0 || rttMs + 0.05 >= _lastRtt;
        bool delay = rttMs > 0 && rttMs > _baseRtt + Math.Max(8.0, _baseRtt * 0.5) && rising;
        _lastRtt = rttMs;
        bool framesBad = frames > 0 && framesLost * 20 > frames;

        if (!Automatic)
        {
            if (_bitrate != _maximum) { _bitrate = _maximum; changed = true; }
            Shift();
            return changed;
        }

        int low = Math.Min(FloorKbps, _maximum);
        long arrived = 0, offered = 0;
        if (shardsTotal > 0)
        {
            offered = shardsTotal * (long)shardBytes * 8 / 1000;
            if (shardsLost < shardsTotal) arrived = (shardsTotal - shardsLost) * (long)shardBytes * 8 / 1000;
        }

        // A report whose shards are under 60% of the rate it belongs to comes from a link
        // that was mostly idle: neither its arrival figure nor an RTT jump says anything
        // about a queue of ours.
        bool thin = air > 0 && offered * 100 < (long)air * 60;
        if (thin)
        {
            _spike = 0;
            if (framesBad)
            {
                _thinBad++;
                if (_thinBad >= 2)
                {
                    _thinBad = 0;
                    if (before > _failKbps) _failKbps = before;
                    _bad++;
                    _quiet = 0;
                    _aboveCap = 0;
                    long target = before * 4L / 5L;
                    long fromOffered = offered * 3L / 2L;
                    if (target < fromOffered) target = fromOffered;
                    if (target < low) target = low;
                    if (target > _maximum) target = _maximum;
                    _bitrate = target;
                    Shift();
                    return changed || before != BitrateKbps;
                }
                // One lost-frame second while the link is mostly idle does not cut the rate.
                Shift();
                return changed;
            }
            _thinBad = 0;
            // A clean mostly-idle second: delay is ignored, growth and forgetting still happen.
        }
        else
        {
            _thinBad = 0;
            if (framesBad && !delay && shardsLost > 0)
            {
                // Plain loss, no delay: raise protection, keep the rate once.
                // Two such seconds in a row, or a rate that is already marked bad, are not forgiven.
                if (_spike == 0 && _bad == 0)
                {
                    _spike = 1;
                    Shift();
                    return changed;
                }
                _spike = 0;
            }
            else _spike = 0;

            bool bad = framesBad || delay;
            if (bad)
            {
                // An RTT spike with no picture or shard loss to speak of is a precautionary cut:
                // it neither marks the rate as failed nor measures a capacity, so the rate can
                // return quickly once the spike has passed.
                bool lossy = framesBad || (shardsTotal > 0 && shardsLost * 50 > shardsTotal);
                if (lossy && before > _failKbps) _failKbps = before;
                _bad++;
                _quiet = 0;
                _aboveCap = 0;
                long target;
                if (shardsLost > 0 && arrived > 0)
                {
                    target = arrived * 88 / 100;
                    if (lossy) _capKbps = arrived > int.MaxValue ? int.MaxValue : (int)arrived;
                }
                else if (delay && offered > 0 && offered * 100 >= (long)before * 70)
                {
                    // Queueing delay but no drops yet: every sent shard arrived, so what arrived is what was carried.
                    target = offered * 88 / 100;
                }
                else target = before * 4L / 5L;
                if (target > before) target = before;
                if (target < low) target = low;
                if (target > _maximum) target = _maximum;
                _bitrate = target;
                Shift();
                return changed || before != BitrateKbps;
            }
        }

        _bad = 0;
        _quiet++;
        if (_quiet >= ForgetSeconds) { _failKbps = 0; _capKbps = 0; _aboveCap = 0; }
        // Two clean seconds offered above the measured capacity mean the link has changed.
        if (_capKbps > 0 && air > _capKbps) _aboveCap++;
        else _aboveCap = 0;
        if (_aboveCap >= 2) { _capKbps = 0; _aboveCap = 0; }

        long ceiling = _maximum;
        if (_failKbps > 0)
        {
            long c = (long)_failKbps * 95 / 100;
            if (c < ceiling) ceiling = c;
        }
        if (ceiling < low) ceiling = low;
        long b = _bitrate;
        if (b < ceiling)
        {
            long fastBelow = ceiling;
            if (_capKbps > 0)
            {
                long c = (long)_capKbps * 85 / 100;
                if (c < fastBelow) fastBelow = c;
            }
            long next;
            if (b < fastBelow) next = b * 130 / 100;
            else
            {
                long step = b * 1 / 100;
                if (step < 100) step = 100;
                next = b + step;
            }
            if (next > ceiling) next = ceiling;
            if (next > _maximum) next = _maximum;
            if (next > b) _bitrate = next;
        }
        _bitrate = Math.Clamp(_bitrate, low, _maximum);
        Shift();
        return changed || before != BitrateKbps;
    }

    /// <summary>The sender had to empty its queue: the network takes less than is being sent.</summary>
    public bool Congested()
    {
        if (!Automatic) return false;
        int before = BitrateKbps;
        int low = Math.Min(FloorKbps, _maximum);
        if (before <= low) return false;
        if (before > _failKbps) _failKbps = before;
        _bad++;
        _quiet = 0;
        _spike = 0;
        _aboveCap = 0;
        long target = before * 4L / 5L;
        if (target < low) target = low;
        _bitrate = target;
        return before != BitrateKbps;
    }

    void Shift()
    {
        _hist2 = _hist1;
        _hist1 = BitrateKbps;
    }
}
