using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace Lumio.Media;

[StructLayout(LayoutKind.Sequential)]
internal struct PassConstants
{
    public Vector4 A, B, C, D, E;
}

/// <summary>Compiled full-viewport passes and the few state objects they share.</summary>
internal sealed unsafe class ShaderPasses : IDisposable
{
    private static readonly Dictionary<string, byte[]> Compiled = [];
    private static string? _source;

    private readonly GpuDevice _gpu;
    private readonly ID3D11VertexShader _vertex;
    private readonly ID3D11Buffer _constants;
    private readonly ID3D11SamplerState _linear;
    private readonly ID3D11RasterizerState _raster;
    private readonly ID3D11ShaderResourceView[] _noSources = new ID3D11ShaderResourceView[3];
    private readonly Dictionary<string, ID3D11PixelShader> _pixel = [];

    public ID3D11PixelShader Copy { get; }
    public ID3D11PixelShader Ingest { get; }
    public ID3D11PixelShader Pointer { get; }
    public ID3D11PixelShader Luma { get; }
    public ID3D11PixelShader Chroma { get; }
    public ID3D11PixelShader Yuv { get; }
    public ID3D11PixelShader Resample { get; }

    public ShaderPasses(GpuDevice gpu)
    {
        _gpu = gpu;
        _vertex = gpu.Device.CreateVertexShader(Compile("VsMain", "vs_5_0"));
        Copy = Pixel("PsCopy");
        Ingest = Pixel("PsIngest");
        Pointer = Pixel("PsPointer");
        Luma = Pixel("PsLuma");
        Chroma = Pixel("PsChroma");
        Yuv = Pixel("PsYuv");
        Resample = Pixel("PsResample");
        _constants = gpu.Device.CreateBuffer(new BufferDescription((uint)sizeof(PassConstants), BindFlags.ConstantBuffer));
        _linear = gpu.Device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp));
        _raster = gpu.Device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid));
    }

    private ID3D11PixelShader Pixel(string entry) => _pixel[entry] = _gpu.Device.CreatePixelShader(Compile(entry, "ps_5_0"));

    /// <summary>Binds what all passes share. Call once inside an exclusive scope before the first <see cref="Run"/>.</summary>
    public void Begin()
    {
        var c = _gpu.Context;
        c.IASetInputLayout(null);
        c.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        c.VSSetShader(_vertex);
        c.RSSetState(_raster);
        c.PSSetSampler(0, _linear);
        c.PSSetConstantBuffer(0, _constants);
        c.OMSetBlendState(null);
    }

    public void Run(ID3D11PixelShader shader, ID3D11RenderTargetView target, in PassConstants constants,
        float x, float y, float width, float height,
        ID3D11ShaderResourceView source, ID3D11ShaderResourceView? second = null, ID3D11ShaderResourceView? third = null)
    {
        var c = _gpu.Context;
        c.UpdateSubresource(in constants, _constants);
        c.OMSetRenderTargets(target, null);
        c.RSSetViewport(x, y, width, height);
        c.PSSetShader(shader);
        c.PSSetShaderResource(0, source);
        if (second != null) c.PSSetShaderResource(1, second);
        if (third != null) c.PSSetShaderResource(2, third);
        c.Draw(3, 0);
    }

    /// <summary>Unbinds inputs and target so that the same textures can take the other role next.</summary>
    public void End()
    {
        _gpu.Context.PSSetShaderResources(0, 3, _noSources);
        _gpu.Context.UnsetRenderTargets();
    }

    private static byte[] Compile(string entry, string profile)
    {
        lock (Compiled)
        {
            if (Compiled.TryGetValue(entry, out var done)) return done;
            if (_source == null)
            {
                using var s = typeof(ShaderPasses).Assembly.GetManifestResourceStream("Lumio.Media.Shaders.hlsl")!;
                using var r = new StreamReader(s);
                _source = r.ReadToEnd();
            }

            var text = Encoding.ASCII.GetBytes(_source);
            IntPtr code = 0, errors = 0;
            const uint optimise3 = 1 << 15, strict = 1 << 11;
            int hr;
            fixed (byte* p = text)
                hr = D3DCompile(p, (nuint)text.Length, "Lumio", 0, 0, entry, profile, optimise3 | strict, 0, &code, &errors);
            var message = errors == 0 ? "" : Encoding.ASCII.GetString(BlobData(errors)).TrimEnd('\0', '\n');
            if (errors != 0) Marshal.Release(errors);
            if (hr < 0) throw new InvalidOperationException($"Shader {entry}: {message}");
            var result = BlobData(code).ToArray();
            Marshal.Release(code);
            return Compiled[entry] = result;
        }
    }

    private static ReadOnlySpan<byte> BlobData(IntPtr blob)
    {
        var table = *(IntPtr**)blob;
        var data = ((delegate* unmanaged[Stdcall]<IntPtr, byte*>)table[3])(blob);
        var size = ((delegate* unmanaged[Stdcall]<IntPtr, nuint>)table[4])(blob);
        return new ReadOnlySpan<byte>(data, (int)size);
    }

    [DllImport("d3dcompiler_47.dll")]
    private static extern int D3DCompile(byte* source, nuint size, [MarshalAs(UnmanagedType.LPStr)] string name, IntPtr defines, IntPtr include,
        [MarshalAs(UnmanagedType.LPStr)] string entry, [MarshalAs(UnmanagedType.LPStr)] string target, uint flags1, uint flags2, IntPtr* code, IntPtr* errors);

    public void Dispose()
    {
        foreach (var p in _pixel.Values) p.Dispose();
        _vertex.Dispose();
        _constants.Dispose();
        _linear.Dispose();
        _raster.Dispose();
    }
}

