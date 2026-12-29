using System.Numerics;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using DxgiResult = Vortice.DXGI.ResultCode;

namespace Lumio.Media;

/// <param name="ByHand">Moved last by somebody at this computer and not by a viewer.</param>
internal readonly record struct PointerState(PointerImage? Image, bool Visible, int X, int Y, int Version, bool ByHand);

/// <summary>
/// Desktop Duplication of one output on its own thread. The newest desktop is always kept in one of three
/// textures, so taking a picture never waits for the display and the display never waits for the encoder.
/// </summary>
internal sealed class DesktopCapture : IDisposable
{
    private readonly GpuDevice _gpu;
    private readonly string _gdiName;
    private readonly GpuPicture[] _ring = new GpuPicture[3];
    private readonly List<GpuPicture> _retired = new(); // older rings stay alive while the encoder may still hold a picture of them
    private readonly object _gate = new();
    private readonly Thread _thread;
    private readonly ManualResetEvent _stop = new(false);
    private IDXGIOutput? _output;
    private IDXGIOutputDuplication? _duplication;
    private byte[] _shapeBuffer = new byte[64 * 64 * 4];
    private ID3D11ShaderResourceView? _ingestView;
    private ID3D11Texture2D? _ingestCopy;
    private int _quarterTurns;
    private float _sdrWhite;
    private int _latest = -1, _held = -1;
    private long _latestTicks;
    private PointerState _pointer;

    /// <summary>Upright size of the desktop in pixels. Taken from the real duplicated picture, see Adopt.</summary>
    public int Width { get; private set; }
    public int Height { get; private set; }
    /// <summary>Signalled after every new picture, pointer change or loss.</summary>
    public AutoResetEvent Changed { get; } = new(false);
    /// <summary>Counts pictures. Zero until the first one.</summary>
    public int Version { get; private set; }
    /// <summary>The display changed so much that everything has to be built again.</summary>
    public volatile string? Lost;
    /// <summary>False while the secure desktop or a mode change hides the display.</summary>
    public volatile bool Active;
    public long LastArrival { get; private set; }
    public long LastArrivalGap { get; private set; }

    /// <param name="width">Real desktop width from the display configuration. DXGI reports the size divided by the display
    /// scale when the process is not DPI aware, while the duplicated pictures are always in real pixels.</param>
    public DesktopCapture(GpuDevice gpu, IDXGIOutput output, string gdiName, int width = 0, int height = 0)
    {
        (_gpu, _output, _gdiName) = (gpu, output, gdiName);
        using var dpi = new DpiScope();
        var r = output.Description.DesktopCoordinates;
        (Width, Height) = (width, height);
        if (Width <= 0 || Height <= 0) (Width, Height) = (r.Right - r.Left, r.Bottom - r.Top);
        if (Width <= 0 || Height <= 0) throw new InvalidOperationException("显示器没有启用");
        for (var i = 0; i < 3; i++) _ring[i] = new GpuPicture(gpu, Width, Height, Format.B8G8R8A8_UNorm);
        _thread = new Thread(Run) { IsBackground = true, Name = "Lumio capture", Priority = ThreadPriority.Highest };
    }

    public void Start() => _thread.Start();

    /// <summary>Reserves the newest picture for the caller until the next call.</summary>
    public GpuPicture? Take(out long presentTicks, out int version)
    {
        lock (_gate)
        {
            presentTicks = _latestTicks;
            version = Version;
            if (_latest < 0) return null;
            _held = _latest;
            return _ring[_held];
        }
    }

    public PointerState Pointer { get { lock (_gate) return _pointer; } }

    private void Run()
    {
        using var mmcss = new MmcssScope("Capture", 2);
        using var dpi = new DpiScope();
        using var waiter = new PreciseWaiter();
        var failures = 0;
        try
        {
            while (!_stop.WaitOne(0))
            {
                if (_duplication == null)
                {
                    if (!TryDuplicate(failures))
                    {
                        if (Lost != null) return;
                        // UAC prompt, lock screen or mode switch: try soon at first, then twice a second.
                        if (_stop.WaitOne(Math.Min(500, 20 << Math.Min(failures, 5)))) return;
                        failures++;
                        continue;
                    }

                    failures = 0;
                }

                var r = Step(waiter);
                if (r.Success) continue;
                if (_gpu.Removed)
                {
                    SetLost("graphics device removed " + _gpu.Device.DeviceRemovedReason.Code.ToString("X8"));
                    return;
                }

                MediaLog.Info($"Desktop duplication of {_gdiName} ended ({r.Code:X8}), opening it again");
                CloseDuplication();
            }
        }
        catch (Exception ex)
        {
            MediaLog.Error("Capture thread", ex);
            SetLost(ex.Message);
        }
        finally
        {
            CloseDuplication();
        }
    }

