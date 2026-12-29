using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Lumio.Core;

static class WakeOnLan
{
    /// <summary>Six bytes, or null when the text is not a usable hardware address.</summary>
    public static byte[]? Parse(string? mac)
    {
        if (mac is not { Length: 17 }) return null;
        var b = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            if (i < 5 && mac[i * 3 + 2] is not (':' or '-')) return null;
            if (!byte.TryParse(mac.AsSpan(i * 3, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out b[i])) return null;
        }
        return b.All(x => x == 0) || (b[0] & 1) != 0 ? null : b;
    }

    public static byte[] MagicPacket(byte[] mac)
    {
        var p = new byte[102];
        p.AsSpan(0, 6).Fill(0xFF);
        for (int i = 0; i < 16; i++) mac.CopyTo(p, 6 + i * 6);
        return p;
    }

    /// <summary>Sends the packet on every network of this computer, three times. Returns the number of networks reached.</summary>
    public static async Task<int> SendAsync(byte[] mac, IPAddress? lastAddress, ILog log)
    {
        var packet = MagicPacket(mac);
        var reached = new HashSet<string>();
        for (int round = 0; round < 3; round++)
        {
            foreach (var n in NetworkMap.Interfaces())
            {
                if (n.Loopback) continue;
                try
                {
                    using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
                    s.Bind(new IPEndPoint(n.Address, 0));
                    foreach (int port in (int[])[9, 7])
                    {
                        s.SendTo(packet, new IPEndPoint(IPAddress.Broadcast, port));
                        s.SendTo(packet, new IPEndPoint(n.Broadcast, port));
                        if (lastAddress != null && n.Contains(lastAddress)) s.SendTo(packet, new IPEndPoint(lastAddress, port));
                    }
                    reached.Add(n.Name);
                }
                catch (SocketException e) { log.Info("wake", $"{n.Name}: {e.SocketErrorCode}"); }
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
        return reached.Count;
    }
}