/// <summary>Two-pass resampler. Keeps its intermediate texture between frames.</summary>
internal sealed class Resampler(GpuDevice gpu) : IDisposable
{
    private GpuPicture? _between;

    /// <summary>Draws a part of <paramref name="source"/> into a rectangle of the target. Runs inside Begin/End.</summary>
    public void Draw(ID3D11ShaderResourceView source, int sourceWidth, int sourceHeight, RectF part,
        ID3D11RenderTargetView target, Rect to)
    {
        var passes = gpu.Passes;
        var whole = part.X == MathF.Floor(part.X) && part.Y == MathF.Floor(part.Y);
        if (whole && part.Width == to.Width && part.Height == to.Height)
        {
            passes.Run(passes.Copy, target, new PassConstants { A = new Vector4(to.X, to.Y, part.X, part.Y) }, to.X, to.Y, to.Width, to.Height, source);
            return;
        }

        if (_between == null || _between.Width != to.Width || _between.Height != sourceHeight)
        {
            _between?.Dispose();
            _between = new GpuPicture(gpu, to.Width, sourceHeight, Vortice.DXGI.Format.R16G16B16A16_Float);
        }

        // Rows outside the visible part still matter for the vertical filter, so all rows are kept.
        passes.Run(passes.Resample, _between.Rtv, new PassConstants
        {
            A = new Vector4(0, 0, part.X, part.Width / to.Width), B = new Vector4(0, sourceWidth - 1, 0, 0)
        }, 0, 0, to.Width, sourceHeight, source);
        passes.Run(passes.Resample, target, new PassConstants
        {
            A = new Vector4(to.X, to.Y, part.Y, part.Height / to.Height), B = new Vector4(1, sourceHeight - 1, 0, 0)
        }, to.X, to.Y, to.Width, to.Height, _between.Srv);
    }

    public void Dispose() => _between?.Dispose();
}

internal readonly record struct Rect(int X, int Y, int Width, int Height);
internal readonly record struct RectF(float X, float Y, float Width, float Height);
