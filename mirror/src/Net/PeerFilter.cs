// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System.Net;
using System.Net.Sockets;

namespace X2Coop.Net
{
    /// <summary>
    /// The transport listens on every interface and its connect key is public, so a host only
    /// answers peers on loopback, private IPv4 ranges or Radmin VPN's 26.x range. This limits
    /// accidental exposure; it is not player authentication.
    /// </summary>
    internal static class PeerFilter
    {
        /// <summary>
        /// The address to dial for a PC name. Windows often gives an IPv6 address first, which every host
        /// refuses. Null when none of them can work.
        /// </summary>
        internal static IPAddress Pick(IPAddress[] found)
        {
            foreach (IPAddress a in found)
            {
                if (a.AddressFamily == AddressFamily.InterNetwork && Allowed(a)) { return a; }
            }
            return null;
        }

        internal static bool Allowed(IPAddress ip)
        {
            if (ip == null) { return false; }
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (!ip.IsIPv4MappedToIPv6) { return IPAddress.IsLoopback(ip); }
                ip = ip.MapToIPv4();
            }
            if (ip.AddressFamily != AddressFamily.InterNetwork) { return false; }
            byte[] b = ip.GetAddressBytes();
            return b[0] == 127 || b[0] == 10 || b[0] == 26
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }
    }
}
