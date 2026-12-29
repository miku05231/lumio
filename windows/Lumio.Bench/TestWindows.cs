using System.Numerics;
using System.Runtime.InteropServices;
using Lumio.Media;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Lumio.Bench;

/// <summary>A small window whose content changes with every refresh of the display, so that there is something to stream.</summary>
internal sealed class MovingWindow : IDisposable
{
    private readonly WindowThread _host;
    private readonly nint _window;
    private readonly Thread _thread;
    private volatile bool _stop;
    public int Frames { get; private set; }

    public MovingWindow(int left, int top, int width = 480, int height = 300)
    {
        _host = new WindowThread("bench window", (_, _, _, _) => null, false);
        nint w = 0;
        _host.Invoke(() =>
        {
            w = WindowThread.CreateWindow(0x08000000 | 0x80 | 0x8, 0x80000000, left, top, width, height, 0, (_, _, _, _) => null);
            Win.ShowWindow(w, 4);
        });
        _window = w;
        _thread = new Thread(() => Draw(width, height)) { IsBackground = true };
        _thread.Start();
    }

    private void Draw(int width, int height)
    {
        using var gpu = GpuDevice.ForViewer();
        using var dxgi = gpu.Device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgi.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        using var chain = factory.CreateSwapChainForHwnd(gpu.Device, _window, new SwapChainDescription1
        {
            Width = (uint)width, Height = (uint)height, Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput, BufferCount = 2, SwapEffect = SwapEffect.FlipDiscard, AlphaMode = AlphaMode.Ignore
        });
        using var noise = TestPicture.Create(gpu, width, height);
        while (!_stop)
        {
            using (var buffer = chain.GetBuffer<ID3D11Texture2D>(0))
            {
                // Scroll the test picture and flash one block: real motion for the encoder.
                var shift = (uint)(Frames * 7 % width);
                gpu.Context.CopySubresourceRegion(buffer, 0, shift, 0, 0, noise.Texture, 0, new Vortice.Mathematics.Box(0, 0, 0, (int)(width - shift), height, 1));
                if (shift > 0) gpu.Context.CopySubresourceRegion(buffer, 0, 0, 0, 0, noise.Texture, 0, new Vortice.Mathematics.Box((int)(width - shift), 0, 0, width, height, 1));
            }

            chain.Present(1);
            Frames++;
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join();
        _host.Invoke(() => Win.DestroyWindow(_window));
        _host.Dispose();
    }
}

/// <summary>A window that shows a composition swap chain the way a SwapChainPanel does.</summary>
internal sealed unsafe class CompositionWindow : IDisposable
{
    private readonly WindowThread _host;
    private readonly nint _window, _device, _target, _visual;

    public CompositionWindow(nint swapChain, int left, int top, int width, int height)
    {
        _host = new WindowThread("bench viewer", (_, _, _, _) => null, false);
        nint w = 0;
        _host.Invoke(() =>
        {
            w = WindowThread.CreateWindow(0x08000000 | 0x80 | 0x8 | 0x00200000, 0x80000000, left, top, width, height, 0, (_, _, _, _) => null);
            Win.ShowWindow(w, 4);
        });
        _window = w;
        var id = new Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3");
        nint device, target, visual;
        Marshal.ThrowExceptionForHR(DCompositionCreateDevice(0, &id, &device));
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)Method(device, 6))(device, w, 1, &target));
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(device, 7))(device, &visual));
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int>)Method(visual, 15))(visual, swapChain));
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int>)Method(target, 3))(target, visual));
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int>)Method(device, 3))(device));
        (_device, _target, _visual) = (device, target, visual);
    }

    private static void* Method(nint o, int index) => (*(void***)o)[index];

    public void Dispose()
    {
        ((delegate* unmanaged[Stdcall]<nint, nint, int>)Method(_visual, 15))(_visual, 0);
        ((delegate* unmanaged[Stdcall]<nint, int>)Method(_device, 3))(_device);
        Marshal.Release(_visual);
        Marshal.Release(_target);
        Marshal.Release(_device);
        _host.Invoke(() => Win.DestroyWindow(_window));
        _host.Dispose();
    }

    [DllImport("dcomp.dll")] private static extern int DCompositionCreateDevice(nint dxgi, Guid* id, nint* device);
}

