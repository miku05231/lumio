using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Lumio.Media;

/// <summary>One D3D11 device with its shared shader passes. The immediate context may be used from several threads:
/// single calls are safe by themselves, a state-then-draw sequence must run inside <see cref="Exclusive"/>.</summary>
internal sealed class GpuDevice : IDisposable
{
    public const uint Nvidia = 0x10DE, Amd = 0x1002, Intel = 0x8086;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public string AdapterName { get; }
    public uint Vendor { get; }
    public long AdapterLuid { get; }
    public ShaderPasses Passes { get; }

    private readonly ID3D11Multithread _threads;

    private GpuDevice(IDXGIAdapter1 adapter)
    {
        var d = adapter.Description1;
        AdapterName = d.Description.TrimEnd('\0');
        Vendor = (uint)d.VendorId;
        AdapterLuid = ((long)d.Luid.HighPart << 32) | (uint)d.Luid.LowPart;
        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0];
        var r = D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            levels, out ID3D11Device? device, out ID3D11DeviceContext? context);
        if (r.Failure) // Basic Render Driver and some virtual GPUs have no video support.
            r = D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, levels, out device, out context);
        r.CheckError();
        Device = device!;
        Context = context!;
        _threads = Context.QueryInterface<ID3D11Multithread>();
        _threads.SetMultithreadProtected(true);
        using (var dxgi = Device.QueryInterface<IDXGIDevice1>())
        {
            dxgi.MaximumFrameLatency = 1;
            var p = dxgi.SetGPUThreadPriority(7);
            if (p.Failure) MediaLog.Debug($"GPU thread priority was not raised: {p.Code:X8}");
        }

        try { Passes = new ShaderPasses(this); }
        catch
        {
            _threads.Dispose();
            Context.Dispose();
            Device.Dispose();
            throw;
        }
    }

    public bool Removed => Device.DeviceRemovedReason.Failure;

    public Scope Exclusive() => new(_threads);

    public readonly struct Scope : IDisposable
    {
        private readonly ID3D11Multithread _t;
        public Scope(ID3D11Multithread t) { _t = t; t.Enter(); }
        public void Dispose() => _t.Leave();
    }

    /// <summary>The device of the adapter that drives this GDI display ("\\.\DISPLAY1"), and that output.</summary>
    public static GpuDevice? ForDisplay(string gdiName, out IDXGIOutput? output)
    {
        output = null;
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            using (adapter)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out var found).Success; o++)
                {
                    if (string.Equals(found.Description.DeviceName.TrimEnd('\0'), gdiName, StringComparison.OrdinalIgnoreCase))
                    {
                        output = found;
                        try { return new GpuDevice(adapter); }
                        catch { found.Dispose(); output = null; throw; }
                    }

                    found.Dispose();
                }
            }
        }

        return null;
    }

    /// <summary>The device of one adapter, known by its number, which is the same in every process until Windows starts again.</summary>
    public static GpuDevice? ForAdapter(long luid)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            using (adapter)
            {
                var id = adapter.Description1.Luid;
                if ((((long)id.HighPart << 32) | (uint)id.LowPart) == luid) return new GpuDevice(adapter);
            }
        }

        return null;
    }

    /// <summary>The adapter that drives the primary display, which is where a viewer window most likely is.</summary>
    public static GpuDevice ForViewer()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        Exception? last = null;
        for (var pass = 0; pass < 3; pass++)
        {
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                using (adapter)
                {
                    var software = (adapter.Description1.Flags & AdapterFlags.Software) != 0;
                    var fits = pass switch { 0 => !software && OwnsPrimary(adapter), 1 => !software, _ => true };
                    if (!fits) continue;
                    try { return new GpuDevice(adapter); }
                    catch (Exception ex) { last = ex; MediaLog.Warn($"No device on {adapter.Description1.Description}", ex); }
                }
            }
        }

        throw new InvalidOperationException("没有可用的 Direct3D 11 显卡", last);
    }

    private static bool OwnsPrimary(IDXGIAdapter1 adapter)
    {
        for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
        {
            using (output)
            {
                var r = output.Description.DesktopCoordinates;
                if (r.Left == 0 && r.Top == 0 && output.Description.AttachedToDesktop) return true;
            }
        }

        return false;
    }

    public ID3D11Texture2D CreateTexture(int width, int height, Format format, BindFlags bind,
        ResourceUsage usage = ResourceUsage.Default, CpuAccessFlags cpu = CpuAccessFlags.None) =>
        Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = format,
            SampleDescription = new SampleDescription(1, 0), Usage = usage, BindFlags = bind, CPUAccessFlags = cpu
        });

    public void Dispose()
    {
        Passes.Dispose();
        try
        {
            Context.ClearState();
            Context.Flush();
        }
        catch (SharpGen.Runtime.SharpGenException ex) { MediaLog.Debug("Flush on a lost device: " + ex.Message); }

        _threads.Dispose();
        Context.Dispose();
        Device.Dispose();
    }

    /// <summary>Asks the scheduler to favour this process, so that streaming survives a game that fills the GPU.</summary>
    public static void RaiseProcessPriority()
    {
        if (Interlocked.Exchange(ref _raised, 1) != 0) return;
        const int high = 4;
        var status = D3DKMTSetProcessSchedulingPriorityClass(GetCurrentProcess(), high);
        if (status != 0) MediaLog.Debug($"GPU scheduling priority was not raised: {status:X8}");
    }

    private static int _raised;
    [DllImport("gdi32.dll")] private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr process, int priority);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
}

/// <summary>A texture together with the views the passes need.</summary>
internal sealed class GpuPicture : IDisposable
{
    public ID3D11Texture2D Texture { get; }
    public ID3D11ShaderResourceView Srv { get; }
    public ID3D11RenderTargetView Rtv { get; }
    public int Width { get; }
    public int Height { get; }

    public GpuPicture(GpuDevice gpu, int width, int height, Format format)
    {
        (Width, Height) = (width, height);
        Texture = gpu.CreateTexture(width, height, format, BindFlags.ShaderResource | BindFlags.RenderTarget);
        Srv = gpu.Device.CreateShaderResourceView(Texture);
        Rtv = gpu.Device.CreateRenderTargetView(Texture);
    }

    public void Dispose()
    {
        Srv.Dispose();
        Rtv.Dispose();
        Texture.Dispose();
    }
}
