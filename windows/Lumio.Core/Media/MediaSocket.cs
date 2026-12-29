using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Lumio.Core;

delegate void SendDatagram(ReadOnlySpan<byte> datagram);
/// <summary>Test hook between the protocol and the socket: may drop, delay, repeat or damage a datagram.</summary>
delegate void DatagramTap(ReadOnlySpan<byte> datagram, SendDatagram next);

/// <summary>The UDP socket of one session. Send may be called from any thread, Receive from one.</summary>
sealed class MediaSocket : IDisposable
{
    readonly Socket _socket;
    readonly LogThrottle _faults;
    readonly DatagramTap? _tap;
    readonly SendDatagram _raw;
    readonly QosFlow _qos;
    SocketAddress? _peer;
    volatile bool _closed;

    public int Port { get; }
    public long SentBytes;

    MediaSocket(Socket socket, ILog log, DatagramTap? tap)
    {
        _socket = socket;
        _faults = new LogThrottle(log, "udp");
        _tap = tap;
        _raw = SendRaw;
        _qos = new QosFlow(socket, log);
        Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    /// <summary>Binds to the address that the control connection uses, so that answers come from the address the peer expects.</summary>
    public static MediaSocket Bind(IPAddress local, int port, ILog log, DatagramTap? tap)
    {
        try { return Open(local, port, log, tap); }
        catch (SocketException e) when (port != 0 && e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            log.Info("udp", $"port {port} is busy, taking a free one");
            return Open(local, 0, log, tap);
        }
    }

    static MediaSocket Open(IPAddress local, int port, ILog log, DatagramTap? tap)
    {
        var s = new Socket(local.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            s.ExclusiveAddressUse = true;
            s.ReceiveBufferSize = 8 << 20;
            s.SendBufferSize = 2 << 20;
            SocketTuning.IgnorePortUnreachable(s);
            SocketTuning.DontFragment(s);
            s.Bind(new IPEndPoint(local, port));
            return new MediaSocket(s, log, tap);
        }
        catch { s.Dispose(); throw; }
    }

    public bool HasPeer => _peer != null;

    /// <summary>Returns true when the address is new.</summary>
    public bool SetPeer(SocketAddress address)
    {
        if (_peer is { } old && old.Equals(address)) return false;
        var copy = new SocketAddress(address.Family, address.Size);
        address.Buffer.Span[..address.Size].CopyTo(copy.Buffer.Span);
        _peer = copy;
        _qos.Attach(copy);
        return true;
    }

    public static IPEndPoint ToEndPoint(SocketAddress a) => (IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(a);

    public SocketAddress NewAddress() => new(_socket.AddressFamily);

    /// <summary>Blocks for the next datagram. Returns -1 when the socket was closed.</summary>
    public int Receive(Span<byte> buffer, SocketAddress from)
    {
        while (true)
        {
            try { return _socket.ReceiveFrom(buffer, SocketFlags.None, from); }
            catch (ObjectDisposedException) { return -1; }
            catch (SocketException e)
            {
                if (_closed) return -1;
                // Oversized foreign datagrams and ICMP answers must not stop the session.
                _faults.Warn("receive: " + e.SocketErrorCode);
                if (e.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset or SocketError.NetworkReset) continue;
                if (e.SocketErrorCode is SocketError.Interrupted or SocketError.OperationAborted or SocketError.NotSocket) return -1;
                Thread.Sleep(5);
            }
        }
    }

    public void Send(ReadOnlySpan<byte> datagram)
    {
        if (_tap != null) _tap(datagram, _raw);
        else SendRaw(datagram);
    }

    void SendRaw(ReadOnlySpan<byte> datagram)
    {
        if (_peer is not { } peer || _closed) return;
        try
        {
            _socket.SendTo(datagram, SocketFlags.None, peer);
            Interlocked.Add(ref SentBytes, datagram.Length);
        }
        catch (ObjectDisposedException) { /* closing: a lost datagram is normal */ }
        catch (SocketException e)
        {
            // A datagram that cannot leave counts as lost; the control connection decides when the session is over.
            if (!_closed) _faults.Warn("send: " + e.SocketErrorCode);
        }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _qos.Dispose();
        _socket.Dispose();
    }
}

static class SocketTuning
{
    /// <summary>Without this an ICMP "port unreachable" makes the next receive fail.</summary>
    public static void IgnorePortUnreachable(Socket s)
    {
        const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);
        s.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null);
    }

    public static void DontFragment(Socket s)
    {
        if (s.AddressFamily == AddressFamily.InterNetwork) s.DontFragment = true;
    }
}

/// <summary>Asks Windows for the audio/video traffic class (DSCP and Wi-Fi multimedia). Purely best effort.</summary>
sealed class QosFlow(Socket socket, ILog log) : IDisposable
{
    readonly object _gate = new();
    IntPtr _handle;
    uint _flow;
    bool _disposed, _unavailable;

    public void Attach(SocketAddress peer)
    {
        if (peer.Family != AddressFamily.InterNetwork || peer.Buffer.Span[4] == 127) return;
        // The first use can start a Windows service and wait for it, so never on a media thread.
        ThreadPool.UnsafeQueueUserWorkItem(_ => Add(peer), null);
    }

    unsafe void Add(SocketAddress peer)
    {
        lock (_gate)
        {
            if (_disposed || _unavailable) return;
            try
            {
                if (_handle == IntPtr.Zero)
                {
                    var version = new QosVersion { Major = 1, Minor = 0 };
                    if (!QOSCreateHandle(ref version, out _handle))
                    {
                        _handle = IntPtr.Zero;
                        _unavailable = true;
                        log.Info("qos", "not available, error " + Marshal.GetLastWin32Error());
                        return;
                    }
                }
                if (_flow != 0) QOSRemoveSocketFromFlow(_handle, IntPtr.Zero, _flow, 0);
                _flow = 0;
                const int audioVideo = 3;
                const uint nonAdaptive = 2;
                fixed (byte* p = peer.Buffer.Span)
                    if (!QOSAddSocketToFlow(_handle, socket.Handle, p, audioVideo, nonAdaptive, ref _flow))
                        log.Info("qos", "flow refused, error " + Marshal.GetLastWin32Error());
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or ObjectDisposedException)
            {
                _unavailable = true;
                log.Info("qos", "not available: " + e.Message);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_handle != IntPtr.Zero) QOSCloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct QosVersion { public ushort Major, Minor; }
    [DllImport("qwave.dll", SetLastError = true)] static extern bool QOSCreateHandle(ref QosVersion version, out IntPtr handle);
    [DllImport("qwave.dll", SetLastError = true)] static extern bool QOSCloseHandle(IntPtr handle);
    [DllImport("qwave.dll", SetLastError = true)]
    static extern unsafe bool QOSAddSocketToFlow(IntPtr handle, IntPtr socket, byte* destination, int trafficType, uint flags, ref uint flow);
    [DllImport("qwave.dll", SetLastError = true)]
    static extern bool QOSRemoveSocketFromFlow(IntPtr handle, IntPtr socket, uint flow, uint flags);
}
