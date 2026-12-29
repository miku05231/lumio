using System.Numerics;
using System.Runtime.InteropServices;

namespace Lumio.Media;

/// <summary>Windowed-sinc resampler with a continuously adjustable ratio, used to match the sender's clock and the device rate.</summary>
internal sealed class StereoResampler
{
    private const int Taps = 32, Phases = 256;
    private readonly float[] _filter = new float[(Phases + 1) * Taps];
    private readonly float[] _left = new float[4096], _right = new float[4096];
    private readonly double _base;
    private int _count = Taps;
    private double _position; // of the next output sample, relative to the first tap window

    public StereoResampler(int inputRate, int outputRate)
    {
        _base = (double)inputRate / outputRate;
        var cutoff = Math.Min(1.0, (double)outputRate / inputRate) * 0.96;
        for (var p = 0; p <= Phases; p++)
        {
            double sum = 0;
            for (var t = 0; t < Taps; t++)
            {
                var x = t - (Taps / 2 - 1) - (double)p / Phases;
                var a = Math.PI * x * cutoff;
                var sinc = Math.Abs(x) < 1e-9 ? 1 : Math.Sin(a) / a;
                var w = x / (Taps / 2.0);
                var window = Math.Abs(w) >= 1 ? 0 : Bessel(8 * Math.Sqrt(1 - w * w)) / Bessel(8);
                sum += _filter[p * Taps + t] = (float)(sinc * window);
            }

            for (var t = 0; t < Taps; t++) _filter[p * Taps + t] /= (float)sum;
        }
    }

    private static double Bessel(double x)
    {
        double sum = 1, term = 1;
        for (var k = 1; k < 30; k++) sum += term *= x * x / (4.0 * k * k);
        return sum;
    }

    /// <summary>Input samples that wait inside, in frames.</summary>
    public double Pending => Math.Max(0, _count - _position - Taps / 2);

    /// <summary>True when <see cref="Read"/> needs more input to produce another frame.</summary>
    public bool Hungry => (int)_position + Taps > _count;

    public void Write(ReadOnlySpan<float> interleaved)
    {
        var frames = interleaved.Length / 2;
        var drop = Math.Min((int)_position, _count);
        if (_count + frames > _left.Length)
        {
            _left.AsSpan(drop, _count - drop).CopyTo(_left);
            _right.AsSpan(drop, _count - drop).CopyTo(_right);
            _count -= drop;
            _position -= drop;
        }

        for (var i = 0; i < frames; i++)
        {
            _left[_count + i] = interleaved[2 * i];
            _right[_count + i] = interleaved[2 * i + 1];
        }

        _count += frames;
    }

    /// <summary>One output frame. <paramref name="speed"/> 1.001 plays 0.1 % faster.</summary>
    public void Read(double speed, out float left, out float right)
    {
        var whole = (int)_position;
        var phase = (_position - whole) * Phases;
        var p = (int)phase;
        var mix = (float)(phase - p);
        var a = MemoryMarshal.Cast<float, Vector<float>>(_filter.AsSpan(p * Taps, Taps));
        var b = MemoryMarshal.Cast<float, Vector<float>>(_filter.AsSpan((p + 1) * Taps, Taps));
        var l = MemoryMarshal.Cast<float, Vector<float>>(_left.AsSpan(whole, Taps));
        var r = MemoryMarshal.Cast<float, Vector<float>>(_right.AsSpan(whole, Taps));
        var suml = Vector<float>.Zero;
        var sumr = Vector<float>.Zero;
        for (var i = 0; i < a.Length; i++)
        {
            var f = a[i] + (b[i] - a[i]) * mix;
            suml += f * l[i];
            sumr += f * r[i];
        }

        left = Vector.Sum(suml);
        right = Vector.Sum(sumr);
        _position += _base * speed;
    }
}
