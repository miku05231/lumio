using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Lumio.App.Services;
using Lumio.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Lumio.App.Demo;

/// <summary>D3D11 pipeline that draws one synthetic screen into any target.</summary>
internal sealed class SynthScene : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Frame { public Vector4 Dst; public Vector2 Video; public float Time, Variant; public Vector4 Live, Tap; }

    private static readonly Lazy<(byte[] Vs, byte[] Ps)> Code = new(() =>
    {
        using var s = typeof(SynthScene).Assembly.GetManifestResourceStream("Desktop.hlsl")!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return (Hlsl.Compile(m.ToArray(), "vs", "vs_5_0"), Hlsl.Compile(m.ToArray(), "ps", "ps_5_0"));
    });

    public readonly ID3D11Device Device;
    public readonly ID3D11DeviceContext Context;
    public readonly int Width, Height, Variant;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11RasterizerState _raster;
    private readonly ID3D11Buffer _cb;
    private readonly ID3D11Texture2D _layer;
    private readonly ID3D11ShaderResourceView _layerView;
    private readonly Vector4 _live;

    public SynthScene(int variant)
    {
        Variant = variant;
        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0];
        var r = D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels, out Device, out _, out Context);
        if (r.Failure) r = D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport, levels, out Device, out _, out Context);
        r.CheckError();
        _vs = Device.CreateVertexShader(Code.Value.Vs);
        _ps = Device.CreatePixelShader(Code.Value.Ps);
        _sampler = Device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp, 0, 1, ComparisonFunction.Never, new Color4(0, 0, 0, 0), 0, float.MaxValue));
        _raster = Device.CreateRasterizerState(RasterizerDescription.CullNone);
        _cb = Device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<Frame>(), BindFlags.ConstantBuffer));
        using var layer = SynthLayer.Create(variant);
        (Width, Height) = (layer.W, layer.H);
        _live = new(layer.Live.X, layer.Live.Y, layer.Live.W, layer.Live.H);
        _layer = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)Width, Height = (uint)Height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
        });
        Context.UpdateSubresource(layer.Pixels(), _layer, 0, (uint)Width * 4, 0);
        _layerView = Device.CreateShaderResourceView(_layer);
    }

    public void Draw(ID3D11RenderTargetView target, int w, int h, Vector4 dst, float time, Vector4 tap)
    {
        Context.UpdateSubresource(new Frame { Dst = dst, Video = new(Width, Height), Time = time, Variant = Variant, Live = _live, Tap = tap }, _cb);
        Context.OMSetRenderTargets(target);
        Context.RSSetViewport(new Viewport(0, 0, w, h));
        Context.RSSetState(_raster);
        Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        Context.IASetInputLayout(null);
        Context.VSSetShader(_vs);
        Context.PSSetShader(_ps);
        Context.PSSetConstantBuffer(0, _cb);
        Context.PSSetShaderResource(0, _layerView);
        Context.PSSetSampler(0, _sampler);
        Context.Draw(3, 0);
    }

    /// <summary>One still picture as BGRA.</summary>
    public byte[] Still(int w, int h, float time)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget,
        };
        using var rt = Device.CreateTexture2D(desc);
        using var view = Device.CreateRenderTargetView(rt);
        Draw(view, w, h, new(0, 0, w, h), time, new(0, 0, 9, 0));
        desc.Usage = ResourceUsage.Staging; desc.BindFlags = BindFlags.None; desc.CPUAccessFlags = CpuAccessFlags.Read;
        using var cpu = Device.CreateTexture2D(desc);
        Context.CopyResource(cpu, rt);
        var map = Context.Map(cpu, 0, MapMode.Read);
        var o = new byte[w * h * 4];
        for (int y = 0; y < h; y++) Marshal.Copy(map.DataPointer + (nint)(y * map.RowPitch), o, y * w * 4, w * 4);
        Context.Unmap(cpu, 0);
        // The render target and staging texture are about to be released. Unbind them first so the
        // immediate context does not keep its own references to either resource.
        Context.ClearState();
        Context.Flush();
        return o;
    }

    public void Dispose()
    {
        Context.ClearState();
        Context.Flush();
        _layerView.Dispose(); _layer.Dispose(); _cb.Dispose(); _raster.Dispose(); _sampler.Dispose(); _ps.Dispose(); _vs.Dispose();
        Context.Dispose(); Device.Dispose();
    }
}