    private void SetLost(string why)
    {
        Active = false;
        Lost = why;
        Changed.Set();
    }

    private void CloseDuplication()
    {
        Active = false;
        _ingestView?.Dispose();
        _ingestView = null;
        _ingestCopy?.Dispose();
        _ingestCopy = null;
        _duplication?.Dispose();
        _duplication = null;
    }

    private bool TryDuplicate(int failures)
    {
        try
        {
            if (_output == null || failures > 0)
            {
                _output?.Dispose();
                _output = FindOutput(out var sameAdapter);
                if (_output == null)
                {
                    if (failures > 8) SetLost("display not found");
                    return false;
                }

                if (!sameAdapter)
                {
                    SetLost("display moved to another graphics card");
                    return false;
                }
            }

            var d = _output.Description;
            var r = d.DesktopCoordinates;
            if (r.Right - r.Left != Width || r.Bottom - r.Top != Height)
            {
                // Also seen for a moment while the mode changes back and forth, hence the second look.
                if (failures > 0) SetLost($"display is {r.Right - r.Left}x{r.Bottom - r.Top} now");
                return false;
            }

            _duplication = Duplicate(_output);
            var info = _duplication.Description;
            _quarterTurns = info.Rotation switch
            {
                ModeRotation.Rotate90 => 1, ModeRotation.Rotate180 => 2, ModeRotation.Rotate270 => 3, _ => 0
            };
            _sdrWhite = info.ModeDescription.Format == Format.R16G16B16A16_Float ? DisplayCatalog.SdrWhite(_gdiName) : 0;
            Active = true;
            return true;
        }
        catch (SharpGenException ex)
        {
            if (_gpu.Removed) SetLost("graphics device removed");
            else if (failures is 0 or 5) MediaLog.Info($"Desktop duplication is not available now: {ex.ResultCode.Code:X8}");
            return false;
        }
    }

