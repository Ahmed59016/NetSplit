using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace NetSplit.Core
{
    /// <summary>A program the Add app picker can offer.</summary>
    public sealed class CatalogApp
    {
        public string Name = "";
        public string Exe = "";
        public string Source = "";      // "Running", "Steam", "Epic", "Start menu"
        public int Connections;         // live network sockets (running apps only)
        public int Processes;
    }

    /// <summary>Finds running programs (with their network use) and installed games/apps.</summary>
    public static class AppCatalog
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

        private static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        private static readonly string[] SkipNames =
        {
            "unins", "uninst", "setup", "install", "update", "crash", "report", "helper", "readme", "help", "license",
            "vc_redist", "dxsetup", "launcherpatcher", "redist", "repair", "notification", "elevat",
        };

        /// <summary>Exe path of a process even when it runs elevated (limited query access).</summary>
        public static string? ExePath(int pid)
        {
            var h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        /// <summary>Open programs (one entry per exe), with how many network sockets each has.</summary>
        public static List<CatalogApp> Running()
        {
            var net = NetSocketsPerPid();
            var me = Environment.ProcessId;
            var byExe = new Dictionary<string, CatalogApp>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (p.Id == me || p.Id <= 4 || p.SessionId == 0) continue;
                    var exe = ExePath(p.Id);
                    if (exe == null || exe.StartsWith(WinDir, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!byExe.TryGetValue(exe, out var a))
                    {
                        a = new CatalogApp { Exe = exe, Name = Describe(exe), Source = "Running" };
                        byExe[exe] = a;
                    }
                    a.Processes++;
                    a.Connections += net.GetValueOrDefault(p.Id);
                }
            }
            return byExe.Values
                .OrderByDescending(a => a.Connections > 0)
                .ThenByDescending(a => a.Connections)
                .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        /// <summary>Steam and Epic games plus programs from the Start menu.</summary>
        public static List<CatalogApp> Installed()
        {
            var list = new List<CatalogApp>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var g in Games.Find())
                    if (seen.Add(g.Exe)) list.Add(new CatalogApp { Name = g.Name, Exe = g.Exe, Source = g.Source });
            }
            catch { }

            var menus = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            };
            var apps = new List<CatalogApp>();
            foreach (var dir in menus.Where(Directory.Exists))
            {
                IEnumerable<string> links;
                try { links = Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories); }
                catch { continue; }
                foreach (var lnk in links)
                {
                    var name = Path.GetFileNameWithoutExtension(lnk);
                    if (SkipNames.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase))) continue;
                    var exe = Win32.ResolveShortcut(lnk);
                    if (exe == null || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    if (exe.StartsWith(WinDir, StringComparison.OrdinalIgnoreCase)) continue;
                    if (SkipNames.Any(s => Path.GetFileName(exe).Contains(s, StringComparison.OrdinalIgnoreCase))) continue;
                    if (!File.Exists(exe) || !seen.Add(exe)) continue;
                    apps.Add(new CatalogApp { Name = name, Exe = exe, Source = "Start menu" });
                }
            }
            list.AddRange(apps.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase));
            return list;
        }

        public static string Describe(string exe)
        {
            try
            {
                var d = FileVersionInfo.GetVersionInfo(exe).FileDescription?.Trim();
                if (!string.IsNullOrEmpty(d) && d.Length <= 60) return d;
            }
            catch { }
            return Path.GetFileNameWithoutExtension(exe);
        }

        /// <summary>Established internet TCP connections + bound UDP sockets, per process (IPv4 and IPv6).</summary>
        private static Dictionary<int, int> NetSocketsPerPid()
        {
            var d = new Dictionary<int, int>();
            foreach (var af in new[] { 2, 23 })
            {
                // TCP_TABLE_OWNER_PID_ALL = 5. Row: state, local addr, local port, remote addr, remote port, pid (IPv4: 6 uints).
                Read(true, af, 5, (row, size) =>
                {
                    int state, pid;
                    bool loop;
                    if (af == 2)
                    {
                        state = Marshal.ReadInt32(row, 0);
                        uint remote = (uint)Marshal.ReadInt32(row, 12);
                        loop = (remote & 0xFF) == 127 || remote == 0;
                        pid = Marshal.ReadInt32(row, 20);
                    }
                    else
                    {
                        // MIB_TCP6ROW_OWNER_PID: local addr[16], scope, port, remote addr[16], scope, port, state, pid
                        state = Marshal.ReadInt32(row, 48);
                        pid = Marshal.ReadInt32(row, 52);
                        var r = new byte[16];
                        Marshal.Copy(row + 24, r, 0, 16);
                        loop = r.Take(15).All(b => b == 0); // :: or ::1
                    }
                    if (state == 5 && !loop) d[pid] = d.GetValueOrDefault(pid) + 1;
                });
                // UDP_TABLE_OWNER_PID = 1. IPv4 row: local addr, local port, pid. IPv6: addr[16], scope, port, pid.
                Read(false, af, 1, (row, size) =>
                {
                    int pid = Marshal.ReadInt32(row, af == 2 ? 8 : 24);
                    d[pid] = d.GetValueOrDefault(pid) + 1;
                });
            }
            return d;
        }

        private static void Read(bool tcp, int af, int cls, Action<IntPtr, int> each)
        {
            int rowSize = tcp ? (af == 2 ? 24 : 56) : (af == 2 ? 12 : 28);
            int size = 0;
            if (tcp) GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, cls, 0);
            else GetExtendedUdpTable(IntPtr.Zero, ref size, false, af, cls, 0);
            if (size <= 0) return;
            size += 4096;
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                uint rc = tcp ? GetExtendedTcpTable(buf, ref size, false, af, cls, 0) : GetExtendedUdpTable(buf, ref size, false, af, cls, 0);
                if (rc != 0) return;
                int n = Marshal.ReadInt32(buf);
                for (int i = 0; i < n; i++) each(buf + 4 + i * rowSize, rowSize);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }
}
