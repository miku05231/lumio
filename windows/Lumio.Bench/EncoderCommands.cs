using Lumio.Core;
using Lumio.Media;
using Vortice.DXGI;

namespace Lumio.Bench;

internal static class EncoderCommands
{
    public static object Encoders(Options o)
    {
        using var gpu = GpuDevice.ForViewer();
        var start = Clock.Now;
        var probes = (o.Has("all") ? EncoderSpec.For(gpu.Vendor).Concat(EncoderSpec.For(GpuDevice.Intel)).Concat(EncoderSpec.For(GpuDevice.Amd)).DistinctBy(s => s.Name) : EncoderSpec.For(gpu.Vendor))
            .Select(s => EncoderCatalog.Probe(gpu, s)).ToList();
        var factory = new LumioMediaFactory();
        var t = Clock.Now;
        var chosen = factory.EncoderCodecs;
        return new
        {
            adapter = gpu.AdapterName, vendor = gpu.Vendor.ToString("X4"),
            encoders = probes.Select(p => new { p.Spec.Name, p.Spec.Codec, p.Works, openMs = Math.Round(p.OpenMs, 1), zeroCopy = p.Works && p.Spec.Path != EncoderPath.Software, p.RendersIntoPool, p.Error }),
            nv12Arrays = new[] { 0x20, 0x8, 0x28, 0x200, 0x220, 0x208, 0x420 }.ToDictionary(b => ((Vortice.Direct3D11.BindFlags)b).ToString(), b =>
            {
                try
                {
                    using var t = gpu.Device.CreateTexture2D(new Vortice.Direct3D11.Texture2DDescription { Width = 1280, Height = 720, MipLevels = 1, ArraySize = 4, Format = Format.NV12, SampleDescription = new SampleDescription(1, 0), BindFlags = (Vortice.Direct3D11.BindFlags)b });
                    return true;
                }
                catch (SharpGen.Runtime.SharpGenException) { return false; }
            }),
            hardwareDecoders = DecoderCatalog.HardwareCodecs(gpu).Select(c => c.ToString()),
            factoryEncoderCodecs = chosen.Select(c => c.ToString()), factoryDecoderCodecs = factory.DecoderCodecs.Select(c => c.ToString()),
            factoryProbeMs = Math.Round(Clock.Ms(Clock.Now - t), 1), totalMs = Math.Round(Clock.Ms(Clock.Now - start), 1)
        };
    }

    /// <summary>How fast convert + encode + decode are without a display in the way, for each setting that matters.</summary>
    public static object Speed(Options o)
    {
        var (width, height) = o.Size("size", 2560, 1440);
        var frames = o.Int("frames", 300);
        var fps = o.Int("fps", 120);
        var codec = o.Codec;
        using var gpu = GpuDevice.ForViewer();
        using var viewer = GpuDevice.ForViewer();
        var spec = o.Has("encoder") ? EncoderSpec.For(gpu.Vendor).First(s => s.Name == o.Text("encoder", "")) : EncoderCatalog.For(gpu).First(s => s.Codec == codec);
        var kbps = o.Int("bitrate", VideoSource.AutoBitrate(codec, width, height, fps));
        var pictures = Enumerable.Range(0, 8).Select(i => TestPicture.Create(gpu, width, height, i * 11)).ToArray();
        var tunings = o.Has("one") ? [new EncoderTuning()] : new[]
        {
            new EncoderTuning(1), new EncoderTuning(2), new EncoderTuning(3), new EncoderTuning(4),
            new EncoderTuning(1, true), new EncoderTuning(1, false, "qres"), new EncoderTuning(2, false, "qres")
        };
        var results = new List<object>();

        foreach (var tuning in tunings)
        {
            using var encoder = new VideoEncoder(gpu, spec, new VideoFormat(spec.Codec, width, height, fps, kbps), tuning);
            using var converter = new PictureConverter(gpu, width, height);
            using var decoder = new VideoDecoder(viewer, spec.Codec, !o.Has("software-decoder"));
            using var sync = new GpuSync(viewer);
            using var target = new GpuPicture(viewer, width, height, Format.B8G8R8A8_UNorm);
            using var back = viewer.CreateTexture(width, height, Format.B8G8R8A8_UNorm, 0, Vortice.Direct3D11.ResourceUsage.Staging, Vortice.Direct3D11.CpuAccessFlags.Read);
            var reference = TestPicture.Pixels(width, height, (frames - 1) % 8 * 11);
            Samples encode = new(), decode = new();
            var bytes = 0L;
            // --one: only the default tuning. --gap: keep the cadence of a display at that frame period (ms) instead
            // of running flat out.
            var gapMs = o.Number("gap", 0);
            var begin = Clock.Now;
            for (var i = 0; i < frames; i++)
            {
                if (gapMs > 0 && i > 0)
                {
                    var slot = begin + (long)(i * gapMs * Clock.Frequency / 1000);
                    while (Clock.Now < slot)
                    {
                        if (slot - Clock.Now > Clock.FromMs(1.2)) Thread.Sleep(1);
                        else Thread.SpinWait(40);
                    }
                }

                var t0 = Clock.Now;
                var (luma, chroma) = encoder.NextTarget();
                var input = pictures[i % 8];
                using (gpu.Exclusive()) converter.Convert(input, luma, chroma);
                encoder.Submit(i == 0, 0, (data, key, _) =>
                {
                    var t1 = Clock.Now;
                    bytes += data.Length;
                    if (i > 5) encode.AddTicks(t1 - t0);
                    if (!decoder.Decode(data, key)) return;
                    decoder.Draw(target.Rtv);
                    sync.Wait(sync.Mark(), 500);
                    if (i > 5) decode.AddTicks(Clock.Now - t1);
                });
            }

            var seconds = Clock.Ms(Clock.Now - begin) / 1000;
            var psnr = Quality.Psnr(reference, Quality.Read(viewer, target.Texture, back, width, height), width, height);
            results.Add(new
            {
                preset = "p" + tuning.Preset, aq = tuning.SpatialAq, tuning.Multipass, fps = Math.Round(frames / seconds, 1), convertAndEncodeMs = encode.Report(), decodeMs = decode.Report(),
                mbps = Math.Round(bytes * 8.0 / frames * fps / 1e6, 1), psnrDb = Math.Round(psnr, 2), decoder.Hardware
            });
        }

        foreach (var p in pictures) p.Dispose();
        return new { encoder = spec.Name, size = $"{width}x{height}", fps, kbps, results };
    }
}

internal static class DisplayCommands
{
    public static object Displays(Options o)
    {
        using var service = new DisplayService();
        var t = Clock.Now;
        var list = DisplayCatalog.Read();
        var ms = Clock.Ms(Clock.Now - t);
        var changes = 0;
        service.Changed += () => changes++;
        Thread.Sleep(600);
        return new
        {
            readMs = Math.Round(ms, 2),
            displays = list.Select(d => new { d.Info.Id, d.Info.Name, d.Info.Width, d.Info.Height, d.Info.Hz, d.Info.Primary, d.Info.Virtual, d.Info.Left, d.Info.Top, d.GdiName, hdr = DisplayCatalog.HdrOn(d.GdiName) }),
            virtualDisplay = service.VirtualDisplay.ToString(), mttInstalled = MttDriver.Installed, parsecInstalled = ParsecDriver.Installed,
            bundledDriver = VirtualDisplayInstaller.Bundled, unexpectedChanges = changes
        };
    }
}