internal static unsafe class Hlsl
{
    [DllImport("d3dcompiler_47.dll")]
    private static extern int D3DCompile(byte[] src, nint size, [MarshalAs(UnmanagedType.LPStr)] string? name, nint defines, nint include,
        [MarshalAs(UnmanagedType.LPStr)] string entry, [MarshalAs(UnmanagedType.LPStr)] string target, uint f1, uint f2, out nint code, out nint errors);

    public static byte[] Compile(byte[] source, string entry, string target)
    {
        int hr = D3DCompile(source, source.Length, "Desktop.hlsl", 0, 0, entry, target, 1 << 15, 0, out nint code, out nint errors);
        byte[]? log = Take(errors);
        if (hr < 0) throw new InvalidOperationException("shader: " + (log == null ? hr.ToString("X") : System.Text.Encoding.ASCII.GetString(log)));
        return Take(code)!;
    }

    private static byte[]? Take(nint blob)
    {
        if (blob == 0) return null;
        void** v = *(void***)blob;
        nint p = ((delegate* unmanaged[Stdcall]<nint, nint>)v[3])(blob);
        nint n = ((delegate* unmanaged[Stdcall]<nint, nint>)v[4])(blob);
        var o = new byte[n];
        Marshal.Copy(p, o, 0, (int)n);
        Marshal.Release(blob);
        return o;
    }
}

/// <summary>Stands in for the real decoder: renders a moving synthetic desktop at the wanted frame rate.</summary>
internal sealed class DemoPresenter : IVideoPresenter
{
    private readonly SynthScene _scene;
    private readonly IDXGISwapChain2 _chain;
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _run = new(false);
    private readonly Thread _thread;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private ID3D11RenderTargetView? _view;
    private int _w = 64, _h = 64;
    private float _sx = 1, _sy = 1;
    private volatile bool _stop, _first, _paused;
    private volatile int _fps = 60;
    private double _shownFps;
    private Vector4 _tap = new(0, 0, -100, 0);
    private ScaleMode _scale;

