using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Lumio.Core;

namespace Lumio.Media;

/// <summary>Loads libavformat on the first recording and brings our own file streams to FFmpeg's IO callbacks.</summary>
internal static unsafe class RecorderNative
{
    private const int IoBufferSize = 32768;
    private const int SeekSize = 0x10000;

    private static readonly object Gate = new();
    internal static readonly avio_alloc_context_read_packet ReadThunk = Read;
    internal static readonly avio_alloc_context_write_packet WriteThunk = Write;
    internal static readonly avio_alloc_context_seek SeekThunk = Seek;
    private static bool _ready;

    public static void Load()
    {
        if (Volatile.Read(ref _ready)) return;
        lock (Gate)
        {
            if (_ready) return;
            Ffmpeg.Load();
            var folder = new[]
            {
                Environment.GetEnvironmentVariable("LUMIO_FFMPEG"),
                Path.Combine(AppContext.BaseDirectory, "ffmpeg"),
                AppContext.BaseDirectory
            }.FirstOrDefault(f => !string.IsNullOrEmpty(f) && File.Exists(Path.Combine(f, "avformat-62.dll")))
                ?? throw new DllNotFoundException("缺少 FFmpeg 组件（ffmpeg\\avformat-62.dll）");
            NativeLibrary.Load(Path.Combine(folder, "avformat-62.dll"));
            ffmpeg.RootPath = folder;
            DynamicallyLoadedBindings.Initialize();
            Volatile.Write(ref _ready, true);
        }
    }

    public static int Tag(char a, char b, char c, char d) => a | (b << 8) | (c << 16) | (d << 24);

    private static RecorderIo? Resolve(void* opaque)
    {
        if (opaque == null) return null;
        return GCHandle.FromIntPtr((IntPtr)opaque).Target as RecorderIo;
    }

    private static int Read(void* opaque, byte* buf, int size)
    {
        var io = Resolve(opaque);
        if (io == null) return -5;
        try
        {
            return io.ReadFromStream(new Span<byte>(buf, size));
        }
        catch (Exception ex)
        {
            io.RecordError(ex);
            return -5;
        }
    }

    private static int Write(void* opaque, byte* buf, int size)
    {
        var io = Resolve(opaque);
        if (io == null) return -5;
        try
        {
            io.WriteToStream(new ReadOnlySpan<byte>(buf, size));
            return size;
        }
        catch (Exception ex)
        {
            io.RecordError(ex);
            return -5;
        }
    }

    private static long Seek(void* opaque, long offset, int whence)
    {
        var io = Resolve(opaque);
        if (io == null) return -22;
        try
        {
            if ((whence & SeekSize) != 0) return io.Length;
            var mode = whence & 0xFFFF; // AVSEEK_FORCE is only a hint and is ignored by this stream
            if (mode == 0) io.Position = offset;
            else if (mode == 1) io.Position = io.Position + offset;
            else if (mode == 2) io.Position = io.Length + offset;
            else return -22;
            return io.Position;
        }
        catch (Exception ex)
        {
            io.RecordError(ex);
            return -5;
        }
    }
}

/// <summary>Wraps a Stream as an FFmpeg AVIOContext. FFmpeg never opens a path itself, so long Chinese paths work.</summary>
internal sealed unsafe class RecorderIo : IDisposable
{
    private readonly Stream _stream;
    private readonly bool _read;
    private readonly bool _write;
    private readonly bool _seek;
    private GCHandle _self;
    private AVIOContext* _context;
    private bool _disposed;
    private long _written;

    public string? Error { get; private set; }
    public Exception? Failure { get; private set; }

    public RecorderIo(Stream stream, bool read, bool write, bool seek)
    {
        _stream = stream;
        _read = read;
        _write = write;
        _seek = seek;
    }

    public long BytesWritten => Interlocked.Read(ref _written);

    public long Position
    {
        get => _stream.Position;
        set => _stream.Position = value;
    }

    public long Length => _stream.Length;

    public void RecordError(Exception ex)
    {
        Failure ??= ex;
        Error ??= ex.GetType().Name + ": " + ex.Message;
    }

    public int ReadFromStream(Span<byte> buffer)
    {
        var n = _stream.Read(buffer);
        return n == 0 ? ffmpeg.AVERROR_EOF : n;
    }

    public void WriteToStream(ReadOnlySpan<byte> data)
    {
        _stream.Write(data);
        Interlocked.Add(ref _written, data.Length);
    }

    public AVIOContext* Attach()
    {
        RecorderNative.Load();
        _self = GCHandle.Alloc(this);
        var buffer = (byte*)ffmpeg.av_malloc(32768);
        if (buffer == null)
        {
            _self.Free();
            throw new OutOfMemoryException("av_malloc");
        }

        avio_alloc_context_read_packet_func read = _read ? RecorderNative.ReadThunk : null;
        avio_alloc_context_write_packet_func write = _write ? RecorderNative.WriteThunk : null;
        avio_alloc_context_seek_func seek = _seek ? RecorderNative.SeekThunk : null;
        var context = ffmpeg.avio_alloc_context(buffer, 32768, _write ? 1 : 0, GCHandle.ToIntPtr(_self).ToPointer(), read, write, seek);
        if (context == null)
        {
            ffmpeg.av_free(buffer);
            _self.Free();
            throw new FfmpegException(ffmpeg.AVERROR(ffmpeg.ENOMEM), "avio_alloc_context");
        }

        _context = context;
        return context;
    }

    public void FlushToDisk()
    {
        if (!_write) return;
        if (_stream is FileStream fs) fs.Flush(flushToDisk: true);
        else _stream.Flush();
    }

    public void Release()
    {
        if (_context == null) return;
        var context = _context;
        _context = null;
        var buffer = context->buffer;
        ffmpeg.avio_context_free(&context);
        if (buffer != null) ffmpeg.av_free(buffer);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Release();
        if (_self.IsAllocated) _self.Free();
        _stream.Dispose();
    }
}