internal static class Win
{
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint window, int how);
    [DllImport("user32.dll")] public static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] public static extern nint SetFocus(nint window);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(nint window);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);

    /// <summary>
    /// Brings one of our freshly created test windows to the foreground from its own thread. Windows only lets the
    /// foreground process hand the foreground on; when the taskbar (or another program that keeps the foreground)
    /// has it, asking again is not enough. Joining the input queue of that thread for the call lets the request through.
    /// </summary>
    public static bool Focus(nint window)
    {
        var until = Environment.TickCount64 + 2000;
        do
        {
            var foreground = GetForegroundWindow();
            if (foreground == window) return true;
            var foregroundThread = GetWindowThreadProcessId(foreground, out _);
            var current = GetCurrentThreadId();
            var attached = foregroundThread != 0 && foregroundThread != current && AttachThreadInput(current, foregroundThread, true);
            try
            {
                ShowWindow(window, 5);
                BringWindowToTop(window);
                SetForegroundWindow(window);
                SetFocus(window);
            }
            finally
            {
                if (attached) AttachThreadInput(current, foregroundThread, false);
            }
            Thread.Sleep(30);
            if (GetForegroundWindow() == window) return true;
        } while (Environment.TickCount64 < until);
        return false;
    }
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] public static extern bool RegisterTouchWindow(nint window, uint flags);
    [DllImport("user32.dll")] public static extern bool GetPointerInfo(uint id, byte[] info);
    [DllImport("imm32.dll")] public static extern bool ImmAssociateContextEx(nint window, nint context, uint flags);
}

/// <summary>A synthetic desktop: flat colours, gradients, fine text-like lines and a photo-like area.</summary>
internal static class TestPicture
{
    /// <summary>Named flat patches used by the colour check: B, G, R.</summary>
    public static readonly (string Name, byte R, byte G, byte B)[] Patches =
    [
        ("white", 255, 255, 255), ("black", 0, 0, 0), ("grey", 128, 128, 128), ("red", 255, 0, 0), ("green", 0, 255, 0), ("blue", 0, 0, 255),
        ("yellow", 255, 255, 0), ("cyan", 0, 255, 255), ("magenta", 255, 0, 255), ("skin", 224, 172, 138), ("teal", 57, 197, 187), ("navy", 16, 32, 80)
    ];

    public static (int X, int Y, int Width, int Height) PatchArea(int index, int width, int height)
    {
        int w = width / Patches.Length, h = height / 5;
        return (index * w, 0, w, h);
    }

    public static byte[] Pixels(int width, int height, int phase = 0)
    {
        var p = new byte[width * height * 4];
        int patch = width / Patches.Length, fifth = height / 5;
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; x++)
            {
                byte r, g, b;
                if (y < fifth) (_, r, g, b) = Patches[Math.Min(x / patch, Patches.Length - 1)];
                else if (y < 2 * fifth) // smooth ramps
                {
                    var t = (byte)(x * 255 / Math.Max(1, width - 1));
                    (r, g, b) = ((y - fifth) * 4 / fifth) switch { 0 => (t, t, t), 1 => (t, (byte)0, (byte)0), 2 => ((byte)0, t, (byte)0), _ => ((byte)0, (byte)0, t) };
                }
                else if (y < 3 * fifth) // dark strokes on white, like text
                {
                    var on = (x * 7 + y / 9 * 31) % 13 < 3 && y % 9 < 7 || y % 18 == 4 && x % 40 < 22;
                    r = g = b = on ? (byte)24 : (byte)250;
                }
                else // soft shapes with some grain
                {
                    double u = (x + phase) * 0.013, v = y * 0.017;
                    var s = Math.Sin(u) * Math.Cos(v) + Math.Sin(u * 0.37 + v * 0.6);
                    var grain = (x * 1103515245 + y * 12345 + x * y) >> 16 & 7;
                    r = (byte)Math.Clamp(128 + s * 50 + grain, 0, 255);
                    g = (byte)Math.Clamp(120 + s * 38 + grain, 0, 255);
                    b = (byte)Math.Clamp(140 - s * 44 + grain, 0, 255);
                }

                var o = (y * width + x) * 4;
                (p[o], p[o + 1], p[o + 2], p[o + 3]) = (b, g, r, 255);
            }
        });
        return p;
    }

    public static GpuPicture Create(GpuDevice gpu, int width, int height, int phase = 0)
    {
        var picture = new GpuPicture(gpu, width, height, Format.B8G8R8A8_UNorm);
        gpu.Context.UpdateSubresource<byte>(Pixels(width, height, phase), picture.Texture, 0, (uint)width * 4, 0);
        return picture;
    }
}
