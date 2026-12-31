using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace Lumio.Media;

/// <summary>
/// Lets NVENC change its bitrate without a key frame. FFmpeg sets "reset the encoder" and "force an IDR picture" with every change
/// of the rate, although NVENC needs neither. Such a picture is about ten times as large as others and comes at the worst moment:
/// when the rate control has just found out that the network carries less.
///
/// FFmpeg keeps the table of driver functions in the private data of the encoder. The entry for the reconfiguration is replaced
/// there by a function that takes the two flags back and calls the driver. This is done only when the whole table is found
/// exactly as the driver hands it out, and the flags are touched only when they stand where they are expected. In every other case
/// everything stays as it was, and a change of the rate costs a key frame.
/// </summary>
internal static unsafe class NvencRetune
{
    private const int Functions = 33, ReconfigureIndex = 32; // NV_ENCODE_API_FUNCTION_LIST up to nvEncReconfigureEncoder
    private const int FlagsAt = 1808;                         // NV_ENC_RECONFIGURE_PARAMS: version, reserved, NV_ENC_INITIALIZE_PARAMS (1800 bytes)
    private const uint ResetAndIdr = 3;

    private static readonly object Gate = new();
    private static bool _asked;
    private static nint[]? _table;
    private static delegate* unmanaged<void*, byte*, int> _driver;
    private static int _quiet, _odd;

    /// <summary>Changes of the rate that went without a key frame, and those whose data looked different. For the bench.</summary>
    public static (int Quiet, int Odd) Counts => (Volatile.Read(ref _quiet), Volatile.Read(ref _odd));

    /// <summary>Call after the encoder was opened. True when its rate can now be changed without a key frame.</summary>
    public static bool Apply(AVCodecContext* codec)
    {
        if (codec == null || codec->priv_data == null || Table() is not { } table) return false;
        var data = (nint*)codec->priv_data;
        // The table stands near the start of data that is larger than the table itself.
        for (var at = 0; at < 64; at++)
        {
            var same = true;
            for (var i = 0; i < Functions && same; i++) same = data[at + i] == table[i];
            if (!same) continue;
            data[at + ReconfigureIndex] = (nint)(delegate* unmanaged<void*, byte*, int>)&Reconfigure;
            return true;
        }

        MediaLog.Info("NVENC: the function table was not found, changes of the bitrate cost a key frame");
        return false;
    }

    [UnmanagedCallersOnly]
    private static int Reconfigure(void* encoder, byte* parameters)
    {
        var flags = (uint*)(parameters + FlagsAt);
        if ((*flags & ResetAndIdr) == ResetAndIdr && *flags == ResetAndIdr)
        {
            *flags = 0;
            Interlocked.Increment(ref _quiet);
        }
        else Interlocked.Increment(ref _odd);
        return _driver(encoder, parameters);
    }

    private static nint[]? Table()
    {
        lock (Gate)
        {
            if (_asked) return _table;
            _asked = true;
            try
            {
                if (!NativeLibrary.TryLoad("nvEncodeAPI64.dll", out var library)) return null;
                if (!NativeLibrary.TryGetExport(library, "NvEncodeAPIGetMaxSupportedVersion", out var version) ||
                    !NativeLibrary.TryGetExport(library, "NvEncodeAPICreateInstance", out var create)) return null;
                uint most;
                if (((delegate* unmanaged<uint*, int>)version)(&most) != 0) return null;
                var list = stackalloc byte[8192];
                new Span<byte>(list, 8192).Clear();
                // NVENCAPI_STRUCT_VERSION(2) for the newest interface of this driver, given as major << 4 | minor
                *(uint*)list = (most >> 4) | (most & 0xF) << 24 | 2u << 16 | 0x7u << 28;
                if (((delegate* unmanaged<byte*, int>)create)(list) != 0) return null;
                var table = new nint[Functions];
                for (var i = 0; i < Functions; i++) if ((table[i] = ((nint*)(list + 8))[i]) == 0) return null;
                _driver = (delegate* unmanaged<void*, byte*, int>)table[ReconfigureIndex];
                return _table = table;
            }
            catch (Exception e)
            {
                MediaLog.Debug("NVENC table: " + e.Message);
                return null;
            }
        }
    }
}
