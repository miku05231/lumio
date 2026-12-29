using System.Diagnostics;
using Lumio.Core;
using Lumio.Media;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Lumio.Bench;

internal static class Quality
{
    public static unsafe byte[] Read(GpuDevice gpu, ID3D11Texture2D texture, ID3D11Texture2D staging, int width, int height)
    {
        gpu.Context.CopyResource(staging, texture);
        var map = gpu.Context.Map(staging, 0, MapMode.Read);
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            new ReadOnlySpan<byte>((byte*)map.DataPointer + y * map.RowPitch, width * 4).CopyTo(pixels.AsSpan(y * width * 4));
        gpu.Context.Unmap(staging, 0);
        return pixels;
    }

    public static byte[] Read(GpuDevice gpu, GpuPicture picture)
    {
        using var staging = gpu.CreateTexture(picture.Width, picture.Height, Format.B8G8R8A8_UNorm, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        return Read(gpu, picture.Texture, staging, picture.Width, picture.Height);
    }

    public static double Psnr(byte[] a, byte[] b, int width, int height, int firstRow = 0, int lastRow = int.MaxValue)
    {
        double sum = 0;
        long n = 0;
        for (var y = firstRow; y < Math.Min(height, lastRow); y++)
        for (var x = 0; x < width; x++)
        {
            var o = (y * width + x) * 4;
            for (var c = 0; c < 3; c++)
            {
                double d = a[o + c] - b[o + c];
                sum += d * d;
            }

            n += 3;
        }

        return sum == 0 ? 99 : 10 * Math.Log10(255.0 * 255 / (sum / n));
    }
}

/// <summary>Sends a synthetic picture through convert, encode, decode and draw, and compares what comes out.</summary>
internal static class QualityCommand
{
    private sealed record Result(bool Ok, List<string> Failures, object Details) : IChecked;

    public static object Run(Options o)
    {
        var (width, height) = o.Size("size", 1920, 1080);
        var failures = new List<string>();
        var details = new Dictionary<string, object>();
        using var gpu = GpuDevice.ForViewer();
        using var viewer = GpuDevice.ForViewer();
        void Check(bool good, string what) { if (!good) failures.Add(what); }

        var source = TestPicture.Pixels(width, height);
        using var picture = TestPicture.Create(gpu, width, height);

        // 1. The conversion alone, against BT.709 computed here in double precision.
        details["conversion"] = Conversion(gpu, picture, source, width, height, Check);

        // 2. Every codec, end to end.
        var specs = o.Has("encoder") ? EncoderSpec.For(gpu.Vendor).Where(s => s.Name == o.Text("encoder", ""))
            : EncoderCatalog.For(gpu).Where(s => !o.Has("codec") || s.Codec == o.Codec);
        foreach (var spec in specs)
            foreach (var software in o.Has("software-decoder") ? new[] { false, true } : [false])
                details[spec.Name + (software ? "+cpu" : "")] = RoundTrip(gpu, viewer, spec, picture, source, width, height, software, o, Check);

        // 3. Scaling on both sides, pointer drawing, layout and pointer mapping.
        details["scaling"] = Scaling(gpu, Check);
        details["pointer"] = Pointer(gpu, Check);
        details["mapping"] = Mapping(Check);
        return new Result(failures.Count == 0, failures, details);
    }

    private static unsafe object Conversion(GpuDevice gpu, GpuPicture picture, byte[] source, int width, int height, Action<bool, string> check)
    {
        using var converter = new PictureConverter(gpu, width, height);
        using var nv12 = gpu.CreateTexture(width, height, Format.NV12, BindFlags.RenderTarget);
        using var luma = gpu.Device.CreateRenderTargetView(nv12, new RenderTargetViewDescription { Format = Format.R8_UNorm, ViewDimension = RenderTargetViewDimension.Texture2D });
        using var chroma = gpu.Device.CreateRenderTargetView(nv12, new RenderTargetViewDescription { Format = Format.R8G8_UNorm, ViewDimension = RenderTargetViewDimension.Texture2D });
        using var staging = gpu.CreateTexture(width, height, Format.NV12, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        using (gpu.Exclusive()) converter.Convert(picture, luma, chroma);
        gpu.Context.CopyResource(staging, nv12);
        var map = gpu.Context.Map(staging, 0, MapMode.Read);
        var y0 = (byte*)map.DataPointer;
        var uv = y0 + map.RowPitch * height;
        double worstY = 0, worstC = 0;
        (double Y, double Cb, double Cr) Yuv(int x, int y)
        {
            var i = (Math.Clamp(y, 0, height - 1) * width + Math.Clamp(x, 0, width - 1)) * 4;
            double b = source[i] / 255.0, g = source[i + 1] / 255.0, r = source[i + 2] / 255.0;
            var l = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            return (16 + 219 * l, 128 + 224 * (b - l) / 1.8556, 128 + 224 * (r - l) / 1.5748);
        }

        for (var y = 0; y < height; y += 3)
        for (var x = 0; x < width; x++) worstY = Math.Max(worstY, Math.Abs(y0[y * map.RowPitch + x] - Yuv(x, y).Y));
        for (var y = 0; y < height / 2; y += 3)
        for (var x = 0; x < width / 2; x++)
        {
            double cb = 0, cr = 0;
            for (var dy = 0; dy < 2; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                var c = Yuv(2 * x + dx, 2 * y + dy);
                var w = dx == 0 ? 0.25 : 0.125;
                cb += c.Cb * w;
                cr += c.Cr * w;
            }

            worstC = Math.Max(worstC, Math.Max(Math.Abs(uv[y * map.RowPitch + 2 * x] - cb), Math.Abs(uv[y * map.RowPitch + 2 * x + 1] - cr)));
        }

        gpu.Context.Unmap(staging, 0);
        check(worstY <= 0.6 && worstC <= 0.6, $"conversion differs from BT.709 limited range by {worstY:0.00}/{worstC:0.00}");
        return new { worstLumaError = Math.Round(worstY, 3), worstChromaError = Math.Round(worstC, 3) };
    }

