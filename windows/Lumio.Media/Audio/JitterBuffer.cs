using Concentus;

namespace Lumio.Media;

/// <summary>
/// Orders arriving Opus packets, decides how much to hold back, conceals losses and yields decoded 10 ms frames.
/// All time comes in as arguments, so it can be driven by a simulation.
/// </summary>
internal sealed class JitterBuffer : IDisposable
{
    public const double MinimumMs = 20, MaximumMs = 120, StartMs = 30;
    // Two and a half seconds of history: long enough for a stable delay estimate, short enough that a stall or a
    // burst of late packets leaves it again within a couple of seconds instead of pinning the target at its ceiling.
    private const int Slots = 256, FrameMs = 10, Window = 250;

    private struct Slot { public byte[]? Data; public int Length; public uint Sequence; public bool Filled; }

    private readonly object _gate = new();
    private readonly Slot[] _slots = new Slot[Slots];
    private readonly IOpusDecoder _decoder;
    private readonly byte[] _packet = new byte[AudioFormat.MaxPacket], _following = new byte[AudioFormat.MaxPacket];
    private readonly float[] _second = new float[AudioFormat.FrameSamples];
    private readonly double[] _lateness = new double[Window], _sorted = new double[Window];
    private int _latenessCount, _latenessAt;
    private double _transitFloor = double.MaxValue, _transitFloorNext = double.MaxValue;
    private uint _next, _highest;
    private bool _any, _playing;
    private int _underrun, _sinceSkip;
    private double _underrunPenalty;

    public double TargetMs { get; private set; } = StartMs;
    public long Received { get; private set; }
    public long Concealed { get; private set; }
    public long Underruns { get; private set; }
    public long Late { get; private set; }
    public long Skipped { get; private set; }
    public bool Playing { get { lock (_gate) return _playing; } }

    public JitterBuffer() => _decoder = OpusCodecFactory.CreateDecoder(AudioFormat.Rate, AudioFormat.Channels);

    /// <summary>Audio waiting here, holes included.</summary>
    public double LevelMs { get { lock (_gate) return Level * FrameMs; } }

    private int Level => _any ? Math.Max(0, (int)(_highest - _next) + 1) : 0;

    public void Submit(uint sequence, ReadOnlySpan<byte> opus, long nowTicks)
    {
        if (opus.IsEmpty || opus.Length > AudioFormat.MaxPacket) return;
        lock (_gate)
        {
            Received++;
            if (!_any || (int)(sequence - _next) > Slots - 8 || (int)(_next - sequence) > Slots)
            {
                // First packet, or a jump that no buffer can bridge: start over here.
                for (var i = 0; i < Slots; i++) _slots[i].Filled = false;
                (_next, _highest, _any, _playing) = (sequence, sequence, true, false);
                _latenessCount = 0;
                _transitFloor = _transitFloorNext = double.MaxValue;
            }

            Measure(sequence, nowTicks);
            if ((int)(sequence - _next) < 0)
            {
                Late++;
                return;
            }

            ref var slot = ref _slots[sequence % Slots];
            slot.Data ??= new byte[AudioFormat.MaxPacket];
            opus.CopyTo(slot.Data);
            (slot.Length, slot.Sequence, slot.Filled) = (opus.Length, sequence, true);
            if ((int)(sequence - _highest) > 0) _highest = sequence;
        }
    }

    /// <summary>Learns how late packets come compared with the fastest ones.</summary>
    private void Measure(uint sequence, long nowTicks)
    {
        var transit = Clock.Ms(nowTicks) - sequence * (double)FrameMs;
        // The floor is taken from two overlapping halves, so that it follows clock drift.
        _transitFloor = Math.Min(_transitFloor, transit);
        _transitFloorNext = Math.Min(_transitFloorNext, transit);
        _lateness[_latenessAt] = transit - _transitFloor;
        _latenessAt = (_latenessAt + 1) % Window;
        _latenessCount = Math.Min(_latenessCount + 1, Window);
        if (_latenessAt == 0) (_transitFloor, _transitFloorNext) = (_transitFloorNext, transit);
        if (_latenessAt % 25 != 0) return;

        Array.Copy(_lateness, _sorted, _latenessCount);
        Array.Sort(_sorted, 0, _latenessCount);
        var usual = _sorted[(int)((_latenessCount - 1) * 0.985)];
        _underrunPenalty = Math.Max(0, _underrunPenalty - 0.25);
        // One frame is being played while the next one travels, plus a little for the scheduler.
        var wanted = usual + FrameMs + 4 + _underrunPenalty;
        if (_latenessCount < 100) wanted = Math.Max(wanted, StartMs);
        // Up at once; when the network calms down again the target follows it with a time constant of about a second
        // (four updates), so a burst's cost in delay is paid back rather than kept for half a minute.
        TargetMs = Math.Clamp(wanted > TargetMs ? wanted : TargetMs + (wanted - TargetMs) * 0.25, MinimumMs, MaximumMs);
    }

