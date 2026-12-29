namespace Lumio.App;

/// <summary>Lanczos-3 resampling for pictures. The gallery asks for a size in effective pixels; on a
/// display with a higher scale the window is laid out in those units and the rounded pixels are
/// brought back to exactly the asked width and height. A window's own capture is never altered otherwise.</summary>
internal static class Resample
{
    private const int A = 3;

    public static byte[] To(byte[] src, int sw, int sh, int dw, int dh)
    {
        if (sw == dw && sh == dh) return src;
        // Horizontal pass into three float planes: dw wide, sh high.
        var hx = Taps(sw, dw);
        var tmp = new float[dw * sh * 3];
        for (int y = 0; y < sh; y++)
        {
            int row = y * sw * 4;
            for (int x = 0; x < dw; x++)
            {
                float b = 0, g = 0, r = 0;
                var t = hx[x];
                for (int k = 0; k < t.Weights.Length; k++)
                {
                    int s = row + (t.Start + k) * 4;
                    float w = t.Weights[k];
                    b += src[s] * w; g += src[s + 1] * w; r += src[s + 2] * w;
                }
                int d = (y * dw + x) * 3;
                tmp[d] = b; tmp[d + 1] = g; tmp[d + 2] = r;
            }
        }
        // Vertical pass.
        var vy = Taps(sh, dh);
        var dst = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        {
            var t = vy[y];
            for (int x = 0; x < dw; x++)
            {
                float b = 0, g = 0, r = 0;
                for (int k = 0; k < t.Weights.Length; k++)
                {
                    int s = ((t.Start + k) * dw + x) * 3;
                    float w = t.Weights[k];
                    b += tmp[s] * w; g += tmp[s + 1] * w; r += tmp[s + 2] * w;
                }
                int d = (y * dw + x) * 4;
                dst[d] = Clamp(b); dst[d + 1] = Clamp(g); dst[d + 2] = Clamp(r); dst[d + 3] = 255;
            }
        }
        return dst;
    }

    private static byte Clamp(float v) => v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)(v + 0.5f);

    private readonly struct Span(int start, float[] weights)
    {
        public readonly int Start = start;
        public readonly float[] Weights = weights;
    }

    /// <summary>For each destination index: first source index and normalised weights of the taps.</summary>
    private static Span[] Taps(int src, int dst)
    {
        var taps = new Span[dst];
        double scale = src / (double)dst;
        double support = A * Math.Max(1.0, scale);
        for (int i = 0; i < dst; i++)
        {
            double center = (i + 0.5) * scale - 0.5;
            int lo = Math.Max(0, (int)Math.Ceiling(center - support)), hi = Math.Min(src - 1, (int)Math.Floor(center + support));
            var weights = new float[Math.Max(1, hi - lo + 1)];
            double sum = 0;
            for (int s = lo; s <= hi; s++)
            {
                double x = (s - center) / Math.Max(1.0, scale);
                double w = x == 0 ? 1 : Math.Sin(Math.PI * x) * Math.Sin(Math.PI * x / A) * A / (Math.PI * Math.PI * x * x);
                weights[s - lo] = (float)w;
                sum += w;
            }
            if (sum != 0) for (int k = 0; k < weights.Length; k++) weights[k] = (float)(weights[k] / sum);
            taps[i] = new Span(lo, weights);
        }
        return taps;
    }
}