    private static object RoundTrip(GpuDevice gpu, GpuDevice viewer, EncoderSpec spec, GpuPicture picture, byte[] source, int width, int height,
        bool software, Options o, Action<bool, string> check)
    {
        var name = spec.Name + (software ? " + CPU decoder" : "");
        const int fps = 60;
        var kbps = o.Int("bitrate", VideoSource.AutoBitrate(spec.Codec, width, height, fps));
        var tuning = new EncoderTuning(o.Int("preset", 1), o.Has("aq"), o.Text("multipass", "disabled"));
        using var encoder = new VideoEncoder(gpu, spec, new VideoFormat(spec.Codec, width, height, fps, kbps), tuning);
        using var converter = new PictureConverter(gpu, width, height);
        using var decoder = new VideoDecoder(viewer, spec.Codec, !software);
        using var target = new GpuPicture(viewer, width, height, Format.B8G8R8A8_UNorm);
        using var file = new MemoryStream();
        int pictures = 0, delayed = 0, keys = 0, keyAtRequest = -1, firstSize = 0;
        long afterRetune = 0;
        var keysAfterRetune = 0;
        const int frames = 60;
        byte[]? parameterCheck = null;
        double firstPsnr = 0;
        for (var i = 0; i < frames; i++)
        {
            var key = i is 0 or 30;
            if (i == 40) encoder.TryRetune(fps, kbps / 2);
            var (luma, chroma) = encoder.NextTarget();
            using (gpu.Exclusive()) converter.Convert(picture, luma, chroma);
            var got = false;
            encoder.Submit(key, i, (data, isKey, ticks) =>
            {
                if (i < 30) file.Write(data);
                if (i == 0) (parameterCheck, firstSize) = (data.ToArray(), data.Length);
                if (isKey) keys++;
                if (isKey && i == 30) keyAtRequest = 30;
                if (i >= 40)
                {
                    afterRetune += data.Length;
                    if (isKey) keysAfterRetune++;
                }

                if (ticks != i) check(false, $"{name}: capture time of frame {i} came back as {ticks}");
                if (!decoder.Decode(data, isKey)) return;
                decoder.Draw(target.Rtv);
                pictures++;
                got = true;
            });
            if (!got) delayed++;
            if (i == 0) firstPsnr = Quality.Psnr(source, Quality.Read(viewer, target), width, height);
        }

        var shown = Quality.Read(viewer, target);
        var psnr = Quality.Psnr(source, shown, width, height);
        var smooth = Quality.Psnr(source, shown, width, height, height * 3 / 5);
        var patches = new List<object>();
        var worst = 0.0;
        for (var i = 0; i < TestPicture.Patches.Length; i++)
        {
            var p = TestPicture.Patches[i];
            var a = TestPicture.PatchArea(i, width, height);
            double r = 0, g = 0, b = 0;
            var n = 0;
            for (var y = a.Y + a.Height / 4; y < a.Y + a.Height * 3 / 4; y += 2)
            for (var x = a.X + a.Width / 4; x < a.X + a.Width * 3 / 4; x += 2, n++)
            {
                var k = (y * width + x) * 4;
                b += shown[k];
                g += shown[k + 1];
                r += shown[k + 2];
            }

            var error = Math.Max(Math.Abs(r / n - p.R), Math.Max(Math.Abs(g / n - p.G), Math.Abs(b / n - p.B)));
            worst = Math.Max(worst, error);
            patches.Add(new { p.Name, sent = $"{p.R},{p.G},{p.B}", shown = $"{r / n:0.0},{g / n:0.0},{b / n:0.0}" });
        }

        check(worst <= 3, $"{name}: a flat colour is off by {worst:0.0}");
        check(psnr >= 33, $"{name}: PSNR {psnr:0.0} dB");
        check(delayed == 0, $"{name}: {delayed} frames came out late");
        check(pictures == frames, $"{name}: {pictures} of {frames} pictures decoded");
        check(keyAtRequest == 30, $"{name}: no key frame on request");
        var stream = BitstreamInfo.Read(spec.Codec, parameterCheck!);
        check(stream.IsBt709Limited, $"{name}: colour description is {stream.Colour}");
        check(stream.HasParameterSets, $"{name}: key frame without parameter sets");
        check(stream.ReorderFrames is null or 0, $"{name}: stream allows {stream.ReorderFrames} reordered frames");
        if (o.Has("save"))
        {
            Directory.CreateDirectory(o.Text("save", "."));
            File.WriteAllBytes(Path.Combine(o.Text("save", "."), spec.Name + ".bin"), file.ToArray());
            File.WriteAllBytes(Path.Combine(o.Text("save", "."), spec.Name + (software ? "-cpu" : "") + ".png"), Png.Encode(shown, width, height, width * 4, false));
        }

        return new
        {
            psnrDb = Math.Round(psnr, 2), psnrFirstFrameDb = Math.Round(firstPsnr, 2), psnrPhotoAreaDb = Math.Round(smooth, 2), worstPatchError = Math.Round(worst, 2),
            decoder = decoder.Name, encoder.RendersIntoPool, framesLate = delayed, keys, keyFrameBytes = firstSize, frameBudgetBytes = kbps * 1000 / 8 / fps,
            keysAfterBitrateChange = keysAfterRetune, mbpsAfterHalving = Math.Round(afterRetune * 8.0 / 20 * fps / 1e6, 2), kbpsAsked = kbps, stream, patches
        };
    }

