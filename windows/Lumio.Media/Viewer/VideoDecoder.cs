using System.Numerics;
using FFmpeg.AutoGen;
using Lumio.Core;
using Vortice.Direct3D11;
using Vortice.DXGI;
using AvFrames = FFmpeg.AutoGen.AVD3D11VAFramesContext;
using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;
using ID3D11VideoDevice = Vortice.Direct3D11.ID3D11VideoDevice;

namespace Lumio.Media;

/// <summary>FFmpeg decoder that hands out pictures as RGB textures on our device, hardware first.</summary>
internal sealed unsafe class VideoDecoder : IDisposable
{
    private readonly GpuDevice _gpu;
    private readonly AVCodecContext_get_format _chooseFormat;
    private readonly Dictionary<(nint Texture, int Slice), (ID3D11ShaderResourceView Luma, ID3D11ShaderResourceView Chroma)> _views = [];
    private readonly ID3D11Texture2D?[] _planes = new ID3D11Texture2D?[3];
    private readonly ID3D11ShaderResourceView?[] _planeViews = new ID3D11ShaderResourceView?[3];
    private AVCodecContext* _codec;
    private AVBufferRef* _device;
    private AVFrame* _frame, _picture;
    private AVPacket* _packet;
    private ID3D11Texture2D? _copy;
    private bool _sampleDirectly = true;
    private nint _viewsFor;

    public VideoCodec Codec { get; }
    public bool Hardware { get; private set; }
    public string Name { get; private set; }

