using System.Globalization;
using FFmpeg.AutoGen;
using Lumio.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;
using AvDevice = FFmpeg.AutoGen.AVD3D11VADeviceContext;
using AvFrames = FFmpeg.AutoGen.AVD3D11VAFramesContext;
using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;

namespace Lumio.Media;

internal enum EncoderPath
{
    /// <summary>The encoder takes our D3D11 textures (NVENC, AMF, Media Foundation).</summary>
    Direct3D,
    /// <summary>Quick Sync, on a session derived from our device.</summary>
    QuickSync,
    /// <summary>Pictures are read back and encoded by the CPU.</summary>
    Software
}

internal sealed record EncoderSpec(string Name, VideoCodec Codec, EncoderPath Path, string Label, bool LiveBitrate)
{
    /// <summary>All encoders worth trying on an adapter of this vendor, best first.</summary>
    public static IEnumerable<EncoderSpec> For(uint vendor)
    {
        EncoderSpec[] all =
        [
            new("hevc_nvenc", VideoCodec.Hevc, EncoderPath.Direct3D, "NVENC HEVC", true),
            new("h264_nvenc", VideoCodec.H264, EncoderPath.Direct3D, "NVENC H.264", true),
            new("av1_nvenc", VideoCodec.Av1, EncoderPath.Direct3D, "NVENC AV1", true),
            new("hevc_amf", VideoCodec.Hevc, EncoderPath.Direct3D, "AMF HEVC", false),
            new("h264_amf", VideoCodec.H264, EncoderPath.Direct3D, "AMF H.264", false),
            new("av1_amf", VideoCodec.Av1, EncoderPath.Direct3D, "AMF AV1", false),
            new("hevc_qsv", VideoCodec.Hevc, EncoderPath.QuickSync, "Quick Sync HEVC", true),
            new("h264_qsv", VideoCodec.H264, EncoderPath.QuickSync, "Quick Sync H.264", true),
            new("av1_qsv", VideoCodec.Av1, EncoderPath.QuickSync, "Quick Sync AV1", false),
            new("hevc_mf", VideoCodec.Hevc, EncoderPath.Direct3D, "Media Foundation HEVC", false),
            new("h264_mf", VideoCodec.H264, EncoderPath.Direct3D, "Media Foundation H.264", false),
            new("libx264", VideoCodec.H264, EncoderPath.Software, "x264", true),
            new("libopenh264", VideoCodec.H264, EncoderPath.Software, "OpenH264", false)
        ];
        var own = vendor switch { GpuDevice.Nvidia => "_nvenc", GpuDevice.Amd => "_amf", GpuDevice.Intel => "_qsv", _ => "?" };
        return all.Where(s => s.Name.EndsWith(own) || s.Name.EndsWith("_mf") || s.Path == EncoderPath.Software);
    }
}

internal sealed record EncoderTuning(int Preset = 1, bool SpatialAq = false, string Multipass = "disabled", double VbvFrames = 1.2);

/// <summary>Called for each finished picture; the data is valid only until the call returns.</summary>
internal delegate void PacketHandler(ReadOnlySpan<byte> data, bool key, long captureTicks);

/// <summary>One open FFmpeg encoder whose input pictures are NV12 textures on our own device.</summary>
internal sealed unsafe class VideoEncoder : IDisposable
{
    private const int QuickSyncPool = 8;

    public EncoderSpec Spec { get; }
    public VideoFormat Format { get; private set; }
    public bool ZeroCopy => Spec.Path != EncoderPath.Software;
    /// <summary>False when the driver cannot render into the encoder's own textures and a GPU copy is made.</summary>
    public bool RendersIntoPool { get; private set; }