    public DemoPresenter(int variant)
    {
        _scene = new SynthScene(variant);
        using var dxgi = _scene.Device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgi.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        using var chain = factory.CreateSwapChainForComposition(_scene.Device, new SwapChainDescription1
        {
            Width = 64, Height = 64, Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0), BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2, Scaling = Scaling.Stretch, SwapEffect = SwapEffect.FlipDiscard, AlphaMode = AlphaMode.Ignore,
        });
        _chain = chain.QueryInterface<IDXGISwapChain2>();
        _thread = new Thread(Loop) { IsBackground = true, Name = "Demo picture" };
        _thread.Start();
    }

    public nint SwapChain => _chain.NativePointer;
    public RenderStats Stats => new(2.1, 3.4, _shownFps, 0, true, "D3D11 演示");
    public bool LowestDelay { get; set; }
    public ScaleMode Scale { get => _scale; set => _scale = value; }
    public int VideoWidth => _scene.Width;
    public int VideoHeight => _scene.Height;
    public event Action<int, int>? VideoSizeChanged;
    public event Action? FirstFrame;
    public event Action? NeedKeyFrame { add { } remove { } }

    public void Configure(VideoFormat format) => _fps = Math.Max(1, format.Fps);

    public void Submit(ReadOnlySpan<byte> frame, bool keyFrame, long receivedTicks) { }

    public void Play(bool on)
    {
        if (!on)
        {
            lock (_gate) _paused = true;
            _run.Reset();
            return;
        }
        lock (_gate) { _paused = false; _first = false; }
        VideoSizeChanged?.Invoke(VideoWidth, VideoHeight);
        _run.Set();
    }

    /// <summary>Stops drawing but keeps the device, chain and warm resources for the next demo session.</summary>
    public void Park()
    {
        lock (_gate) { if (_stop) return; _paused = true; }
        _run.Reset();
        _tap = new(0, 0, -100, 0);
        _shownFps = 0;
    }

    public void Tap(double u, double v) => _tap = new((float)u, (float)v, (float)_clock.Elapsed.TotalSeconds, 0);

    public void Resize(int w, int h, float sx, float sy)
    {
        if (w < 1 || h < 1) return;
        lock (_gate)
        {
            if (_stop) return;
            (_sx, _sy) = (sx, sy);
            if (w != _w || h != _h || _view == null)
            {
                _view?.Dispose();
                _view = null;
                _scene.Context.ClearState();
                _scene.Context.Flush();
                _chain.ResizeBuffers(0, (uint)w, (uint)h, Format.Unknown, SwapChainFlags.None).CheckError();
                (_w, _h) = (w, h);
                Open();
            }
            _chain.MatrixTransform = new Matrix3x2(1 / sx, 0, 0, 1 / sy, 0, 0);
            if (_run.IsSet) Render();
        }
    }

    private void Open()
    {
        using var back = _chain.GetBuffer<ID3D11Texture2D>(0);
        _view = _scene.Device.CreateRenderTargetView(back);
    }

    private Vector4 Picture()
    {
        double vw = VideoWidth, vh = VideoHeight;
        double k = _scale switch { ScaleMode.Fill => Math.Max(_w / vw, _h / vh), ScaleMode.Actual => 1, _ => Math.Min(_w / vw, _h / vh) };
        return new((float)((_w - vw * k) / 2), (float)((_h - vh * k) / 2), (float)(vw * k), (float)(vh * k));
    }

    public bool TryMap(double x, double y, out double u, out double v)
    {
        var d = Picture();
        (u, v) = ((x - d.X) / d.Z, (y - d.Y) / d.W);
        return u is >= 0 and <= 1 && v is >= 0 and <= 1;
    }

    private void Render()
    {
        if (_view == null) Open();
        float t = (float)_clock.Elapsed.TotalSeconds;
        _scene.Draw(_view!, _w, _h, Picture(), t, _tap with { Z = t - _tap.Z });
        _chain.Present(0, PresentFlags.None);
    }

    private void Loop()
    {
        long frames = 0;
        double next = 0, mark = 0;
        while (!_stop)
        {
            _run.Wait();
            if (_stop) break;
            bool drew = false;
            double now = 0;
            lock (_gate)
            {
                if (_stop) break;
                if (_paused) { _run.Reset(); continue; }
                now = _clock.Elapsed.TotalMilliseconds;
                if (now >= next)
                {
                    next = Math.Max(next + 1000.0 / _fps, now - 50);
                    Render();
                    drew = true;
                }
            }
            if (!drew) { Thread.Sleep(1); continue; }
            frames++;
            if (!_first) { _first = true; FirstFrame?.Invoke(); }
            if (now - mark > 1000) { _shownFps = frames * 1000 / (now - mark); frames = 0; mark = now; }
        }
    }

    public byte[]? Snapshot()
    {
        lock (_gate)
        {
            if (_stop) return null;
            return Png.Encode(_scene.Still(VideoWidth, VideoHeight, (float)_clock.Elapsed.TotalSeconds), VideoWidth, VideoHeight, VideoWidth * 4);
        }
    }

    public void Dispose()
    {
        lock (_gate) { if (_stop) return; _stop = true; }
        _run.Set();
        if (Thread.CurrentThread != _thread) _thread.Join();
        _scene.Context.ClearState();
        _scene.Context.Flush();
        _view?.Dispose(); _view = null;
        _chain.Dispose();
        _scene.Dispose();
        _run.Dispose();
        VideoSizeChanged = null;
        FirstFrame = null;
    }
}
