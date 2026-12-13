using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace NetSplit.Core
{
    public sealed record DnsProvider(string Name, string[] V4, string[] V6, string DohTemplate, string Note)
    {
        public string Primary => V4[0];
    }

    /// <summary>
    /// Sets DNS servers on the LAN / Wi-Fi adapters. On Windows 11 it also turns on DNS-over-HTTPS for the
    /// chosen servers (DoH table: auto-upgrade on, no plain-DNS fallback; plus the per-adapter DoH flag).
    /// Everything it changes is saved first, so Undo can restore it.
    /// </summary>
    public static class DnsService
    {
        public static readonly DnsProvider[] Providers =
        {
            new("Cloudflare", new[] { "1.1.1.1", "1.0.0.1" }, new[] { "2606:4700:4700::1111", "2606:4700:4700::1001" },
                "https://cloudflare-dns.com/dns-query", "Fast, private"),
            new("Google", new[] { "8.8.8.8", "8.8.4.4" }, new[] { "2001:4860:4860::8888", "2001:4860:4860::8844" },
                "https://dns.google/dns-query", "Reliable"),
            new("Quad9", new[] { "9.9.9.9", "149.112.112.112" }, new[] { "2620:fe::fe", "2620:fe::9" },
                "https://dns.quad9.net/dns-query", "Blocks malware"),
            new("AdGuard", new[] { "94.140.14.14", "94.140.15.15" }, new[] { "2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff" },
                "https://dns.adguard-dns.com/dns-query", "Blocks ads"),
        };

        public static DnsProvider Get(string name) =>
            Providers.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? Providers[0];

        /// <summary>Builds a provider from the user's own servers. Call Validate first.</summary>
        public static DnsProvider FromCustom(CustomDns c)
        {
            var ips = new[] { c.Primary, c.Secondary }.Where(x => !string.IsNullOrWhiteSpace(x))
                                                       .Select(x => IPAddress.Parse(x.Trim())).ToList();
            var v4 = ips.Where(i => i.AddressFamily == AddressFamily.InterNetwork).Select(i => i.ToString()).ToArray();
            var v6 = ips.Where(i => i.AddressFamily == AddressFamily.InterNetworkV6).Select(i => i.ToString()).ToArray();
            return new DnsProvider("Custom", v4, v6, (c.Doh ?? "").Trim(), "Your own DNS servers");
        }

        /// <summary>Returns an error message, or null if the custom servers are usable.</summary>
        public static string? Validate(CustomDns c)
        {
            if (string.IsNullOrWhiteSpace(c.Primary)) return "Enter a primary DNS server.";
            foreach (var (label, v) in new[] { ("Primary", c.Primary), ("Secondary", c.Secondary) })
            {
                if (string.IsNullOrWhiteSpace(v)) continue;
                if (!IPAddress.TryParse(v.Trim(), out var ip) || v.Trim().Count(ch => ch == '.') is not (0 or 3) ||
                    IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
                    return $"{label} DNS \"{v.Trim()}\" is not a valid IP address.";
            }
            var ips = new[] { c.Primary, c.Secondary }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => IPAddress.Parse(x.Trim()));
            if (!ips.Any(i => i.AddressFamily == AddressFamily.InterNetwork))
                return "Add at least one IPv4 DNS server (IPv6 can be the second one).";
            if (!string.IsNullOrWhiteSpace(c.Doh))
            {
                if (!Uri.TryCreate(c.Doh.Trim(), UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(u.Host))
                    return "The encrypted (DoH) address must be a full https:// address, like https://dns.example.com/dns-query.";
            }
            return null;
        }

        /// <summary>Times one plain DNS lookup sent straight to a server (UDP 53). Null if it timed out.</summary>
        public static async Task<double?> MeasureAsync(string server, string name = "example.com", int timeoutMs = 1500)
        {
            try
            {
                var ip = IPAddress.Parse(server);
                using var udp = new UdpClient(ip.AddressFamily);
                var q = BuildQuery(name);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await udp.SendAsync(q, q.Length, new IPEndPoint(ip, 53));
                using var cts = new System.Threading.CancellationTokenSource(timeoutMs);
                var r = await udp.ReceiveAsync(cts.Token);
                sw.Stop();
                if (r.Buffer.Length < 12 || r.Buffer[0] != q[0] || r.Buffer[1] != q[1]) return null;
                return sw.Elapsed.TotalMilliseconds;
            }
            catch { return null; }
        }

        private static byte[] BuildQuery(string name)
        {
            var id = (ushort)Random.Shared.Next(1, 65535);
            var body = new List<byte> { (byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 };
            foreach (var label in name.Split('.'))
            {
                body.Add((byte)label.Length);
                body.AddRange(Encoding.ASCII.GetBytes(label));
            }
            body.AddRange(new byte[] { 0, 0, 1, 0, 1 }); // root, type A, class IN
            return body.ToArray();
        }

        public static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

        private const string TcpipIf = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\";
        private const string Tcpip6If = @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\";
        private const string DohIf = @"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\";

        /// <summary>Static DNS servers for an adapter; empty means automatic (DHCP).</summary>
        public static string ReadNameServer(string guid, bool v6 = false)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey((v6 ? Tcpip6If : TcpipIf) + guid);
                return (k?.GetValue("NameServer") as string ?? "").Trim();
            }
            catch { return ""; }
        }

        public static string[] SplitList(string s) =>
            s.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);

        /// <summary>Which provider (if any) an adapter's static DNS points at.</summary>
        public static string Describe(string guid, bool encrypted)
        {
            var v4 = SplitList(ReadNameServer(guid));
            if (v4.Length == 0) return "Automatic";
            var p = Providers.FirstOrDefault(x => x.V4.Contains(v4[0]));
            if (p != null) return p.Name + (encrypted ? " (encrypted)" : "");
            return "Custom " + string.Join(", ", v4);
        }

        public static async Task ApplyAsync(DnsProvider p, bool encrypted, IReadOnlyList<AdapterInfo> adapters, AppState st)
        {
            if (adapters.Count == 0) throw new InvalidOperationException("No LAN or Wi-Fi adapter found.");
            BackupServers(adapters, st);
            st.Save();

            // Start from a clean slate so switching provider / turning encryption off leaves nothing behind.
            await RevertDohAsync(st);

            bool doh = encrypted && IsWindows11 && !string.IsNullOrWhiteSpace(p.DohTemplate);
            if (doh)
            {
                await BackupDohGlobalAsync(p, st);
                foreach (var a in adapters) BackupIfaceDoh(a.Id, p, st);
                st.Save();

                var sb = new StringBuilder();
                foreach (var ip in p.V4.Concat(p.V6))
                {
                    var args = $"-ServerAddress {Shell.Q(ip)} -DohTemplate {Shell.Q(p.DohTemplate)} -AllowFallbackToUdp $false -AutoUpgrade $true";
                    sb.AppendLine($"if (Get-DnsClientDohServerAddress -ServerAddress {Shell.Q(ip)} -ErrorAction SilentlyContinue) " +
                                  $"{{ Set-DnsClientDohServerAddress {args} | Out-Null }} else {{ Add-DnsClientDohServerAddress {args} | Out-Null }}");
                }
                await Shell.PowerShellAsync(sb.ToString());
                foreach (var a in adapters) SetIfaceDoh(a.Id, p);
            }

            var s = new StringBuilder(Shell.Prelude);
            var v4 = string.Join(",", p.V4.Select(Shell.Q));
            var v6 = string.Join(",", p.V6.Select(Shell.Q));
            foreach (var a in adapters)
            {
                s.AppendLine($"$i = Get-Idx {Shell.Q(a.Id)}; if ($null -ne $i) {{");
                if (p.V4.Length > 0)
                    s.AppendLine($"  Set-DnsClientServerAddress -InterfaceIndex $i -ServerAddresses @({v4})");
                if (p.V6.Length > 0)
                    s.AppendLine($"  try {{ Set-DnsClientServerAddress -InterfaceIndex $i -ServerAddresses @({string.Join(",", p.V4.Concat(p.V6).Select(Shell.Q))}) }} catch {{ }}");
                s.AppendLine("}");
            }
            s.AppendLine("Clear-DnsClientCache");
            await Shell.PowerShellAsync(s.ToString());
            Log.Write($"DNS set to {p.Name} (encrypted={doh}) on {string.Join(", ", adapters.Select(a => a.Name))}");
        }

        /// <summary>"Restore default": DNS back to automatic (DHCP) and NetSplit's DoH settings removed.</summary>
        public static async Task ResetToDhcpAsync(IReadOnlyList<AdapterInfo> adapters, AppState st)
        {
            BackupServers(adapters, st);
            st.Save();
            await RevertDohAsync(st);
            var s = new StringBuilder(Shell.Prelude);
            foreach (var a in adapters)
                s.AppendLine($"$i = Get-Idx {Shell.Q(a.Id)}; if ($null -ne $i) {{ Set-DnsClientServerAddress -InterfaceIndex $i -ResetServerAddresses }}");
            s.AppendLine("Clear-DnsClientCache");
            await Shell.PowerShellAsync(s.ToString());
            // Adapters that were automatic to begin with are now exactly as they were.
            st.Dns.RemoveAll(b => b.V4 == "" && b.V6 == "" &&
                                  adapters.Any(a => a.Id.Equals(b.Guid, StringComparison.OrdinalIgnoreCase)));
            st.Save();
            Log.Write("DNS reset to automatic (DHCP)");
        }

        /// <summary>Undo: puts DNS servers and DoH settings back to how they were. Never throws.</summary>
        public static async Task<List<string>> RestoreAsync(AppState st)
        {
            var errors = new List<string>();
            try { await RevertDohAsync(st); }
            catch (Exception ex) { errors.Add("encrypted DNS settings: " + ex.Message); }

            foreach (var b in st.Dns.ToList())
            {
                var s = new StringBuilder(Shell.Prelude);
                s.AppendLine($"$i = Get-Idx {Shell.Q(b.Guid)}; if ($null -eq $i) {{ throw 'adapter is not on this PC right now' }}");
                s.AppendLine("Set-DnsClientServerAddress -InterfaceIndex $i -ResetServerAddresses");
                var v4 = SplitList(b.V4);
                var v6 = SplitList(b.V6);
                if (v4.Length > 0)
                    s.AppendLine($"Set-DnsClientServerAddress -InterfaceIndex $i -ServerAddresses @({string.Join(",", v4.Select(Shell.Q))})");
                if (v6.Length > 0)
                    s.AppendLine($"try {{ Set-DnsClientServerAddress -InterfaceIndex $i -ServerAddresses @({string.Join(",", v4.Concat(v6).Select(Shell.Q))}) }} catch {{ }}");
                s.AppendLine("Clear-DnsClientCache");
                try
                {
                    await Shell.PowerShellAsync(s.ToString());
                    st.Dns.Remove(b);
                    st.Save();
                    Log.Write($"DNS restored for {b.Guid} (v4='{b.V4}', v6='{b.V6}')");
                }
                catch (Exception ex)
                {
                    errors.Add($"DNS for adapter {b.Guid}: {ex.Message}");
                }
            }
            return errors;
        }

        private static void BackupServers(IEnumerable<AdapterInfo> adapters, AppState st)
        {
            foreach (var a in adapters)
            {
                if (st.Dns.Any(d => d.Guid.Equals(a.Id, StringComparison.OrdinalIgnoreCase))) continue;
                st.Dns.Add(new DnsBackup { Guid = a.Id, V4 = ReadNameServer(a.Id), V6 = ReadNameServer(a.Id, true) });
            }
        }

        // ---- DoH server table (global) ----

        private static async Task BackupDohGlobalAsync(DnsProvider p, AppState st)
        {
            var ips = p.V4.Concat(p.V6).Where(ip => !st.DohGlobal.Any(b => b.Ip == ip)).ToList();
            if (ips.Count == 0) return;
            var script =
                $"$r = @(); foreach ($ip in @({string.Join(",", ips.Select(Shell.Q))})) {{\n" +
                "  $d = Get-DnsClientDohServerAddress -ServerAddress $ip -ErrorAction SilentlyContinue\n" +
                "  if ($d) { $r += [pscustomobject]@{ Ip = $ip; E = $true; T = \"$($d.DohTemplate)\"; A = [bool]$d.AutoUpgrade; F = [bool]$d.AllowFallbackToUdp } }\n" +
                "  else { $r += [pscustomobject]@{ Ip = $ip; E = $false; T = ''; A = $false; F = $false } }\n" +
                "}\nConvertTo-Json -InputObject $r -Compress";
            var json = await Shell.PowerShellAsync(script);
            using var doc = JsonDocument.Parse(json);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                st.DohGlobal.Add(new DohGlobalBackup
                {
                    Ip = e.GetProperty("Ip").GetString() ?? "",
                    Existed = e.GetProperty("E").GetBoolean(),
                    Template = e.GetProperty("T").GetString() ?? "",
                    AutoUpgrade = e.GetProperty("A").GetBoolean(),
                    AllowFallback = e.GetProperty("F").GetBoolean(),
                });
            }
        }

        // ---- Per-adapter DoH flag ----

        private static IEnumerable<(string ip, string fam)> DohKeys(DnsProvider p) =>
            p.V4.Select(i => (i, "Doh")).Concat(p.V6.Select(i => (i, "Doh6")));

        private static string IfaceKey(string guid, string fam, string ip) => $@"{DohIf}{guid}\DohInterfaceSettings\{fam}\{ip}";

        private static void BackupIfaceDoh(string guid, DnsProvider p, AppState st)
        {
            foreach (var (ip, fam) in DohKeys(p))
            {
                if (st.DohIface.Any(x => x.Guid.Equals(guid, StringComparison.OrdinalIgnoreCase) && x.Family == fam && x.Ip == ip)) continue;
                using var k = Registry.LocalMachine.OpenSubKey(IfaceKey(guid, fam, ip));
                long flags = 0;
                try { flags = Convert.ToInt64(k?.GetValue("DohFlags") ?? 0L); } catch { }
                st.DohIface.Add(new DohIfaceBackup { Guid = guid, Family = fam, Ip = ip, Existed = k != null, Flags = flags });
            }
        }

        private static void SetIfaceDoh(string guid, DnsProvider p)
        {
            foreach (var (ip, fam) in DohKeys(p))
            {
                using var k = Registry.LocalMachine.CreateSubKey(IfaceKey(guid, fam, ip), true);
                k.SetValue("DohFlags", 1L, RegistryValueKind.QWord); // 1 = use the server's known DoH template
            }
        }

        private static async Task RevertDohAsync(AppState st)
        {
            foreach (var b in st.DohIface.ToList())
            {
                try
                {
                    if (b.Existed)
                    {
                        using var k = Registry.LocalMachine.CreateSubKey(IfaceKey(b.Guid, b.Family, b.Ip), true);
                        k.SetValue("DohFlags", b.Flags, RegistryValueKind.QWord);
                    }
                    else
                    {
                        using var parent = Registry.LocalMachine.OpenSubKey($@"{DohIf}{b.Guid}\DohInterfaceSettings\{b.Family}", true);
                        parent?.DeleteSubKeyTree(b.Ip, false);
                    }
                    st.DohIface.Remove(b);
                }
                catch (Exception ex)
                {
                    Log.Write($"DoH flag restore failed for {b.Guid} {b.Ip}: {ex.Message}");
                }
            }
            st.Save();

            if (st.DohGlobal.Count == 0) return;
            var s = new StringBuilder();
            foreach (var b in st.DohGlobal)
            {
                if (b.Existed)
                    s.AppendLine($"Set-DnsClientDohServerAddress -ServerAddress {Shell.Q(b.Ip)} -DohTemplate {Shell.Q(b.Template)} " +
                                 $"-AllowFallbackToUdp ${b.AllowFallback.ToString().ToLowerInvariant()} -AutoUpgrade ${b.AutoUpgrade.ToString().ToLowerInvariant()} | Out-Null");
                else
                    s.AppendLine($"Remove-DnsClientDohServerAddress -ServerAddress {Shell.Q(b.Ip)} -Confirm:$false -ErrorAction SilentlyContinue | Out-Null");
            }
            await Shell.PowerShellAsync(s.ToString());
            st.DohGlobal.Clear();
            st.Save();
        }
    }
}
