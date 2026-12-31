namespace Lumio.Media;

/// <summary>
/// Decides at each refresh of the display which of the pictures on their way is shown. Two ways:
/// Tight: the newest one, also when the graphics card needs a moment more for it, as long as it still reaches this refresh.
/// That is the least delay, but a network with jitter brings two pictures in one refresh and none in the next.
/// Even: the older of two finished pictures, the other one waits for the next refresh. That costs up to one refresh.
/// It begins tight and goes over to even only for a fast stream that stumbles again and again because its pictures arrive
/// unevenly. Pictures lost for other reasons, at the start for example, are not helped by waiting. After some seconds, or as
/// soon as the arrivals are even, it tries tight once more; when that fails soon, the next try comes later.
/// On a display of 120 Hz with 5.5 ms of decoding (simulated, close to what a Radeon 780M showed): with 4 ms of jitter 6 of
/// 1000 pictures are lost instead of 61 for 2 ms more delay, with 8 ms 9 instead of 129 for 5 ms; without jitter nothing changes.
/// Not thread-safe. The clock is passed in as milliseconds.
/// </summary>
internal sealed class ShowPolicy
{
    /// <summary>Above this distance between two pictures a refresh of waiting would be felt.</summary>
    public const double FastMs = 10.5;
    private const int Stumbles = 6;
    private const double UnevenMs = 0.8, EvenAgainMs = 0.5, StartMs = 1000;
    private const double StumbleWindowMs = 2000, FirstEvenMs = 4000, LongestEvenMs = 64000, ProvedMs = 10000;

    private readonly Queue<double> _stumbles = new();
    private double _evenUntil = double.NegativeInfinity, _evenMs = FirstEvenMs, _tightSince = double.NegativeInfinity, _fastSince = double.NaN;

    public bool Even { get; private set; }

    /// <summary>Which of <paramref name="finished"/> finished pictures (oldest first) to show; older ones are given up.</summary>
    public static int Pick(int finished, bool even) => even && finished >= 2 ? finished - 2 : finished - 1;

    /// <summary>A picture was shown and <paramref name="skipped"/> were given up for it. Only that is a stumble: uneven distances alone
    /// are normal where the display does not run at a multiple of the stream.</summary>
    /// <param name="arrivalMs">Usual distance between two pictures, 0 when unknown.</param>
    /// <param name="jitterMs">Usual difference of a distance from the usual distance.</param>
    /// <param name="refreshMs">From one refresh of the display to the next. A stream that is faster than its display always loses pictures,
    /// and waiting does not save them.</param>
    public void Shown(double now, int skipped, double arrivalMs, double jitterMs, double refreshMs)
    {
        if (arrivalMs is <= 0 or > FastMs || arrivalMs < refreshMs * 0.9)
        {
            Even = false;
            _fastSince = double.NaN;
            _stumbles.Clear();
            return;
        }

        if (double.IsNaN(_fastSince)) _fastSince = now;
        if (Even)
        {
            if (now < _evenUntil && jitterMs > EvenAgainMs) return;
            Even = false;
            _tightSince = now;
            _stumbles.Clear();
            return;
        }

        if (now - _tightSince > ProvedMs) _evenMs = FirstEvenMs;
        while (_stumbles.Count > 0 && now - _stumbles.Peek() > StumbleWindowMs) _stumbles.Dequeue();
        if (skipped == 0 || jitterMs < UnevenMs || now - _fastSince < StartMs) return;
        _stumbles.Enqueue(now);
        if (_stumbles.Count < Stumbles) return;
        Even = true;
        _evenUntil = now + _evenMs;
        _evenMs = Math.Min(LongestEvenMs, _evenMs * 2);
        _stumbles.Clear();
    }
}