    private static object Scaling(GpuDevice gpu, Action<bool, string> check)
    {
        // A pattern of one pixel lines must become an even grey when reduced, not beat.
        const int from = 1600, to = 1000;
        using var lines = new GpuPicture(gpu, from, 200, Format.B8G8R8A8_UNorm);
        var p = new byte[from * 200 * 4];
        for (var i = 0; i < from * 200; i++) p[i * 4] = p[i * 4 + 1] = p[i * 4 + 2] = (byte)(i % from % 2 * 255);
        gpu.Context.UpdateSubresource<byte>(p, lines.Texture, 0, from * 4, 0);
        using var target = new GpuPicture(gpu, to, 125, Format.B8G8R8A8_UNorm);
        using var resampler = new Resampler(gpu);
        void Run(GpuPicture source, GpuPicture into)
        {
            using var _ = gpu.Exclusive();
            gpu.Passes.Begin();
            resampler.Draw(source.Srv, source.Width, source.Height, new RectF(0, 0, source.Width, source.Height), into.Rtv, new Rect(0, 0, into.Width, into.Height));
            gpu.Passes.End();
        }

        Run(lines, target);
        var reduced = Quality.Read(gpu, target);
        var mid = Enumerable.Range(20, to - 40).Select(x => (int)reduced[(60 * to + x) * 4]).ToArray();

        // A soft picture enlarged and reduced again must come back nearly unchanged and must not move.
        using var soft = new GpuPicture(gpu, 640, 360, Format.B8G8R8A8_UNorm);
        var s = new byte[640 * 360 * 4];
        for (var y = 0; y < 360; y++)
        for (var x = 0; x < 640; x++)
        {
            var o = (y * 640 + x) * 4;
            s[o] = (byte)(128 + 90 * Math.Sin(x * 0.11));
            s[o + 1] = (byte)(128 + 90 * Math.Cos(y * 0.09));
            s[o + 2] = (byte)(128 + 60 * Math.Sin((x + y) * 0.07));
            s[o + 3] = 255;
        }

        gpu.Context.UpdateSubresource<byte>(s, soft.Texture, 0, 640 * 4, 0);
        using var large = new GpuPicture(gpu, 1507, 848, Format.B8G8R8A8_UNorm);
        using var again = new GpuPicture(gpu, 640, 360, Format.B8G8R8A8_UNorm);
        Run(soft, large);
        Run(large, again);
        var back = Quality.Psnr(s, Quality.Read(gpu, again), 640, 360);
        var spread = mid.Max() - mid.Min();
        check(Math.Abs(mid.Average() - 127.5) < 2 && spread < 90, $"reducing fine lines: mean {mid.Average():0}, spread {spread}");
        check(back > 40, $"enlarge and reduce: {back:0.0} dB");
        return new { linesMean = Math.Round(mid.Average(), 1), linesSpread = spread, enlargeReduceDb = Math.Round(back, 1) };
    }