    /// <summary>Produces the next 480 stereo samples. <paramref name="extraMs"/> is audio already decoded but not yet played.</summary>
    /// <returns>False when the frame is plain silence because nothing is playing.</returns>
    public bool Read(Span<float> pcm, double extraMs)
    {
        int length = 0, followingLength = 0;
        bool skip;
        lock (_gate)
        {
            if (!_playing)
            {
                if (_any && Level * FrameMs + extraMs >= TargetMs)
                {
                    _playing = true;
                    _underrun = 0;
                }
                else
                {
                    pcm.Clear();
                    return false;
                }
            }

            if (Level == 0)
            {
                // Nothing newer has arrived. Do not advance: a packet that is merely late can still be used.
                if (_underrun++ == 0)
                {
                    Underruns++;
                    _underrunPenalty = Math.Min(40, _underrunPenalty + 6);
                }

                if (_underrun > 5)
                {
                    _playing = false;
                    pcm.Clear();
                    return false;
                }
            }
            else
            {
                _underrun = 0;
                length = Take(_next, _packet);
                if (length == 0) followingLength = Take(_next + 1, _following, false);
                _next++;
            }

            // Far too much is waiting, for example after a network stall. Cross-fade over one frame at a time.
            _sinceSkip++;
            skip = length > 0 && _sinceSkip > 10 && Level * FrameMs + extraMs > TargetMs + 35 && _slots[_next % Slots] is { Filled: true } s && s.Sequence == _next;
            if (skip)
            {
                followingLength = Take(_next, _following);
                _next++;
                _sinceSkip = 0;
                Skipped++;
            }
        }

        if (length > 0) Decode(_packet.AsSpan(0, length), pcm, false);
        else
        {
            Concealed++;
            if (followingLength > 0) Decode(_following.AsSpan(0, followingLength), pcm, true);
            else Decode(default, pcm, false);
            if (_underrun > 0) // fade out over the concealed stretch
                for (var i = 0; i < pcm.Length; i++) pcm[i] *= Math.Max(0, 1 - (_underrun - 1 + (float)i / pcm.Length) / 5);
        }

        if (skip)
        {
            Decode(_following.AsSpan(0, followingLength), _second, false);
            for (var i = 0; i < pcm.Length; i += 2)
            {
                var t = (float)i / pcm.Length;
                pcm[i] += (_second[i] - pcm[i]) * t;
                pcm[i + 1] += (_second[i + 1] - pcm[i + 1]) * t;
            }
        }

        return true;
    }

    private int Take(uint sequence, byte[] into, bool remove = true)
    {
        ref var slot = ref _slots[sequence % Slots];
        if (!slot.Filled || slot.Sequence != sequence) return 0;
        slot.Data.AsSpan(0, slot.Length).CopyTo(into);
        if (remove) slot.Filled = false;
        return slot.Length;
    }

    private void Decode(ReadOnlySpan<byte> packet, Span<float> pcm, bool redundancy)
    {
        try
        {
            var n = _decoder.Decode(packet, pcm, AudioFormat.Frame, redundancy);
            if (n < AudioFormat.Frame) pcm[(Math.Max(0, n) * AudioFormat.Channels)..].Clear();
        }
        catch (OpusException ex)
        {
            MediaLog.Debug("Damaged audio packet: " + ex.Message);
            pcm.Clear();
        }
    }

    public void Dispose() => _decoder.Dispose();
}
