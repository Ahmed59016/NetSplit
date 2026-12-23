using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace NetSplit.Core
{
    /// <summary>
    /// Fast DNS changes without PowerShell (each PowerShell start costs 1-5 s, more on a new or slow PC).
    /// Every call returns false when Windows didn't take the change; DnsService then uses PowerShell instead.
    /// </summary>
    internal static class DnsNative
    {
        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct Settings
        {
            public uint Version;
            public ulong Flags;
            public char* Domain, NameServer, SearchList;
            public uint RegistrationEnabled, RegisterAdapterName, EnableLlmnr, QueryAdapterName;
            public char* ProfileNameServer;
        }

        private const ulong FlagIpv6 = 1, FlagNameServer = 2;

        // Windows 10 2004 and newer.
        [DllImport("iphlpapi.dll")] private static extern unsafe uint SetInterfaceDnsSettings(Guid iface, Settings* s);
        [DllImport("dnsapi.dll")] private static extern int DnsFlushResolverCache();

        /// <summary>Sets an adapter's DNS servers for one IP family. No servers = automatic (DHCP).</summary>
        public static unsafe bool SetServers(string guid, string[] servers, bool v6)
        {
            try
            {
                if (!Guid.TryParse(guid, out var g)) return false;
                if (servers.Length == 0 && DnsService.ReadNameServer(guid, v6) == "") return true; // automatic already (or no IPv6 here)
                fixed (char* p = string.Join(",", servers))
                {
                    var s = new Settings { Version = 1, Flags = FlagNameServer | (v6 ? FlagIpv6 : 0), NameServer = p };
                    if (SetInterfaceDnsSettings(g, &s) != 0) return false;
                }
                return DnsService.SplitList(DnsService.ReadNameServer(guid, v6)).SequenceEqual(servers, StringComparer.OrdinalIgnoreCase);
            }
            catch (EntryPointNotFoundException) { return false; }
        }

        public static void FlushCache() { try { DnsFlushResolverCache(); } catch { } }

        // ---- encrypted DNS table: known servers and their https address (Windows 11) ----

        private const string DohTable = @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DohWellKnownServers";
        private const long Fallback = 4, AutoUpgrade = 8;

        /// <summary>Reads one entry. known = false when the table can't be read this way.</summary>
        public static DohGlobalBackup? ReadDoh(string ip, out bool known)
        {
            known = false;
            try
            {
                using var table = Registry.LocalMachine.OpenSubKey(DohTable);
                if (table == null || table.SubKeyCount == 0) return null;
                known = true;
                using var k = table.OpenSubKey(ip);
                // Windows leaves an empty key behind when an entry is removed: that is "no entry" too.
                if (k?.GetValue("Template") is not string { Length: > 0 } template) return new DohGlobalBackup { Ip = ip };
                long f = Convert.ToInt64(k.GetValue("Flags") ?? 0L);
                return new DohGlobalBackup
                {
                    Ip = ip, Existed = true, Template = template,
                    AutoUpgrade = (f & AutoUpgrade) != 0, AllowFallback = (f & Fallback) != 0,
                };
            }
            catch { known = false; return null; }
        }

        /// <summary>Makes one entry look like "want" (removes it if want.Existed is false).</summary>
        public static async Task<bool> WriteDohAsync(DohGlobalBackup want)
        {
            var now = ReadDoh(want.Ip, out bool known);
            if (!known || now == null) return false;
            if (Same(now, want)) return true;
            if (want.Template.Any(c => c == '"' || char.IsWhiteSpace(c))) return false;
            string YesNo(bool b) => b ? "yes" : "no";
            var args = want.Existed
                ? $"dns {(now.Existed ? "set" : "add")} encryption server={want.Ip} dohtemplate=\"{want.Template}\" autoupgrade={YesNo(want.AutoUpgrade)} udpfallback={YesNo(want.AllowFallback)}"
                : $"dns delete encryption server={want.Ip}";
            await Shell.RunAsync(Path.Combine(Environment.SystemDirectory, "netsh.exe"), args, 20000);
            now = ReadDoh(want.Ip, out known);
            return known && now != null && Same(now, want);
        }

        private static bool Same(DohGlobalBackup a, DohGlobalBackup b) =>
            a.Existed == b.Existed && (!a.Existed || (a.Template == b.Template && a.AutoUpgrade == b.AutoUpgrade && a.AllowFallback == b.AllowFallback));
    }
}