    public VideoDecoder(GpuDevice gpu, VideoCodec codec, bool hardware = true)
    {
        Ffmpeg.Load();
        (_gpu, Codec) = (gpu, codec);
        _chooseFormat = ChooseFormat;
        Name = "";
        try { Open(hardware && DecoderCatalog.HardwareCodecs(gpu).Contains(codec)); }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Open(bool hardware)
    {
        var names = Codec switch
        {
            VideoCodec.H264 => new[] { "h264" },
            VideoCodec.Hevc => ["hevc"],
            _ => hardware ? ["av1"] : ["libdav1d", "libaom-av1"]
        };
        AVCodec* codec = null;
        foreach (var n in names)
        {
            codec = ffmpeg.avcodec_find_decoder_by_name(n);
            if (codec != null) break;
        }

        if (codec == null) throw new NotSupportedException($"没有 {VideoSource.CodecName(Codec)} 解码器");
        _codec = ffmpeg.avcodec_alloc_context3(codec);
        _codec->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        _codec->flags2 |= ffmpeg.AV_CODEC_FLAG2_FAST;
        _codec->has_b_frames = 0;
        // Damaged pictures must be reported, not patched over: the session then asks for a key frame.
        _codec->err_recognition = ffmpeg.AV_EF_EXPLODE;
        if (hardware)
        {
            _device = VideoEncoder.WrapDevice(_gpu);
            _codec->hw_device_ctx = ffmpeg.av_buffer_ref(_device);
            _codec->get_format = _chooseFormat;
            _codec->thread_count = 1;
        }
        else
        {
            _codec->thread_type = ffmpeg.FF_THREAD_SLICE;
            _codec->thread_count = Math.Clamp(Environment.ProcessorCount - 2, 1, 12);
            if (Codec == VideoCodec.Av1)
            {
                ffmpeg.av_opt_set(_codec->priv_data, "max_frame_delay", "1", 0);
                ffmpeg.av_opt_set(_codec->priv_data, "filmgrain", "0", 0);
            }
        }

        Hardware = hardware;
        Name = (hardware ? "D3D11VA " : "CPU ") + VideoSource.CodecName(Codec);
        Ffmpeg.Check(ffmpeg.avcodec_open2(_codec, codec, null), Name);
        _frame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
    }

    private AVPixelFormat ChooseFormat(AVCodecContext* context, AVPixelFormat* offered)
    {
        for (var p = offered; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
        {
            if (*p != AVPixelFormat.AV_PIX_FMT_D3D11) continue;
            // Ask for textures that can also be sampled; where a driver refuses, decode and copy on the GPU.
            foreach (var direct in new[] { true, false })
            {
                AVBufferRef* frames = null;
                var r = ffmpeg.avcodec_get_hw_frames_parameters(context, _device, AVPixelFormat.AV_PIX_FMT_D3D11, &frames);
                if (r < 0)
                {
                    MediaLog.Warn($"Hardware decoding is not possible for this stream: {Ffmpeg.Text(r)}");
                    break;
                }

                var f = (AVHWFramesContext*)frames->data;
                // Two more than FFmpeg asks for: a picture that is being shown while the next one decodes.
                f->initial_pool_size += 4;
                if (direct) ((AvFrames*)f->hwctx)->BindFlags |= (uint)BindFlags.ShaderResource;
                r = ffmpeg.av_hwframe_ctx_init(frames);
                if (r >= 0)
                {
                    ffmpeg.av_buffer_unref(&context->hw_frames_ctx);
                    context->hw_frames_ctx = frames;
                    _sampleDirectly = direct;
                    return AVPixelFormat.AV_PIX_FMT_D3D11;
                }

                ffmpeg.av_buffer_unref(&frames);
            }
        }

        Hardware = false;
        Name = "CPU " + VideoSource.CodecName(Codec);
        for (var p = offered; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
            if ((ffmpeg.av_pix_fmt_desc_get(*p)->flags & (ulong)ffmpeg.AV_PIX_FMT_FLAG_HWACCEL) == 0) return *p;
        return AVPixelFormat.AV_PIX_FMT_NONE;
    }

    /// <summary>Hands one complete packet to the decoder. The work of decoding happens here.</summary>
    public void Submit(ReadOnlySpan<byte> data, bool key)
    {
        fixed (byte* p = data)
        {
            // Without a buffer reference FFmpeg makes its own padded copy.
            _packet->data = p;
            _packet->size = data.Length;
            _packet->flags = key ? ffmpeg.AV_PKT_FLAG_KEY : 0;
            var r = ffmpeg.avcodec_send_packet(_codec, _packet);
            _packet->data = null;
            _packet->size = 0;
            Ffmpeg.Check(r, "decode");
        }
    }

    /// <summary>Picks up the picture that belongs to the packet given last; the newest picture wins.</summary>
    /// <returns>True when a new picture is ready for <see cref="Draw(ID3D11RenderTargetView)"/>.</returns>
    public bool PickUp()
    {
        var any = false;
        while (true)
        {
            // The newest picture wins when there are several.
            var r = ffmpeg.avcodec_receive_frame(_codec, _frame);
            if (r == Ffmpeg.Again || r == ffmpeg.AVERROR_EOF) return any;
            Ffmpeg.Check(r, "decode");
            if (_frame->decode_error_flags != 0) throw new FfmpegException(ffmpeg.AVERROR_INVALIDDATA, "decode");
            any = true;
            Keep();
        }
    }

    /// <summary>Feeds one complete frame. Throws <see cref="FfmpegException"/> when it cannot be decoded.</summary>
    /// <returns>True when a picture is ready for <see cref="Draw"/>.</returns>
    public bool Decode(ReadOnlySpan<byte> data, bool key)
    {
        Submit(data, key);
        return PickUp();
    }

    private void Keep()
    {
        if (_picture == null) _picture = ffmpeg.av_frame_alloc();
        ffmpeg.av_frame_unref(_picture);
        ffmpeg.av_frame_move_ref(_picture, _frame);
    }

    /// <summary>Visible size of the decoded picture.</summary>
    public (int Width, int Height) Size => (_picture->width, _picture->height);

    /// <summary>A frame object of the decoder's own, to move a picture into so decoding can go on.</summary>
    public static nint AllocatePicture() => (nint)ffmpeg.av_frame_alloc();
    public static void FreePicture(nint picture) { var p = (AVFrame*)picture; ffmpeg.av_frame_free(&p); }

    /// <summary>Moves the picked-up picture into a frame of the caller's and leaves the decoder free for the next one.</summary>
    public void MovePicture(nint destination) => ffmpeg.av_frame_move_ref((AVFrame*)destination, _picture);
    public static (int Width, int Height) SizeOf(nint picture) { var p = (AVFrame*)picture; return (p->width, p->height); }

    /// <summary>Converts the decoded picture into an RGB target of the same size and releases it.</summary>
    public void Draw(ID3D11RenderTargetView target)
    {
        DrawFrame(_picture, target);
        ffmpeg.av_frame_unref(_picture);
    }

    /// <summary>Converts a picture moved out with <see cref="MovePicture"/> into an RGB target of the same size.</summary>
    public void Draw(nint picture, ID3D11RenderTargetView target) => DrawFrame((AVFrame*)picture, target);

    private void DrawFrame(AVFrame* f, ID3D11RenderTargetView target)
    {
        int width = f->width, height = f->height;
        ID3D11ShaderResourceView luma, chroma;
        ID3D11ShaderResourceView? third = null;
        float sampleScale = 1, chromaWidth, chromaHeight;
        if (f->format == (int)AVPixelFormat.AV_PIX_FMT_D3D11)
        {
            using var probe = Borrow((nint)f->data[0]);
            var d = probe.Description;
            if (_viewsFor != (nint)f->data[0] && _views.Count > 0) ClearViews(); // a new texture pool
            _viewsFor = (nint)f->data[0];
            if (d.Format == Format.P010) sampleScale = 65535f / 65472f;
            (chromaWidth, chromaHeight) = (d.Width / 2f, d.Height / 2f);
            (luma, chroma) = Views(probe, (int)(nint)f->data[1], d);
        }
        else
        {
            var planes = Upload(f);
            sampleScale = planes.Scale;
            (luma, chroma, third) = (_planeViews[0]!, _planeViews[1]!, _planeViews[2]);
            (chromaWidth, chromaHeight) = ((width + 1) / 2, (height + 1) / 2);
        }

        var (kr, kb) = f->colorspace switch
        {
            AVColorSpace.AVCOL_SPC_SMPTE170M or AVColorSpace.AVCOL_SPC_BT470BG or AVColorSpace.AVCOL_SPC_FCC => (0.299f, 0.114f),
            AVColorSpace.AVCOL_SPC_BT2020_NCL or AVColorSpace.AVCOL_SPC_BT2020_CL => (0.2627f, 0.0593f),
            _ => (0.2126f, 0.0722f)
        };
        var full = f->color_range == AVColorRange.AVCOL_RANGE_JPEG;
        var kg = 1 - kr - kb;
        var passes = _gpu.Passes;
        using (_gpu.Exclusive())
        {
            passes.Begin();
            passes.Run(passes.Yuv, target, new PassConstants
            {
                A = new Vector4(width, height, third != null ? 1 : 0, sampleScale),
                B = new Vector4(full ? 0 : 16f / 255, full ? 1 : 255f / 219, full ? 1 : 255f / 224, 0),
                C = new Vector4(2 * (1 - kr), -2 * kb * (1 - kb) / kg, -2 * kr * (1 - kr) / kg, 2 * (1 - kb)),
                D = new Vector4(chromaWidth, chromaHeight, 0, 0)
            }, 0, 0, width, height, luma, chroma, third);
            passes.End();
        }
    }

    private static ID3D11Texture2D Borrow(nint texture)
    {
        System.Runtime.InteropServices.Marshal.AddRef(texture);
        return new ID3D11Texture2D(texture);
    }

    private (ID3D11ShaderResourceView, ID3D11ShaderResourceView) Views(ID3D11Texture2D texture, int slice, in Texture2DDescription d)
    {
        var source = texture;
        if (!_sampleDirectly)
        {
            if (_copy == null || _copy.Description.Width != d.Width || _copy.Description.Height != d.Height || _copy.Description.Format != d.Format)
            {
                ClearViews();
                _copy?.Dispose();
                _copy = _gpu.CreateTexture((int)d.Width, (int)d.Height, d.Format, BindFlags.ShaderResource);
            }

            _gpu.Context.CopySubresourceRegion(_copy, 0, 0, 0, 0, texture, (uint)slice);
            source = _copy;
            slice = -1;
        }

        var key = (source.NativePointer, slice);
        if (_views.TryGetValue(key, out var views)) return views;
        var deep = d.Format == Format.P010;
        ShaderResourceViewDescription Describe(Format format)
        {
            var v = new ShaderResourceViewDescription { Format = format };
            if (slice < 0)
            {
                v.ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.Texture2D;
                v.Texture2D = new Texture2DShaderResourceView { MipLevels = 1 };
            }
            else
            {
                v.ViewDimension = Vortice.Direct3D.ShaderResourceViewDimension.Texture2DArray;
                v.Texture2DArray = new Texture2DArrayShaderResourceView { MipLevels = 1, FirstArraySlice = (uint)slice, ArraySize = 1 };
            }

            return v;
        }

        views = (_gpu.Device.CreateShaderResourceView(source, Describe(deep ? Format.R16_UNorm : Format.R8_UNorm)),
            _gpu.Device.CreateShaderResourceView(source, Describe(deep ? Format.R16G16_UNorm : Format.R8G8_UNorm)));
        return _views[key] = views;
    }

    /// <summary>Uploads a picture from system memory: NV12 or 4:2:0 planes, 8 or 10 bit.</summary>
    private (float Scale, int Count) Upload(AVFrame* f)
    {
        var format = (AVPixelFormat)f->format;
        var (count, deep) = format switch
        {
            AVPixelFormat.AV_PIX_FMT_YUV420P or AVPixelFormat.AV_PIX_FMT_YUVJ420P => (3, false),
            AVPixelFormat.AV_PIX_FMT_NV12 => (2, false),
            AVPixelFormat.AV_PIX_FMT_YUV420P10LE => (3, true),
            _ => throw new NotSupportedException($"不支持的画面格式 {ffmpeg.av_get_pix_fmt_name(format)}")
        };
        for (var i = 0; i < 3; i++)
        {
            if (i >= count)
            {
                _planeViews[i]?.Dispose();
                _planeViews[i] = null;
                _planes[i]?.Dispose();
                _planes[i] = null;
                continue;
            }

            var w = i == 0 ? f->width : (f->width + 1) / 2;
            var h = i == 0 ? f->height : (f->height + 1) / 2;
            var texel = count == 2 && i == 1 ? Format.R8G8_UNorm : deep ? Format.R16_UNorm : Format.R8_UNorm;
            var plane = _planes[i];
            if (plane == null || plane.Description.Width != w || plane.Description.Height != h || plane.Description.Format != texel)
            {
                _planeViews[i]?.Dispose();
                plane?.Dispose();
                _planes[i] = plane = _gpu.CreateTexture(w, h, texel, BindFlags.ShaderResource);
                _planeViews[i] = _gpu.Device.CreateShaderResourceView(plane);
            }

            _gpu.Context.UpdateSubresource(plane, 0, null, (nint)f->data[(uint)i], (uint)f->linesize[(uint)i], 0);
        }

        return (deep ? 65535f / 1023f : 1, count);
    }

    /// <summary>Forgets references after a loss, so that the next key frame starts clean.</summary>
    public void Flush() => ffmpeg.avcodec_flush_buffers(_codec);

    private void ClearViews()
    {
        foreach (var (luma, chroma) in _views.Values)
        {
            luma.Dispose();
            chroma.Dispose();
        }

        _views.Clear();
    }

    public void Dispose()
    {
        ClearViews();
        for (var i = 0; i < 3; i++)
        {
            _planeViews[i]?.Dispose();
            _planes[i]?.Dispose();
        }

        _copy?.Dispose();
        fixed (AVFrame** p = &_picture) ffmpeg.av_frame_free(p);
        fixed (AVFrame** p = &_frame) ffmpeg.av_frame_free(p);
        fixed (AVPacket** p = &_packet) ffmpeg.av_packet_free(p);
        fixed (AVCodecContext** p = &_codec) ffmpeg.avcodec_free_context(p);
        fixed (AVBufferRef** p = &_device) ffmpeg.av_buffer_unref(p);
        GC.KeepAlive(_chooseFormat);
    }
}

/// <summary>What this computer can decode.</summary>
internal static class DecoderCatalog
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, HashSet<VideoCodec>> Known = new();

    // Decoder profile GUIDs from dxva.h.
    private static readonly Guid H264 = new("1b81be68-a0c7-11d3-b984-00c04f2e73c5");
    private static readonly Guid HevcMain = new("5b11d51b-2f4c-4452-bcc3-09f2a1160cc0");
    private static readonly Guid Av1Main = new("b8be4ccb-cf53-46ba-8d59-d6b8a6da5d2a");

    public static HashSet<VideoCodec> HardwareCodecs(GpuDevice gpu) => Known.GetOrAdd(gpu.AdapterLuid, _ =>
    {
        var found = new HashSet<VideoCodec>();
        using var video = gpu.Device.QueryInterfaceOrNull<ID3D11VideoDevice>();
        if (video == null) return found;
        for (uint i = 0; i < video.VideoDecoderProfileCount; i++)
        {
            var profile = video.GetVideoDecoderProfile(i);
            VideoCodec? codec = profile == H264 ? VideoCodec.H264 : profile == HevcMain ? VideoCodec.Hevc : profile == Av1Main ? VideoCodec.Av1 : null;
            if (codec is { } c && video.CheckVideoDecoderFormat(profile, Format.NV12)) found.Add(c);
        }

        return found;
    });
}