    private readonly GpuDevice _gpu;
    private readonly EncoderTuning _tuning;
    private readonly int _openedFps;
    private readonly Dictionary<(nint Texture, int Slice), (ID3D11RenderTargetView Luma, ID3D11RenderTargetView Chroma)> _views = [];
    private readonly long[] _captureTicks = new long[64];
    private AVBufferRef* _device, _frames, _qsvDevice, _qsvFrames;
    private AVCodecContext* _codec;
    private AVFrame* _frame, _mapped;
    private AVPacket* _packet;
    private ID3D11Texture2D? _own, _staging;
    private ID3D11RenderTargetView? _ownLuma, _ownChroma;
    private PreciseWaiter? _waiter;
    private long _pts;

    public VideoEncoder(GpuDevice gpu, EncoderSpec spec, VideoFormat format, EncoderTuning? tuning = null)
    {
        Ffmpeg.Load();
        _gpu = gpu;
        _tuning = tuning ?? new EncoderTuning();
        Spec = spec;
        Format = format;
        _openedFps = format.Fps;
        try
        {
            Open();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Open()
    {
        var codec = ffmpeg.avcodec_find_encoder_by_name(Spec.Name);
        if (codec == null) throw new NotSupportedException($"FFmpeg has no {Spec.Name}");
        _codec = ffmpeg.avcodec_alloc_context3(codec);
        _codec->width = Format.Width;
        _codec->height = Format.Height;
        _codec->time_base = new AVRational { num = 1, den = Format.Fps };
        _codec->framerate = new AVRational { num = Format.Fps, den = 1 };
        _codec->gop_size = Spec.Path == EncoderPath.Software || Spec.Name.EndsWith("_mf") ? int.MaxValue : -1;
        if (Spec.Path == EncoderPath.QuickSync || Spec.Name.EndsWith("_amf")) _codec->gop_size = short.MaxValue;
        _codec->max_b_frames = 0;
        _codec->refs = Spec.Name.EndsWith("_nvenc") ? 0 : 1;
        _codec->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        _codec->color_range = AVColorRange.AVCOL_RANGE_MPEG;
        _codec->colorspace = AVColorSpace.AVCOL_SPC_BT709;
        _codec->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
        _codec->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
        _codec->chroma_sample_location = AVChromaLocation.AVCHROMA_LOC_LEFT;
        ApplyBitrate(Format.BitrateKbps);

        _frame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
        if (Spec.Path == EncoderPath.Software) OpenSoftwareInput();
        else OpenGpuInput();
        SetOptions();
        Ffmpeg.Check(ffmpeg.avcodec_open2(_codec, codec, null), Spec.Name);
        if (Spec.Name.EndsWith("_nvenc")) NvencRetune.Apply(_codec);
    }

    private void OpenGpuInput()
    {
        _device = WrapDevice(_gpu);
        // NVENC and AMF take single textures, which every driver lets us render to (pool size 0). Quick Sync wants one array.
        var pool = Spec.Path == EncoderPath.QuickSync ? QuickSyncPool : 0;
        RendersIntoPool = TryCreateFrames(pool, BindFlags.RenderTarget);
        if (!RendersIntoPool)
        {
            MediaLog.Info($"{Spec.Label}: encoder textures cannot be render targets, using a GPU copy");
            if (!TryCreateFrames(pool, BindFlags.Decoder) && !TryCreateFrames(pool, BindFlags.ShaderResource))
                throw new NotSupportedException("no textures for the encoder");
            CreateOwnTarget();
        }

        if (Spec.Path == EncoderPath.Direct3D)
        {
            _codec->pix_fmt = AVPixelFormat.AV_PIX_FMT_D3D11;
            _codec->sw_pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
            _codec->hw_frames_ctx = ffmpeg.av_buffer_ref(_frames);
            _codec->hw_device_ctx = ffmpeg.av_buffer_ref(_device);
            return;
        }

        fixed (AVBufferRef** d = &_qsvDevice, qf = &_qsvFrames)
        {
            Ffmpeg.Check(ffmpeg.av_hwdevice_ctx_create_derived(d, AVHWDeviceType.AV_HWDEVICE_TYPE_QSV, _device, 0), "Quick Sync device");
            Ffmpeg.Check(ffmpeg.av_hwframe_ctx_create_derived(qf, AVPixelFormat.AV_PIX_FMT_QSV, _qsvDevice, _frames, 0), "Quick Sync frames");
        }

        _mapped = ffmpeg.av_frame_alloc();
        _codec->pix_fmt = AVPixelFormat.AV_PIX_FMT_QSV;
        _codec->sw_pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
        _codec->hw_frames_ctx = ffmpeg.av_buffer_ref(_qsvFrames);
        _codec->hw_device_ctx = ffmpeg.av_buffer_ref(_qsvDevice);
    }

    private bool TryCreateFrames(int pool, BindFlags bind)
    {
        _frames = ffmpeg.av_hwframe_ctx_alloc(_device);
        var f = (AVHWFramesContext*)_frames->data;
        f->format = AVPixelFormat.AV_PIX_FMT_D3D11;
        f->sw_format = AVPixelFormat.AV_PIX_FMT_NV12;
        f->width = Format.Width;
        f->height = Format.Height;
        f->initial_pool_size = pool;
        ((AvFrames*)f->hwctx)->BindFlags = (uint)bind;
        if (ffmpeg.av_hwframe_ctx_init(_frames) >= 0)
        {
            // Without an array the textures are only created on demand, so ask for one now.
            var test = ffmpeg.av_frame_alloc();
            var r = ffmpeg.av_hwframe_get_buffer(_frames, test, 0);
            ffmpeg.av_frame_free(&test);
            if (r >= 0) return true;
        }

        FreeBuffer(ref _frames);
        return false;
    }

    private void OpenSoftwareInput()
    {
        CreateOwnTarget();
        _staging = _gpu.CreateTexture(Format.Width, Format.Height, Vortice.DXGI.Format.NV12, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        _codec->pix_fmt = Spec.Name == "libx264" ? AVPixelFormat.AV_PIX_FMT_NV12 : AVPixelFormat.AV_PIX_FMT_YUV420P;
        _codec->thread_count = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
        _codec->thread_type = ffmpeg.FF_THREAD_SLICE;
        _frame->format = (int)_codec->pix_fmt;
        _frame->width = Format.Width;
        _frame->height = Format.Height;
        Ffmpeg.Check(ffmpeg.av_frame_get_buffer(_frame, 0), "encoder picture");
    }

    private void CreateOwnTarget()
    {
        _own = _gpu.CreateTexture(Format.Width, Format.Height, Vortice.DXGI.Format.NV12, BindFlags.RenderTarget);
        (_ownLuma, _ownChroma) = CreateViews(_own, -1);
    }

    private (ID3D11RenderTargetView, ID3D11RenderTargetView) CreateViews(ID3D11Texture2D texture, int slice)
    {
        RenderTargetViewDescription Describe(Format format)
        {
            var d = new RenderTargetViewDescription { Format = format };
            if (slice < 0) d.ViewDimension = RenderTargetViewDimension.Texture2D;
            else
            {
                d.ViewDimension = RenderTargetViewDimension.Texture2DArray;
                d.Texture2DArray = new Texture2DArrayRenderTargetView { FirstArraySlice = (uint)slice, ArraySize = 1 };
            }

            return d;
        }

        var luma = _gpu.Device.CreateRenderTargetView(texture, Describe(Vortice.DXGI.Format.R8_UNorm));
        try { return (luma, _gpu.Device.CreateRenderTargetView(texture, Describe(Vortice.DXGI.Format.R8G8_UNorm))); }
        catch { luma.Dispose(); throw; }
    }

    private void SetOptions()
    {
        void Set(string name, string value)
        {
            var r = ffmpeg.av_opt_set(_codec->priv_data, name, value, 0);
            if (r < 0) MediaLog.Debug($"{Spec.Name}: option {name}={value} not taken: {Ffmpeg.Text(r)}");
        }

        if (Spec.Name.EndsWith("_nvenc"))
        {
            // NVENC's fastest preset lets chroma drift on H.264: flat colours come out up to 7/255 off at the automatic
            // bitrate. p2 keeps them within 2/255 and costs no measurable time on the graphics card, so H.264 starts there.
            var preset = Spec.Codec == VideoCodec.H264 ? Math.Max(_tuning.Preset, 2) : _tuning.Preset;
            Set("preset", "p" + preset);
            Set("tune", "ull");
            Set("rc", "cbr");
            Set("zerolatency", "1");
            // FFmpeg calls NVENC's async_depth "delay". Every extra picture in flight adds a frame of end-to-end
            // latency; NVENC finishes a 1440p picture well inside a frame interval, so none is kept back.
            Set("delay", "0");
            Set("forced-idr", "1");
            Set("b_ref_mode", "disabled");
            Set("rc-lookahead", "0");
            Set("multipass", _tuning.Multipass);
            Set(Spec.Codec == VideoCodec.Hevc ? "spatial_aq" : "spatial-aq", _tuning.SpatialAq ? "1" : "0");
            if (Spec.Codec == VideoCodec.H264) Set("profile", "high");
        }
        else if (Spec.Name.EndsWith("_amf"))
        {
            Set("usage", "ultralowlatency");
            Set("quality", "speed");
            Set("rc", "cbr");
            Set("latency", "1");
            Set("forced_idr", "1");
            Set("filler_data", "0");
            Set("preanalysis", "0");
            Set("async_depth", "1");
            Set("header_insertion_mode", Spec.Codec == VideoCodec.Hevc ? "idr" : "none");
            if (Spec.Codec == VideoCodec.H264) Set("header_spacing", "0");
        }
        else if (Spec.Path == EncoderPath.QuickSync)
        {
            Set("preset", "veryfast");
            Set("async_depth", "1");
            Set("low_delay_brc", "1");
            Set("forced_idr", "1");
            Set("look_ahead", "0");
            Set("scenario", "displayremoting");
        }
        else if (Spec.Name.EndsWith("_mf"))
        {
            Set("rate_control", "cbr");
            Set("scenario", "display_remoting");
            Set("hw_encoding", "1");
        }
        else if (Spec.Name == "libx264")
        {
            Set("preset", "superfast");
            Set("tune", "zerolatency");
            Set("forced-idr", "1");
        }
        else
        {
            Set("rc_mode", "bitrate");
            Set("allow_skip_frames", "0");
        }
    }

    /// <summary>A texture to render the next picture into, as two render target views. Call <see cref="Submit"/> afterwards.</summary>
    public (ID3D11RenderTargetView Luma, ID3D11RenderTargetView Chroma) NextTarget()
    {
        if (Spec.Path == EncoderPath.Software) return (_ownLuma!, _ownChroma!);
        ffmpeg.av_frame_unref(_frame);
        Ffmpeg.Check(ffmpeg.av_hwframe_get_buffer(_frames, _frame, 0), "encoder texture");
        if (!RendersIntoPool) return (_ownLuma!, _ownChroma!);
        var key = ((nint)_frame->data[0], (int)(nint)_frame->data[1]);
        if (_views.TryGetValue(key, out var views)) return views;
        System.Runtime.InteropServices.Marshal.AddRef(key.Item1);
        using var texture = new ID3D11Texture2D(key.Item1);
        return _views[key] = CreateViews(texture, key.Item2);
    }

    /// <summary>Encodes the picture rendered into the last target and hands over everything the encoder has ready.</summary>
    public void Submit(bool key, long captureTicks, PacketHandler output)
    {
        if (Spec.Path == EncoderPath.Software) ReadBack();
        else if (!RendersIntoPool)
        {
            using var target = new ID3D11Texture2D((nint)_frame->data[0]);
            System.Runtime.InteropServices.Marshal.AddRef(target.NativePointer);
            _gpu.Context.CopySubresourceRegion(target, (uint)(nint)_frame->data[1], 0, 0, 0, _own!, 0);
        }

        // The colour conversion was only recorded in the deferred command list. The encoder reads the texture through
        // its own API, so the work has to be handed to the graphics driver before it asks for the picture.
        _gpu.Context.Flush();

        var frame = _frame;
        if (Spec.Path == EncoderPath.QuickSync)
        {
            ffmpeg.av_frame_unref(_mapped);
            _mapped->format = (int)AVPixelFormat.AV_PIX_FMT_QSV;
            _mapped->hw_frames_ctx = ffmpeg.av_buffer_ref(_qsvFrames);
            Ffmpeg.Check(ffmpeg.av_hwframe_map(_mapped, _frame, 0), "Quick Sync mapping");
            frame = _mapped;
        }

        frame->pts = _pts;
        frame->pict_type = key ? AVPictureType.AV_PICTURE_TYPE_I : AVPictureType.AV_PICTURE_TYPE_NONE;
        frame->color_range = _codec->color_range;
        frame->colorspace = _codec->colorspace;
        frame->color_primaries = _codec->color_primaries;
        frame->color_trc = _codec->color_trc;
        _captureTicks[_pts & 63] = captureTicks;
        _pts++;

        var r = ffmpeg.avcodec_send_frame(_codec, frame);
        if (r == Ffmpeg.Again) // full: take what is ready, then it must accept
        {
            Drain(output);
            r = ffmpeg.avcodec_send_frame(_codec, frame);
        }

        Ffmpeg.Check(r, Spec.Name + " send");
        if (Drain(output)) return;

        // Hardware encoders other than NVENC (AMF for one) finish a picture asynchronously and hand the packet
        // over only when they are asked again. Ask in short precise steps: a finished picture is picked up at
        // once instead of waiting for the next Submit, and nobody waits longer than one frame interval.
        var until = Clock.Now + Clock.Frequency / Math.Max(1, Format.Fps);
        var waiter = _waiter ??= new PreciseWaiter();
        while (Clock.Now < until)
        {
            waiter.Sleep(Math.Min(until, Clock.Now + Clock.FromMs(0.25)));
            if (Drain(output)) return;
        }
    }

    /// <summary>Hands over every packet the encoder has ready; true when there was at least one.</summary>
    private bool Drain(PacketHandler output)
    {
        var any = false;
        while (true)
        {
            var r = ffmpeg.avcodec_receive_packet(_codec, _packet);
            if (r == Ffmpeg.Again || r == ffmpeg.AVERROR_EOF) return any;
            Ffmpeg.Check(r, Spec.Name + " receive");
            any = true;
            try
            {
                output(new ReadOnlySpan<byte>(_packet->data, _packet->size), (_packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0,
                    _captureTicks[_packet->pts & 63]);
            }
            finally
            {
                ffmpeg.av_packet_unref(_packet);
            }
        }
    }

    private void ReadBack()
    {
        _gpu.Context.CopyResource(_staging!, _own!);
        Ffmpeg.Check(ffmpeg.av_frame_make_writable(_frame), "encoder picture");
        var map = _gpu.Context.Map(_staging!, 0, MapMode.Read);
        try
        {
            int w = Format.Width, h = Format.Height;
            var y = (byte*)map.DataPointer;
            var uv = y + map.RowPitch * h;
            for (var i = 0; i < h; i++)
                Buffer.MemoryCopy(y + i * map.RowPitch, _frame->data[0] + i * _frame->linesize[0], w, w);
            for (var i = 0; i < h / 2; i++)
            {
                var from = uv + i * map.RowPitch;
                if (_codec->pix_fmt == AVPixelFormat.AV_PIX_FMT_NV12)
                {
                    Buffer.MemoryCopy(from, _frame->data[1] + i * _frame->linesize[1], w, w);
                    continue;
                }

                byte* u = _frame->data[1] + i * _frame->linesize[1], v = _frame->data[2] + i * _frame->linesize[2];
                for (var x = 0; x < w / 2; x++)
                {
                    u[x] = from[2 * x];
                    v[x] = from[2 * x + 1];
                }
            }
        }
        finally
        {
            _gpu.Context.Unmap(_staging!, 0);
        }
    }

    /// <summary>True when the running encoder took the new values; false means it has to be opened again.</summary>
    public bool TryRetune(int fps, int kbps)
    {
        if (!Spec.LiveBitrate) return false;
        // The encoder budgets bits per picture from the rate it was opened with, so a changed rate is folded in here.
        ApplyBitrate((int)Math.Clamp((long)kbps * _openedFps / Math.Max(1, fps), 100, 800_000));
        Format = Format with { Fps = fps, BitrateKbps = kbps };
        return true;
    }

    private void ApplyBitrate(int kbps)
    {
        _codec->bit_rate = kbps * 1000L;
        _codec->rc_max_rate = _codec->bit_rate;
        if (!Spec.Name.EndsWith("_nvenc")) _codec->rc_min_rate = _codec->bit_rate;
        _codec->rc_buffer_size = (int)Math.Min(int.MaxValue, _codec->bit_rate / _openedFps * _tuning.VbvFrames);
    }

    /// <summary>An FFmpeg device context on top of our device; FFmpeg takes its own reference.</summary>
    public static AVBufferRef* WrapDevice(GpuDevice gpu)
    {
        var device = ffmpeg.av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
        if (device == null) throw new OutOfMemoryException();
        var d3d = (AvDevice*)((AVHWDeviceContext*)device->data)->hwctx;
        System.Runtime.InteropServices.Marshal.AddRef(gpu.Device.NativePointer);
        d3d->device = (FFmpeg.AutoGen.ID3D11Device*)gpu.Device.NativePointer;
        var r = ffmpeg.av_hwdevice_ctx_init(device);
        if (r < 0)
        {
            ffmpeg.av_buffer_unref(&device);
            Ffmpeg.Check(r, "D3D11 device for FFmpeg");
        }

        return device;
    }

    /// <summary>Lets the encoder end its work before it is taken away; pictures still inside hold on to our textures.</summary>
    private void Finish()
    {
        if (_codec == null || _packet == null || ffmpeg.avcodec_is_open(_codec) == 0 || _pts == 0 || _gpu.Removed) return;
        if (ffmpeg.avcodec_send_frame(_codec, null) < 0) return;
        var until = Clock.Now + Clock.FromMs(250);
        while (Clock.Now < until)
        {
            var r = ffmpeg.avcodec_receive_packet(_codec, _packet);
            if (r == Ffmpeg.Again) { Thread.Sleep(1); continue; }
            if (r < 0) return; // end of stream, or an error that no longer matters
            ffmpeg.av_packet_unref(_packet);
        }
    }

    private static void FreeBuffer(ref AVBufferRef* buffer)
    {
        fixed (AVBufferRef** p = &buffer) ffmpeg.av_buffer_unref(p);
    }

    public string? Option(string name)
    {
        byte* value;
        if (ffmpeg.av_opt_get(_codec->priv_data, name, 0, &value) < 0) return null;
        var s = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)value);
        ffmpeg.av_free(value);
        return s;
    }

    public void Dispose()
    {
        Finish();
        _waiter?.Dispose();
        fixed (AVPacket** p = &_packet) ffmpeg.av_packet_free(p);
        fixed (AVFrame** p = &_mapped) ffmpeg.av_frame_free(p);
        fixed (AVFrame** p = &_frame) ffmpeg.av_frame_free(p);
        fixed (AVCodecContext** p = &_codec) ffmpeg.avcodec_free_context(p);
        foreach (var (luma, chroma) in _views.Values)
        {
            luma.Dispose();
            chroma.Dispose();
        }

        _views.Clear();
        _ownLuma?.Dispose();
        _ownChroma?.Dispose();
        _own?.Dispose();
        _staging?.Dispose();
        FreeBuffer(ref _qsvFrames);
        FreeBuffer(ref _qsvDevice);
        FreeBuffer(ref _frames);
        FreeBuffer(ref _device);
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Spec.Label} {Format.Width}x{Format.Height}@{Format.Fps} {Format.BitrateKbps} kbps");
}
