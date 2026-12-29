using System.Numerics;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Lumio.Media;

/// <summary>BGRA picture to an NV12 render target, resampling first when the stream has another size.</summary>
internal sealed class PictureConverter(GpuDevice gpu, int width, int height) : IDisposable
{
    private readonly Resampler _resampler = new(gpu);
    private GpuPicture? _sized;

    /// <summary>Call inside the exclusive scope of the device.</summary>
    public void Convert(GpuPicture source, ID3D11RenderTargetView luma, ID3D11RenderTargetView chroma)
    {
        var passes = gpu.Passes;
        passes.Begin();
        if (source.Width != width || source.Height != height)
        {
            _sized ??= new GpuPicture(gpu, width, height, Format.B8G8R8A8_UNorm);
            _resampler.Draw(source.Srv, source.Width, source.Height, new RectF(0, 0, source.Width, source.Height),
                _sized.Rtv, new Rect(0, 0, width, height));
            source = _sized;
        }

        var c = new PassConstants { A = new Vector4(width, height, 0, 0) };
        passes.Run(passes.Luma, luma, c, 0, 0, width, height, source.Srv);
        passes.Run(passes.Chroma, chroma, c, 0, 0, width / 2, height / 2, source.Srv);
        passes.End();
    }

    public void Dispose()
    {
        _resampler.Dispose();
        _sized?.Dispose();
    }
}
