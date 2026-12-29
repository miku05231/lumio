namespace Lumio.Core;

/// <summary>Chooses bitrate and FEC share on the host from the reports of the viewer (PROTOCOL.md 5).</summary>
sealed class RateController
{
    public const int FloorKbps = 2000, MinManualKbps = 500, MaxManualKbps = 500_000;

    int _maximum;
    double _bitrate;
    int _fec = 10;
    int _cleanSeconds, _queueGrowth;
    double _lastQueue, _baseRtt = double.MaxValue;

    public bool Automatic { get; private set; }
    public int BitrateKbps => (int)_bitrate;
    public int FecPercent => _fec;
    public double LossPercent { get; private set; }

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
        _cleanSeconds = 0;
    }

    /// <summary>One report per second. Returns true when bitrate or FEC share changed.</summary>
    public bool Report(long framesOk, long framesLost, long shardsLost, long shardsTotal, double queueMs, double rttMs)
    {
        double loss = shardsTotal > 0 ? Math.Clamp((double)shardsLost / shardsTotal, 0, 1) : 0;
        LossPercent = loss * 100;
        long frames = framesOk + framesLost;
        double residual = frames > 0 ? (double)framesLost / frames : 0;

        int wantedFec = Math.Clamp((int)Math.Ceiling(LossPercent * 2.5) + 5, 5, 40);
        int fec = wantedFec > _fec ? wantedFec : Math.Max(wantedFec, _fec - 1);
        bool changed = fec != _fec;
        _fec = fec;

        if (rttMs > 0) _baseRtt = Math.Min(_baseRtt * 1.02, rttMs);
        bool delay = rttMs > 0 && rttMs > 2 * _baseRtt + 20;
        _queueGrowth = queueMs > 20 && queueMs > _lastQueue * 1.1 ? _queueGrowth + 1 : 0;
        _lastQueue = queueMs;
        if (!Automatic) return changed;

        double before = _bitrate;
        if (residual > 0.05 || loss > 0.25 || delay || _queueGrowth >= 2)
        {
            _bitrate = Math.Max(Math.Min(FloorKbps, _maximum), _bitrate * 0.8);
            _cleanSeconds = 0;
            _queueGrowth = 0;
        }
        else if (residual == 0 && ++_cleanSeconds >= 5)
        {
            _bitrate = Math.Min(_maximum, _bitrate * 1.05);
            _cleanSeconds = 0;
        }
        else if (residual > 0) _cleanSeconds = 0;
        return changed || (int)before != (int)_bitrate;
    }

    /// <summary>The sender had to empty its queue: the network takes less than is being sent.</summary>
    public bool Congested()
    {
        _cleanSeconds = 0;
        if (!Automatic) return false;
        int before = BitrateKbps;
        _bitrate = Math.Max(Math.Min(FloorKbps, _maximum), _bitrate * 0.8);
        return before != BitrateKbps;
    }
}
