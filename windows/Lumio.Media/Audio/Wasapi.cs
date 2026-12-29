using System.Runtime.InteropServices;

namespace Lumio.Media;

/// <summary>The part of Core Audio that Lumio needs.</summary>
internal static class Wasapi
{
    public const int DeviceInvalidated = unchecked((int)0x88890004);
    public const uint Loopback = 0x20000, EventCallback = 0x40000, NoPersist = 0x80000, AutoConvert = 0x80000000, BetterQuality = 0x08000000;
    public const uint BufferSilent = 2, BufferDiscontinuity = 1, BufferTimestampError = 4;

    public static IMMDeviceEnumerator CreateEnumerator() => (IMMDeviceEnumerator)new MMDeviceEnumerator();

    /// <summary>The device Windows plays to now, or null when there is none.</summary>
    public static IMMDevice? DefaultOutput(IMMDeviceEnumerator from) =>
        from.GetDefaultAudioEndpoint(0, 0, out var device) >= 0 ? device : null;

    public static T Activate<T>(IMMDevice device) where T : class
    {
        var id = typeof(T).GUID;
        Marshal.ThrowExceptionForHR(device.Activate(ref id, 23, 0, out var o));
        return (T)o;
    }

    public static string? IdOf(IMMDevice device) => device.GetId(out var id) >= 0 ? id : null;

    public static void Free(object? com)
    {
        if (com != null && Marshal.IsComObject(com)) Marshal.ReleaseComObject(com);
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out nint devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice? device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid id, uint context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        [PreserveSig] int OpenPropertyStore(uint access, out nint store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMNotificationClient
    {
        void OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, uint state);
        void OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
        void OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
        void OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? id);
        void OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PropertyKey key);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey { public Guid Format; public uint Id; }

    /// <summary>IAudioClient, 2 and 3 in one vtable order. Methods above 14 exist only on IAudioClient3.</summary>
    [ComImport, Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient3
    {
        [PreserveSig] int Initialize(int share, uint flags, long duration, long period, nint format, nint session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int share, nint format, out nint closest);
        [PreserveSig] int GetMixFormat(out nint format);
        [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(nint handle);
        [PreserveSig] int GetService(ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        [PreserveSig] int IsOffloadCapable(int category, out int capable);
        [PreserveSig] int SetClientProperties(nint properties);
        [PreserveSig] int GetBufferSizeLimits(nint format, int eventDriven, out long minimum, out long maximum);
        [PreserveSig] int GetSharedModeEnginePeriod(nint format, out uint normal, out uint step, out uint minimum, out uint maximum);
        [PreserveSig] int GetCurrentSharedModeEnginePeriod(out nint format, out uint period);
        [PreserveSig] int InitializeSharedAudioStream(uint flags, uint period, nint format, nint session);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out nint data, out uint frames, out uint flags, out ulong position, out ulong time);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out nint data);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }

    /// <summary>The output endpoint's own mute and volume, the same controls as the speaker icon in the notification area.</summary>
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(nint notify);
        [PreserveSig] int UnregisterControlChangeNotify(nint notify);
        [PreserveSig] int GetChannelCount(out uint channels);
        [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        [PreserveSig] int GetVolumeStepInfo(out uint step, out uint steps);
        [PreserveSig] int VolumeStepUp(ref Guid context);
        [PreserveSig] int VolumeStepDown(ref Guid context);
        [PreserveSig] int QueryHardwareSupport(out uint supported);
        [PreserveSig] int GetVolumeRange(out float minimum, out float maximum, out float increment);
    }

    public static T Service<T>(IAudioClient3 client) where T : class
    {
        var id = typeof(T).GUID;
        Marshal.ThrowExceptionForHR(client.GetService(ref id, out var o));
        return (T)o;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WaveFormat
    {
        public ushort Tag, Channels;
        public uint Rate, BytesPerSecond;
        public ushort Align, Bits, Extra;

        /// <summary>32 bit float.</summary>
        public static WaveFormat Float(int rate, int channels) => new()
        {
            Tag = 3, Channels = (ushort)channels, Rate = (uint)rate, Bits = 32, Align = (ushort)(channels * 4), BytesPerSecond = (uint)(rate * channels * 4)
        };
    }
}

/// <summary>Signals when the default output device has changed.</summary>
internal sealed class DefaultDeviceWatcher : Wasapi.IMMNotificationClient, IDisposable
{
    private readonly Wasapi.IMMDeviceEnumerator _enumerator;
    public AutoResetEvent Changed { get; } = new(false);

    public DefaultDeviceWatcher(Wasapi.IMMDeviceEnumerator enumerator)
    {
        _enumerator = enumerator;
        var r = enumerator.RegisterEndpointNotificationCallback(this);
        if (r < 0) MediaLog.Warn($"Audio device changes are not reported: {r:X8}");
    }

    public void OnDefaultDeviceChanged(int flow, int role, string? id) { if (flow == 0 && role == 0) Changed.Set(); }
    public void OnDeviceStateChanged(string id, uint state) { }
    public void OnDeviceAdded(string id) { }
    public void OnDeviceRemoved(string id) { }
    public void OnPropertyValueChanged(string id, Wasapi.PropertyKey key) { }

    public void Dispose() => _enumerator.UnregisterEndpointNotificationCallback(this);
}
