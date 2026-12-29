using System.Runtime.InteropServices;
using Lumio.App.Demo;

namespace Lumio.App.Services;

/// <summary>Small live picture of this computer. Called on a worker thread, at a low rate, only while it is visible.</summary>
public interface IThumbnailSource : IDisposable
{
    (int Width, int Height) Size { get; }
    /// <summary>BGRA pixels of Size, or null when no picture can be taken now (for example a locked screen).</summary>
    byte[]? Take();
}

/// <summary>Primary screen shrunk by GDI. No capture border, no GPU session, a few milliseconds per picture.</summary>
public sealed class GdiThumbnail : IThumbnailSource
{
    private const int Height = 270;
    private readonly nint _dc = Native.CreateCompatibleDC(0);
    private nint _bmp, _old, _bits;
    private byte[] _pixels = [];

    public (int Width, int Height) Size { get; private set; } = Measure();

    private static (int, int) Measure()
    {
        int w = Native.GetSystemMetrics(0), h = Native.GetSystemMetrics(1);
        return h <= 0 ? (480, Height) : (Math.Max(2, Height * w / h & ~1), Height);
    }

    public byte[]? Take()
    {
        var size = Measure();
        if (size != Size || _bmp == 0)
        {
            Release();
            Size = size;
            _bmp = Native.CreateDIBSection(_dc, Native.Dib(size.Item1, size.Item2), 0, out _bits, 0, 0);
            if (_bmp == 0) return null;
            _old = Native.SelectObject(_dc, _bmp);
            _pixels = new byte[size.Item1 * size.Item2 * 4];
            Native.SetStretchBltMode(_dc, 4);
            Native.SetBrushOrgEx(_dc, 0, 0, 0);
        }
        nint screen = Native.GetDC(0);
        bool ok = Native.StretchBlt(_dc, 0, 0, Size.Width, Size.Height, screen, 0, 0, Native.GetSystemMetrics(0), Native.GetSystemMetrics(1), 0x00CC0020);
        Native.ReleaseDC(0, screen);
        if (!ok) return null;
        Native.GdiFlush();
        Marshal.Copy(_bits, _pixels, 0, _pixels.Length);
        // GDI leaves the alpha byte at 0. The bitmap is shown as premultiplied, so 0 would wash the picture out.
        for (int i = 3; i < _pixels.Length; i += 4) _pixels[i] = 255;
        return _pixels;
    }

    private void Release()
    {
        if (_bmp == 0) return;
        Native.SelectObject(_dc, _old);
        Native.DeleteObject(_bmp);
        _bmp = 0;
    }

    public void Dispose() { Release(); Native.DeleteDC(_dc); }
}

internal sealed class DemoThumbnail : IThumbnailSource
{
    private SynthScene? _scene;
    private float _time;
    public (int Width, int Height) Size => (640, 360);
    public byte[]? Take() { _scene ??= new SynthScene(4); return _scene.Still(640, 360, _time += 2); }
    public void Dispose() => _scene?.Dispose();
}
