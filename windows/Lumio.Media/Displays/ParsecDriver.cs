using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Lumio.Media;

/// <summary>The Parsec virtual display driver, driven by its control codes. Displays vanish when the heartbeat stops.</summary>
internal sealed unsafe class ParsecDriver : IDisposable
{
    private const uint IoAdd = 0x22e004, IoRemove = 0x22a008, IoUpdate = 0x22a00c;
    private static readonly Guid Interface = new("00b41627-04c4-429e-a26e-0265cf50c8fa");

    private readonly SafeFileHandle _device;
    private readonly ManualResetEvent _stop = new(false);
    private readonly Thread _heartbeat;
    private readonly int _index;

    private ParsecDriver(SafeFileHandle device)
    {
        _device = device;
        _index = (int)Control(IoAdd, default);
        Control(IoUpdate, default);
        _heartbeat = new Thread(() =>
        {
            var failed = false;
            while (!_stop.WaitOne(80))
            {
                try { Control(IoUpdate, default); failed = false; }
                catch (Win32Exception ex)
                {
                    if (!failed) MediaLog.Warn("Virtual display heartbeat", ex);
                    failed = true;
                }
            }
        }) { IsBackground = true, Name = "Lumio display heartbeat", Priority = ThreadPriority.AboveNormal };
        _heartbeat.Start();
    }

    public static bool Installed
    {
        get
        {
            using var device = Open();
            return device != null;
        }
    }

    /// <summary>Adds one display that lives until this object is disposed.</summary>
    public static ParsecDriver Add()
    {
        var device = Open() ?? throw new InvalidOperationException("Parsec 虚拟显示驱动没有响应");
        try { return new ParsecDriver(device); }
        catch { device.Dispose(); throw; }
    }

    private static SafeFileHandle? Open()
    {
        var id = Interface;
        var set = SetupDiGetClassDevsW(&id, null, 0, 0x12 /* present, interface */);
        if (set == -1) return null;
        try
        {
            var data = new InterfaceData { Size = (uint)sizeof(InterfaceData) };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, 0, &id, i, &data); i++)
            {
                uint needed = 0;
                SetupDiGetDeviceInterfaceDetailW(set, &data, null, 0, &needed, 0);
                if (needed < 8) continue;
                var detail = new byte[needed];
                string path;
                fixed (byte* p = detail)
                {
                    *(uint*)p = 8; // size of the fixed part on 64 bit
                    if (!SetupDiGetDeviceInterfaceDetailW(set, &data, p, needed, null, 0)) continue;
                    path = new string((char*)(p + 4));
                }

                var handle = CreateFileW(path, 0xC0000000, 3, 0, 3, 0x40000000 /* overlapped */, 0);
                if (!handle.IsInvalid) return handle;
                handle.Dispose();
            }

            return null;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    private uint Control(uint code, ReadOnlySpan<byte> input)
    {
        var data = stackalloc byte[32];
        new Span<byte>(data, 32).Clear();
        input.CopyTo(new Span<byte>(data, 32));
        uint result = 0;
        using var done = new ManualResetEvent(false);
        NativeOverlapped overlapped = default;
        overlapped.EventHandle = done.SafeWaitHandle.DangerousGetHandle();
        if (!DeviceIoControl(_device, code, data, 32, &result, 4, null, &overlapped) && Marshal.GetLastWin32Error() != 997)
            throw new Win32Exception();
        if (!GetOverlappedResultEx(_device, &overlapped, out _, 5000, false))
        {
            var error = Marshal.GetLastWin32Error();
            // The driver still owns our buffers after a timeout: take the request back before they go out of scope.
            CancelIoEx(_device, &overlapped);
            GetOverlappedResultEx(_device, &overlapped, out _, uint.MaxValue, false);
            throw new Win32Exception(error);
        }

        return result;
    }

    public void Dispose()
    {
        try { Control(IoRemove, [(byte)(_index >> 8), (byte)_index]); }
        catch (Win32Exception ex) { MediaLog.Warn("Removing the virtual display", ex); }

        _stop.Set();
        _heartbeat.Join();
        _device.Dispose();
        _stop.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct InterfaceData { public uint Size; public Guid Class; public uint Flags; public nuint Reserved; }
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint SetupDiGetClassDevsW(Guid* id, string? enumerator, nint window, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiEnumDeviceInterfaces(nint set, nint device, Guid* id, uint index, InterfaceData* data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(nint set, InterfaceData* data, byte* detail, uint size, uint* needed, nint device);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, void* input, uint inputSize, void* output, uint outputSize, uint* returned, NativeOverlapped* overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResultEx(SafeFileHandle file, NativeOverlapped* overlapped, out uint transferred, uint ms, bool alertable);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CancelIoEx(SafeFileHandle file, NativeOverlapped* overlapped);
}
