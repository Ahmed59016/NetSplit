using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace NetSplit.Core
{
    public sealed class AdapterInfo
    {
        public string Id = "";
        public string Name = "";
        public string Description = "";
        public bool IsWireless;
        public bool IsUp;
        public IPAddress? IPv4;
        public bool HasGateway;
        public int IfIndex;
        public long BytesReceived;
        public long BytesSent;
        public IPAddress[] Dns = Array.Empty<IPAddress>();

        /// <summary>Connected with an IPv4 address, so sockets can be bound to it.</summary>
        public bool Usable => IsUp && IPv4 != null;

        public string Label => $"{Name} ({Description})";
    }

    public static class Adapters
    {
        // Virtual / VPN / tunnel adapters are never offered as LAN or Wi-Fi.
        private static readonly string[] VirtualHints =
        {
            "virtual", "vpn", "tap-", "tap ", "tunnel", "hyper-v", "vmware", "virtualbox", "loopback",
            "bluetooth", "miniport", "pseudo", "wireguard", "npcap", "zerotier", "tailscale", "teredo",
            "isatap", "wi-fi direct", "kernel debug", "anyconnect", "fortinet", "openvpn", "nordlynx",
            "proton", "vethernet", "docker", "wsl",
        };

        public static List<AdapterInfo> Scan()
        {
            var list = new List<AdapterInfo>();
            NetworkInterface[] all;
            try { all = NetworkInterface.GetAllNetworkInterfaces(); }
            catch { return list; }

            foreach (var ni in all)
            {
                var t = ni.NetworkInterfaceType;
                bool wifi = t == NetworkInterfaceType.Wireless80211;
                bool eth = t == NetworkInterfaceType.Ethernet || t == NetworkInterfaceType.GigabitEthernet ||
                           t == NetworkInterfaceType.FastEthernetT || t == NetworkInterfaceType.FastEthernetFx ||
                           t == NetworkInterfaceType.Ethernet3Megabit;
                if (!wifi && !eth) continue;

                var text = (ni.Description + " " + ni.Name).ToLowerInvariant();
                if (VirtualHints.Any(text.Contains)) continue;

                var a = new AdapterInfo
                {
                    Id = ni.Id,
                    Name = ni.Name,
                    Description = ni.Description,
                    IsWireless = wifi,
                    IsUp = ni.OperationalStatus == OperationalStatus.Up,
                };
                try
                {
                    var ip = ni.GetIPProperties();
                    a.IPv4 = ip.UnicastAddresses
                        .Select(u => u.Address)
                        .FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork &&
                                             !IPAddress.IsLoopback(x) &&
                                             !x.ToString().StartsWith("169.254.", StringComparison.Ordinal));
                    a.HasGateway = ip.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                    a.Dns = ip.DnsAddresses.ToArray();
                    try { a.IfIndex = ip.GetIPv4Properties()?.Index ?? 0; } catch { }
                }
                catch { }
                try
                {
                    var st = ni.GetIPStatistics();
                    a.BytesReceived = st.BytesReceived;
                    a.BytesSent = st.BytesSent;
                }
                catch { }
                list.Add(a);
            }
            return list;
        }

        // MIB_IF_ROW2 (netioapi.h): 1352 bytes; InterfaceIndex at 8, OperStatus at 1156, InOctets at 1208, OutOctets at 1280.
        private const int RowSize = 1352, OffIndex = 8, OffOper = 1156, OffIn = 1208, OffOut = 1280;

        [System.Runtime.InteropServices.DllImport("iphlpapi.dll")]
        private static extern int GetIfEntry2(IntPtr row);

        [ThreadStatic] private static IntPtr _row;

        /// <summary>
        /// Updates only the byte counters (and up/down state) of one adapter, without the full scan.
        /// One GetIfEntry2 call: what NetworkInterface.GetIPStatistics reads too, minus everything else.
        /// Returns false if Windows doesn't know the interface any more (then do a full Scan).
        /// </summary>
        public static bool RefreshCounters(AdapterInfo a)
        {
            if (a.IfIndex <= 0) return false;
            if (_row == IntPtr.Zero) _row = System.Runtime.InteropServices.Marshal.AllocHGlobal(RowSize);
            unsafe
            {
                new Span<byte>((void*)_row, RowSize).Clear();
                *(int*)((byte*)_row + OffIndex) = a.IfIndex;
                if (GetIfEntry2(_row) != 0) return false;
                a.BytesReceived = (long)*(ulong*)((byte*)_row + OffIn);
                a.BytesSent = (long)*(ulong*)((byte*)_row + OffOut);
                bool up = *(int*)((byte*)_row + OffOper) == 1; // IfOperStatusUp
                if (up != a.IsUp) return false; // state changed: let the full scan pick up addresses too
            }
            return true;
        }

        /// <summary>
        /// The adapter chosen in Settings, or (auto) the best wired / wireless one.
        /// If a specific adapter was chosen but is missing, returns null rather than guessing.
        /// </summary>
        public static AdapterInfo? Pick(List<AdapterInfo> all, string? id, bool wireless)
        {
            if (!string.IsNullOrEmpty(id))
                return all.FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

            return all.Where(a => a.IsWireless == wireless)
                      .OrderByDescending(a => a.Usable && a.HasGateway)
                      .ThenByDescending(a => a.Usable)
                      .ThenByDescending(a => a.IsUp)
                      .FirstOrDefault();
        }
    }
}
