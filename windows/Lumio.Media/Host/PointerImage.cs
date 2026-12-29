using System.Numerics;
using Lumio.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Lumio.Media;

/// <summary>A pointer shape as Desktop Duplication delivers it, normalised to 32 bit.</summary>
internal sealed class PointerImage
{
    public const int Monochrome = 1, Colour = 2, MaskedColour = 4;

    public int Id { get; }
    public int Width { get; }
    public int Height { get; }
    public int HotX { get; }
    public int HotY { get; }
    /// <summary>False: straight alpha. True: alpha 0 replaces the desktop, alpha 255 is XORed with it.</summary>
    public bool Mask { get; }
    /// <summary>B, G, R, A without row padding.</summary>
    public byte[] Pixels { get; }

    private byte[]? _png;

    private PointerImage(int id, int width, int height, int hotX, int hotY, bool mask, byte[] pixels) =>
        (Id, Width, Height, HotX, HotY, Mask, Pixels) = (id, width, height, hotX, hotY, mask, pixels);

    public static PointerImage? Parse(int type, int width, int height, int pitch, int hotX, int hotY, ReadOnlySpan<byte> data)
    {
        byte[] pixels;
        var mask = false;
        switch (type)
        {
            case Monochrome:
                // Two one-bit masks above each other: AND, then XOR.
                height /= 2;
                if (width <= 0 || height <= 0 || data.Length < pitch * height * 2) return null;
                mask = true;
                pixels = new byte[width * height * 4];
                for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    var bit = 0x80 >> (x & 7);
                    var and = (data[y * pitch + x / 8] & bit) != 0;
                    var xor = (data[(y + height) * pitch + x / 8] & bit) != 0;
                    var o = (y * width + x) * 4;
                    pixels[o] = pixels[o + 1] = pixels[o + 2] = xor ? (byte)255 : (byte)0;
                    pixels[o + 3] = and ? (byte)255 : (byte)0;
                }

                break;
            case Colour or MaskedColour:
                if (width <= 0 || height <= 0 || data.Length < pitch * height) return null;
                mask = type == MaskedColour;
                pixels = new byte[width * height * 4];
                for (var y = 0; y < height; y++) data.Slice(y * pitch, width * 4).CopyTo(pixels.AsSpan(y * width * 4));
                break;
            default:
                return null;
        }

        var hash = new HashCode();
        hash.Add(width);
        hash.Add(hotX);
        hash.Add(hotY);
        hash.Add(mask);
        hash.AddBytes(pixels);
        return new PointerImage(hash.ToHashCode() & int.MaxValue, width, height, hotX, hotY, mask, pixels);
    }

    /// <summary>For a viewer that draws the pointer itself. The PNG is always present, so any viewer can join late.</summary>
    public CursorShape ToShape(bool visible) =>
        new(visible, Id, HotX, HotY, Width, Height, _png ??= Png.Encode(Mask ? Flatten() : Pixels, Width, Height, Width * 4, true));

    /// <summary>Inverting pixels cannot be expressed in a PNG: they become black with a white rim, readable on anything.</summary>
    private byte[] Flatten()
    {
        var result = new byte[Pixels.Length];
        bool Inverts(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Width || y >= Height) return false;
            var o = (y * Width + x) * 4;
            return Pixels[o + 3] > 127 && (Pixels[o] | Pixels[o + 1] | Pixels[o + 2]) != 0;
        }

        for (var y = 0; y < Height; y++)
        for (var x = 0; x < Width; x++)
        {
            var o = (y * Width + x) * 4;
            if (Pixels[o + 3] <= 127)
            {
                Pixels.AsSpan(o, 3).CopyTo(result.AsSpan(o));
                result[o + 3] = 255;
            }
            else if (Inverts(x, y))
            {
                result[o + 3] = 255;
            }
            else
            {
                var near = false;
                for (var dy = -1; dy <= 1 && !near; dy++)
                for (var dx = -1; dx <= 1 && !near; dx++)
                    near = Inverts(x + dx, y + dy);
                if (near) result.AsSpan(o, 4).Fill(255);
            }
        }

        return result;
    }
}

/// <summary>Draws the pointer into the captured picture and takes it out again, touching only the pixels below it.</summary>
internal sealed class PointerPainter(GpuDevice gpu) : IDisposable
{
    private GpuPicture? _below;
    private ID3D11Texture2D? _shape;
    private ID3D11ShaderResourceView? _shapeView;
    private int _shapeId = -1;
    private (int X, int Y, int Width, int Height) _drawn;

    /// <summary>Call inside the exclusive scope. Returns false when nothing of the pointer is inside the picture.</summary>
    public bool Draw(GpuPicture picture, PointerImage image, int x, int y)
    {
        int left = Math.Max(x, 0), top = Math.Max(y, 0);
        int right = Math.Min(x + image.Width, picture.Width), bottom = Math.Min(y + image.Height, picture.Height);
        if (right <= left || bottom <= top) return false;

        if (_below == null || _below.Width < image.Width || _below.Height < image.Height)
        {
            _below?.Dispose();
            _below = new GpuPicture(gpu, Math.Max(64, image.Width), Math.Max(64, image.Height), Format.B8G8R8A8_UNorm);
        }

        if (_shape == null || _shapeId != image.Id || _shape.Description.Width != image.Width || _shape.Description.Height != image.Height)
        {
            _shapeView?.Dispose();
            _shape?.Dispose();
            _shape = gpu.CreateTexture(image.Width, image.Height, Format.B8G8R8A8_UNorm, BindFlags.ShaderResource);
            gpu.Context.UpdateSubresource<byte>(image.Pixels, _shape, 0, (uint)image.Width * 4, 0);
            _shapeView = gpu.Device.CreateShaderResourceView(_shape);
            _shapeId = image.Id;
        }

        _drawn = (left, top, right - left, bottom - top);
        gpu.Context.CopySubresourceRegion(_below.Texture, 0, 0, 0, 0, picture.Texture, 0, new Box(left, top, 0, right, bottom, 1));
        var passes = gpu.Passes;
        passes.Begin();
        passes.Run(passes.Pointer, picture.Rtv, new PassConstants
        {
            A = new Vector4(left, top, 0, 0), B = new Vector4(left - x, top - y, 0, 0), C = new Vector4(image.Mask ? 1 : 0, 0, 0, 0)
        }, left, top, right - left, bottom - top, _below.Srv, _shapeView);
        passes.End();
        return true;
    }

    /// <summary>Puts the saved pixels back.</summary>
    public void Erase(GpuPicture picture)
    {
        var (x, y, w, h) = _drawn;
        gpu.Context.CopySubresourceRegion(picture.Texture, 0, (uint)x, (uint)y, 0, _below!.Texture, 0, new Box(0, 0, 0, w, h, 1));
    }

    public void Dispose()
    {
        _below?.Dispose();
        _shapeView?.Dispose();
        _shape?.Dispose();
    }
}
