using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Lumio.Core;

sealed record NetInterface(string Name, int Index, IPAddress Address, IPAddress Mask, string? Mac, bool Virtual, bool Loopback)
{
    public IPAddress Broadcast { get; } = Combine(Address, Mask);

    static IPAddress Combine(IPAddress address, IPAddress mask)
    {
        var a = address.GetAddressBytes();
        var m = mask.GetAddressBytes();
        for (int i = 0; i < 4; i++) a[i] |= (byte)~m[i];
        return new IPAddress(a);
    }

    public bool Contains(IPAddress other)
    {
        if (other.AddressFamily != AddressFamily.InterNetwork) return false;
        var a = Address.GetAddressBytes();
        var m = Mask.GetAddressBytes();
        var o = other.GetAddressBytes();
        for (int i = 0; i < 4; i++) if (((a[i] ^ o[i]) & m[i]) != 0) return false;
        return true;
    }
}

/// <summary>The IPv4 interfaces of this computer, read again after a change of the network.</summary>
static class NetworkMap
{
    static readonly object Gate = new();
    static List<NetInterface>? _cache;
    static long _read;

    static NetworkMap() => NetworkChange.NetworkAddressChanged += (_, _) => { lock (Gate) _cache = null; };

    public static List<NetInterface> Interfaces()
    {
        lock (Gate)
        {
            if (_cache != null && Clock.MsSince(_read) < 10_000) return _cache;
            _read = Clock.Now;
            return _cache = Read();
        }
    }

    static List<NetInterface> Read()
    {
        var list = new List<NetInterface>();
        NetworkInterface[] all;
        try { all = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return list; } // can happen while an adapter goes away; the next call reads again
        foreach (var n in all)
        {
            if (n.OperationalStatus != OperationalStatus.Up) continue;
            try
            {
                var p = n.GetIPProperties();
                int index = p.GetIPv4Properties()?.Index ?? 0;
                var mac = n.GetPhysicalAddress().GetAddressBytes();
                bool loopback = n.NetworkInterfaceType == NetworkInterfaceType.Loopback;
                foreach (var u in p.UnicastAddresses)
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork && u.IPv4Mask is { } mask && !mask.Equals(IPAddress.Any))
                        list.Add(new NetInterface(n.Name, index, u.Address, mask,
                            mac.Length == 6 && mac.Any(b => b != 0) ? string.Join(':', mac.Select(b => b.ToString("x2"))) : null,
                            IsVirtual(n, mac), loopback));
            }
            catch (NetworkInformationException) { /* no IPv4 on this adapter, or it is just going away */ }
        }
        return list;
    }

    static bool IsVirtual(NetworkInterface n, byte[] mac)
    {
        if (n.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp or (NetworkInterfaceType)53 || mac.Length != 6) return true;
        var d = n.Description;
        foreach (var word in (ReadOnlySpan<string>)["Hyper-V", "VMware", "VirtualBox", "TAP-", "Wintun", "WireGuard", "Virtual", "Tunnel", "VPN"])
            if (d.Contains(word, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>The own address on the same network as the target, real adapters first; null when no network matches.</summary>
    public static IPAddress? LocalAddressFor(IPAddress target)
    {
        if (target.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(target)) return null;
        NetInterface? best = null;
        foreach (var n in Interfaces())
        {
            if (n.Address.Equals(target)) return null; // this very computer
            if (n.Loopback || !n.Contains(target)) continue;
            if (best == null || best.Virtual && !n.Virtual) best = n;
        }
        return best?.Address;
    }

    /// <summary>How good a peer address is: on a real network, on a virtual one, or only reachable by routing.</summary>
    public static int Rank(IPAddress address)
    {
        int rank = 2;
        foreach (var n in Interfaces()) if (n.Contains(address)) rank = Math.Min(rank, n.Virtual ? 1 : 0);
        return rank;
    }
}