    private static object Pointer(GpuDevice gpu, Action<bool, string> check)
    {
        using var desktop = new GpuPicture(gpu, 64, 64, Format.B8G8R8A8_UNorm);
        var p = new byte[64 * 64 * 4];
        for (var i = 0; i < 64 * 64; i++) (p[i * 4], p[i * 4 + 1], p[i * 4 + 2], p[i * 4 + 3]) = (200, 100, 50, 255);
        gpu.Context.UpdateSubresource<byte>(p, desktop.Texture, 0, 256, 0);
        using var painter = new PointerPainter(gpu);
        var results = new Dictionary<string, object>();

        void Test(string name, PointerImage image, int x, int y, params (int X, int Y, int B, int G, int R)[] expected)
        {
            bool drawn;
            using (gpu.Exclusive()) drawn = painter.Draw(desktop, image, x, y);
            var got = Quality.Read(gpu, desktop);
            var good = drawn;
            foreach (var e in expected)
            {
                var o = (e.Y * 64 + e.X) * 4;
                if (Math.Abs(got[o] - e.B) > 1 || Math.Abs(got[o + 1] - e.G) > 1 || Math.Abs(got[o + 2] - e.R) > 1)
                {
                    good = false;
                    check(false, $"pointer {name}: ({e.X},{e.Y}) is {got[o]},{got[o + 1]},{got[o + 2]} instead of {e.B},{e.G},{e.R}");
                }
            }

            using (gpu.Exclusive()) painter.Erase(desktop);
            var clean = Quality.Read(gpu, desktop).AsSpan().SequenceEqual(p);
            check(clean, $"pointer {name}: traces are left");
            var png = image.ToShape(true).Png!;
            check(png.Length > 50 && png[1] == 'P', $"pointer {name}: no PNG");
            results[name] = good && clean;
        }

        // Monochrome, 8x2: AND 11110000 / XOR 11001100 gives invert, transparent, white, black in pairs.
        var mono = PointerImage.Parse(PointerImage.Monochrome, 8, 4, 1, 0, 0, [0xF0, 0xF0, 0xCC, 0xCC])!;
        Test("monochrome", mono, 10, 10, (10, 10, 55, 155, 205), (12, 10, 200, 100, 50), (14, 10, 255, 255, 255), (16, 11, 0, 0, 0));
        // Colour with half alpha.
        var colour = PointerImage.Parse(PointerImage.Colour, 2, 1, 8, 0, 0, [0, 0, 255, 128, 10, 20, 30, 0])!;
        Test("colour", colour, 5, 5, (5, 5, 100, 50, 153), (6, 5, 200, 100, 50));
        // Masked colour: alpha 0 replaces, 255 inverts by the given bits.
        var masked = PointerImage.Parse(PointerImage.MaskedColour, 2, 1, 8, 0, 0, [1, 2, 3, 0, 0xF0, 0x0F, 0, 255])!;
        Test("masked", masked, 5, 5, (5, 5, 1, 2, 3), (6, 5, 200 ^ 0xF0, 100 ^ 0x0F, 50));
        // Partly outside at the top left.
        Test("clipped", mono, -4, -1, (0, 0, 255, 255, 255), (2, 0, 0, 0, 0));
        return results;
    }

    private static object Mapping(Action<bool, string> check)
    {
        var bad = 0;
        foreach (var mode in Enum.GetValues<ScaleMode>())
        foreach (var (pw, ph) in new[] { (2560, 1440), (1000, 900), (640, 480), (1281, 719), (3840, 2160) })
        foreach (var (w, h) in new[] { (2560, 1440), (1920, 1080), (1080, 2400) })
        {
            var (part, to) = VideoPresenter.Layout(pw, ph, w, h, mode);
            var inside = to is { X: >= 0, Y: >= 0, Width: > 0, Height: > 0 } && to.X + to.Width <= pw && to.Y + to.Height <= ph
                && part is { X: >= 0, Y: >= 0 } && part.X + part.Width <= w + 0.5 && part.Y + part.Height <= h + 0.5;
            // The same magnification on both axes, up to rounding to whole pixels.
            var even = Math.Abs(part.Width / to.Width / (part.Height / to.Height) - 1) < 0.01;
            if (!inside || !even || mode == ScaleMode.Fill && (to.Width != pw || to.Height != ph)) { bad++; check(false, $"layout {mode} {pw}x{ph} for {w}x{h}: {part} -> {to}"); }
        }

        return new { layoutsWrong = bad };
    }
}
