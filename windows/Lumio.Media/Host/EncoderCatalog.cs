using System.Collections.Concurrent;
using Lumio.Core;

namespace Lumio.Media;

internal sealed record EncoderProbe(EncoderSpec Spec, bool Works, string? Error, double OpenMs, bool RendersIntoPool);

/// <summary>Finds out which encoders really work by encoding a picture with each. Done once per graphics card and process.</summary>
internal static class EncoderCatalog
{
    private static readonly ConcurrentDictionary<long, Lazy<List<EncoderSpec>>> Known = new();

    public static List<EncoderSpec> For(GpuDevice gpu) =>
        Known.GetOrAdd(gpu.AdapterLuid, _ => new Lazy<List<EncoderSpec>>(() =>
        {
            if (EncoderTests.Known(gpu) is { } known) return known;
            var working = Walk(gpu, [], [], null, null);
            MediaLog.Info($"Encoders on {gpu.AdapterName}: {string.Join(", ", working.Select(w => w.Label))}");
            return working;
        })).Value;

    /// <summary>Tests one encoder after the other; names in good and bad are taken as they are.</summary>
    internal static List<EncoderSpec> Walk(GpuDevice gpu, string[] good, string[] bad, Action<EncoderSpec>? before, Action<EncoderSpec, bool>? after)
    {
        var working = new List<EncoderSpec>();
        foreach (var spec in EncoderSpec.For(gpu.Vendor))
        {
            if (good.Contains(spec.Name)) { working.Add(spec); continue; }
            if (bad.Contains(spec.Name)) continue;
            // Slower families are only of interest for codecs that the better ones do not cover.
            if (working.Exists(w => w.Codec == spec.Codec) && (spec.Path == EncoderPath.Software || spec.Name.EndsWith("_mf"))) continue;
            before?.Invoke(spec);
            var probe = Probe(gpu, spec);
            if (probe.Works) working.Add(spec);
            else MediaLog.Debug($"{spec.Name} is not available: {probe.Error}");
            after?.Invoke(spec, probe.Works);
        }

        return working;
    }

    public static EncoderProbe Probe(GpuDevice gpu, EncoderSpec spec)
    {
        var start = Clock.Now;
        try
        {
            using var encoder = new VideoEncoder(gpu, spec, new VideoFormat(spec.Codec, 1280, 720, 60, 10_000));
            var opened = Clock.Ms(Clock.Now - start);
            using var picture = new GpuPicture(gpu, 1280, 720, Vortice.DXGI.Format.B8G8R8A8_UNorm);
            using var converter = new PictureConverter(gpu, 1280, 720);
            var bytes = 0;
            for (var i = 0; i < 4 && bytes == 0; i++)
            {
                var (luma, chroma) = encoder.NextTarget();
                using (gpu.Exclusive())
                {
                    gpu.Context.ClearRenderTargetView(picture.Rtv, new Vortice.Mathematics.Color4(0.2f, 0.5f, 0.7f, 1f));
                    converter.Convert(picture, luma, chroma);
                }

                encoder.Submit(i == 0, 0, (data, _, _) => bytes += data.Length);
            }

            return new EncoderProbe(spec, bytes > 0, bytes > 0 ? null : "no output", opened, encoder.RendersIntoPool);
        }
        catch (Exception ex)
        {
            return new EncoderProbe(spec, false, ex.Message, Clock.Ms(Clock.Now - start), false);
        }
    }
}