    private IDXGIOutput? FindOutput(out bool sameAdapter)
    {
        sameAdapter = true;
        // A fresh factory: the old one does not see outputs that changed since it was created.
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            using (adapter)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                {
                    if (string.Equals(output.Description.DeviceName.TrimEnd('\0'), _gdiName, StringComparison.OrdinalIgnoreCase))
                    {
                        var luid = adapter.Description1.Luid;
                        sameAdapter = (((long)luid.HighPart << 32) | (uint)luid.LowPart) == _gpu.AdapterLuid;
                        return output;
                    }

                    output.Dispose();
                }
            }
        }

        return null;
    }

    private IDXGIOutputDuplication Duplicate(IDXGIOutput output)
    {
        using var output5 = output.QueryInterfaceOrNull<IDXGIOutput5>();
        if (output5 != null)
        {
            try
            {
                // Order is preference: an HDR desktop arrives as linear scRGB, everything else as plain BGRA.
                return DisplayCatalog.HdrOn(_gdiName)
                    ? output5.DuplicateOutput1(_gpu.Device, [Format.R16G16B16A16_Float, Format.B8G8R8A8_UNorm])
                    : output5.DuplicateOutput1(_gpu.Device, [Format.B8G8R8A8_UNorm]);
            }
            catch (SharpGenException ex) when (ex.ResultCode == DxgiResult.Unsupported || ex.ResultCode == Result.InvalidArg || ex.ResultCode == Result.NoInterface)
            {
                MediaLog.Debug("DuplicateOutput1 is not usable here, falling back");
            }
        }

        using var output1 = output.QueryInterface<IDXGIOutput1>();
        return output1.DuplicateOutput(_gpu.Device);
    }

    private unsafe Result Step(PreciseWaiter waiter)
    {
        // Asking with a timeout blocks inside DXGI on the device this duplication belongs to. While that call waits
        // for the next refresh, NVENC (on the same device) cannot finish a picture: encodes then take a multiple of
        // the refresh interval. Asking without waiting and sleeping here keeps the device free in between.
        var r = _duplication!.AcquireNextFrame(0, out var info, out var resource);
        if (r == DxgiResult.WaitTimeout)
        {
            waiter.Sleep(Clock.Now + Clock.FromMs(0.5));
            return Result.Ok;
        }
        if (r.Failure) return r;
        var changed = false;
        var resized = false;
        try
        {
            if (info.PointerShapeBufferSize > 0) ReadShape((int)info.PointerShapeBufferSize);
            if (info.LastMouseUpdateTime != 0)
            {
                lock (_gate)
                {
                    var p = info.PointerPosition;
                    var visible = (bool)p.Visible;
                    if (visible != _pointer.Visible || visible && (p.Position.X != _pointer.X || p.Position.Y != _pointer.Y))
                    {
                        _pointer = _pointer with
                        {
                            Visible = visible, X = visible ? p.Position.X : _pointer.X, Y = visible ? p.Position.Y : _pointer.Y,
                            Version = _pointer.Version + 1, ByHand = PointerOwner.MovedByHand(Clock.Now)
                        };
                        changed = true;
                    }
                }
            }
            else if (info.PointerShapeBufferSize > 0) changed = true;

            if (info.LastPresentTime != 0 || Version == 0)
            {
                using var desktop = resource!.QueryInterface<ID3D11Texture2D>();
                var got = desktop.Description;
                if ((int)got.Width != Width || (int)got.Height != Height)
                {
                    // The hint was not the real size (rotation, a mode change): believe the picture and start over.
                    MediaLog.Info($"Desktop is {got.Width}x{got.Height}, not {Width}x{Height}: starting again");
                    Adopt((int)got.Width, (int)got.Height);
                    resized = true;
                }
                else
                {
                    int slot;
                    lock (_gate) slot = _latest != 0 && _held != 0 ? 0 : _latest != 1 && _held != 1 ? 1 : 2;
                    Store(desktop, _ring[slot]);
                    var now = Clock.Now;
                    lock (_gate)
                    {
                        _latest = slot;
                        _latestTicks = info.LastPresentTime != 0 ? info.LastPresentTime : now;
                        Version++;
                        LastArrivalGap = now - LastArrival;
                        LastArrival = now;
                    }

                    changed = true;
                }
            }
        }
        finally
        {
            resource?.Dispose();
        }

        r = _duplication.ReleaseFrame();
        if (resized)
        {
            // The source thread sees this and builds the encoder for the new size.
            Lost = $"display is {Width}x{Height} now";
            Changed.Set();
            return r;
        }

        if (changed) Changed.Set();
        return r;
    }

    /// <summary>New pictures for a different desktop size; the old ones are only released when everything is closed.</summary>
    private void Adopt(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        lock (_gate)
        {
            _retired.AddRange(_ring);
            for (var i = 0; i < _ring.Length; i++) _ring[i] = new GpuPicture(_gpu, width, height, Format.B8G8R8A8_UNorm);
            Width = width;
            Height = height;
            _latest = -1;
            _held = -1;
        }
    }

    private void Store(ID3D11Texture2D desktop, GpuPicture target)
    {
        var d = desktop.Description;
        if (_quarterTurns == 0 && _sdrWhite == 0 && d.Format == Format.B8G8R8A8_UNorm)
        {
            _gpu.Context.CopyResource(target.Texture, desktop);
            return;
        }

        using var _ = _gpu.Exclusive();
        if (_ingestCopy == null)
        {
            _ingestCopy = _gpu.CreateTexture((int)d.Width, (int)d.Height, d.Format, BindFlags.ShaderResource);
            _ingestView = _gpu.Device.CreateShaderResourceView(_ingestCopy);
        }

        _gpu.Context.CopyResource(_ingestCopy, desktop);
        var passes = _gpu.Passes;
        passes.Begin();
        passes.Run(passes.Ingest, target.Rtv, new PassConstants { A = new Vector4(d.Width, d.Height, _quarterTurns, _sdrWhite) },
            0, 0, target.Width, target.Height, _ingestView!);
        passes.End();
    }

    private unsafe void ReadShape(int size)
    {
        if (_shapeBuffer.Length < size) _shapeBuffer = new byte[size];
        fixed (byte* p = _shapeBuffer)
        {
            var r = _duplication!.GetFramePointerShape((uint)size, (IntPtr)p, out var used, out var info);
            if (r.Failure)
            {
                MediaLog.Debug($"Pointer shape not read: {r.Code:X8}");
                return;
            }

            var image = PointerImage.Parse((int)info.Type, (int)info.Width, (int)info.Height, (int)info.Pitch,
                info.HotSpot.X, info.HotSpot.Y, _shapeBuffer.AsSpan(0, (int)used));
            if (image == null)
            {
                MediaLog.Debug($"Pointer shape of unknown type {info.Type} {info.Width}x{info.Height}");
                return;
            }

            lock (_gate) _pointer = _pointer with { Image = image, Version = _pointer.Version + 1 };
        }
    }

    public void Dispose()
    {
        _stop.Set();
        if (_thread.IsAlive) _thread.Join();
        _output?.Dispose();
        foreach (var p in _ring) p?.Dispose();
        foreach (var p in _retired) p.Dispose();
        _retired.Clear();
        Changed.Dispose();
        _stop.Dispose();
    }
}
