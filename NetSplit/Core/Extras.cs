using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace NetSplit.Core
{
    /// <summary>
    /// Writes IDM's SOCKS5 proxy settings (HKCU\Software\DownloadManager) when Boost turns on, and turns
    /// IDM's SOCKS proxy off again when Boost turns off. IDM's original values are saved first.
    /// </summary>
    public static class IdmConfig
    {
        private const string Key = @"Software\DownloadManager";
        private static readonly string[] Names = { "bUseSocks", "SocksType", "SocksHost", "SocksPort", "nProxyMode" };
        /// <summary>IDM's "Manual proxy/socks configuration" choice (Options → Proxy/Socks); other modes ignore the SOCKS settings.</summary>
        private const int ManualMode = 16;

        public static bool Installed
        {
            get
            {
                try { using var k = Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue("ExePath") != null || k?.GetValue("idmvers") != null; }
                catch { return false; }
            }
        }

        public static bool IsRunning => Proc.Running("IDMan");

        public static string? ExePath
        {
            get
            {
                try { using var k = Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue("ExePath") as string; }
                catch { return null; }
            }
        }

        /// <summary>True if IDM is set to use SOCKS5 at 127.0.0.1:port.</summary>
        public static bool PointsAt(int port)
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(Key);
                if (k == null) return false;
                // IDM reads its ports as text: a DWORD port shows up in IDM as garbage ("8\x04") and IDM goes direct.
                return Int(k, "bUseSocks") == 1 && Int(k, "SocksType") == 5 && Int(k, "nProxyMode") == ManualMode &&
                       (k.GetValue("SocksHost") as string ?? "").Trim() == "127.0.0.1" &&
                       k.GetValue("SocksPort") is string sp && sp.Trim() == port.ToString();
            }
            catch { return false; }
        }

        private static int Int(RegistryKey k, string n)
        {
            var v = k.GetValue(n);
            try { return v == null ? -1 : Convert.ToInt32(v); } catch { return -1; }
        }

        public static void Enable(int port, AppState st)
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key, true) ?? throw new InvalidOperationException("IDM is not installed for this Windows user.");
            if (st.Idm == null)
            {
                st.Idm = new IdmBackup();
                foreach (var n in Names) st.Idm.Values[n] = k.GetValue(n)?.ToString();
                st.Save();
            }
            bool already = PointsAt(port);
            k.SetValue("bUseSocks", 1, RegistryValueKind.DWord);
            k.SetValue("SocksType", 5, RegistryValueKind.DWord);
            k.SetValue("SocksHost", "127.0.0.1", RegistryValueKind.String);
            k.SetValue("SocksPort", port.ToString(), RegistryValueKind.String); // IDM stores every port as text
            k.SetValue("nProxyMode", ManualMode, RegistryValueKind.DWord);
            if (!already) { st.Idm.AppliedUtc = DateTime.UtcNow; st.Save(); }
            Log.Write($"IDM set to SOCKS5 127.0.0.1:{port}");
        }

        /// <summary>When the oldest running IDM started (UTC), or null if IDM is not running.</summary>
        public static DateTime? StartedUtc => Proc.StartedUtc("IDMan");

        /// <summary>Ends IDM (it has no quit command; it saves download progress as it goes) and starts it again.</summary>
        public static async Task<bool> KillAsync()
        {
            var procs = Process.GetProcessesByName("IDMan");
            foreach (var p in procs)
            {
                try { using var cts = new CancellationTokenSource(8000); p.Kill(); await p.WaitForExitAsync(cts.Token); } catch { }
                p.Dispose();
            }
            Proc.Invalidate();
            return !IsRunning;
        }

        /// <summary>
        /// Turns IDM's SOCKS proxy off. If the user had their own (non-NetSplit) SOCKS proxy before, that is put back instead.
        /// </summary>
        public static void Disable(AppState st)
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key, true);
            if (k == null) { st.Idm = null; st.Save(); return; }
            var b = st.Idm?.Values;
            bool ownProxyBefore = b != null && b.TryGetValue("bUseSocks", out var u) && u == "1" &&
                                  b.TryGetValue("SocksHost", out var h) && !string.IsNullOrEmpty(h) && h.Trim() != "127.0.0.1";
            if (ownProxyBefore)
            {
                foreach (var (n, v) in b!)
                {
                    if (v == null) { k.DeleteValue(n, false); continue; }
                    if (n is "SocksHost" or "SocksPort") k.SetValue(n, v, RegistryValueKind.String);
                    else if (int.TryParse(v, out var i)) k.SetValue(n, i, RegistryValueKind.DWord);
                }
                Log.Write("IDM proxy settings restored to the user's own SOCKS proxy");
            }
            else
            {
                if (k.GetValue("bUseSocks") != null) k.SetValue("bUseSocks", 0, RegistryValueKind.DWord);
                // Put IDM's proxy mode back to what it was (no-proxy / system / script), if NetSplit changed it.
                if (b != null && b.TryGetValue("nProxyMode", out var mode) && int.TryParse(mode, out var m) && m != ManualMode)
                    k.SetValue("nProxyMode", m, RegistryValueKind.DWord);
                // Older NetSplit builds wrote the port as a number, which IDM can't read: leave it as text.
                if (k.GetValue("SocksPort") is int oldPort) k.SetValue("SocksPort", oldPort.ToString(), RegistryValueKind.String);
                Log.Write("IDM SOCKS proxy turned off");
            }
            st.Idm = null;
            st.Save();
        }
    }

    /// <summary>
    /// Cheap process lookups. Process.GetProcesses / GetProcessesByName read every thread of every process
    /// (hundreds of objects per call); a Toolhelp snapshot of process entries only is a fraction of that.
    /// One snapshot is shared by all callers within 750 ms.
    /// </summary>
    public static class Proc
    {
        // Blittable (fixed buffer, no string marshalling): the entry is filled in place by the API.
        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct PROCESSENTRY32W
        {
            public uint dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            public fixed char szExeFile[260];
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll")] private static extern unsafe int Process32FirstW(IntPtr snap, PROCESSENTRY32W* e);
        [DllImport("kernel32.dll")] private static extern unsafe int Process32NextW(IntPtr snap, PROCESSENTRY32W* e);
        // pid -> name from the last snapshot, so unchanged processes don't allocate a new string every time.
        private static Dictionary<int, string> _names = new();
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr h, out long create, out long exit, out long kernel, out long user);

        private static readonly object Gate = new();
        private static (int pid, string name)[] _snap = Array.Empty<(int, string)>();
        private static long _snapAt;
        private static bool _snapValid;

        /// <summary>All running processes as (pid, name without ".exe"), at most 750 ms old.</summary>
        public static (int pid, string name)[] All()
        {
            lock (Gate)
            {
                long now = Environment.TickCount64;
                if (_snapValid && now - _snapAt < 750) return _snap;
                var list = new List<(int, string)>(Math.Max(64, _snap.Length + 16));
                var names = new Dictionary<int, string>(Math.Max(64, _snap.Length + 16));
                var h = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
                if (h != IntPtr.Zero && h != new IntPtr(-1))
                {
                    try
                    {
                        unsafe
                        {
                            PROCESSENTRY32W e;
                            e.dwSize = (uint)sizeof(PROCESSENTRY32W);
                            if (Process32FirstW(h, &e) != 0)
                                do
                                {
                                    var full = new ReadOnlySpan<char>(e.szExeFile, 260);
                                    int z = full.IndexOf('\0');
                                    var span = z < 0 ? full : full.Slice(0, z);
                                    if (span.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) span = span.Slice(0, span.Length - 4);
                                    int pid = (int)e.th32ProcessID;
                                    if (!_names.TryGetValue(pid, out var n) || !span.SequenceEqual(n)) n = span.ToString();
                                    names[pid] = n;
                                    list.Add((pid, n));
                                } while (Process32NextW(h, &e) != 0);
                        }
                    }
                    finally { CloseHandle(h); }
                }
                _names = names;
                _snap = list.ToArray();
                _snapAt = now;
                _snapValid = true;
                return _snap;
            }
        }

        /// <summary>Forget the cached snapshot (after starting or ending a process).</summary>
        public static void Invalidate() { lock (Gate) _snapValid = false; }

        /// <summary>Process ids with this name (no ".exe").</summary>
        public static List<int> Ids(string name)
        {
            var r = new List<int>();
            foreach (var (pid, n) in All()) if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) r.Add(pid);
            return r;
        }

        public static bool Running(string name)
        {
            foreach (var (_, n) in All()) if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Start time (UTC) of the oldest running process with this name, or null.</summary>
        public static DateTime? StartedUtc(string name)
        {
            DateTime? first = null;
            foreach (var pid in Ids(name))
            {
                var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
                if (h == IntPtr.Zero) continue;
                try
                {
                    if (GetProcessTimes(h, out long c, out _, out _, out _))
                    {
                        var t = DateTime.FromFileTimeUtc(c);
                        if (first == null || t < first) first = t;
                    }
                }
                finally { CloseHandle(h); }
            }
            return first;
        }
    }

    /// <summary>Latency of one link: TCP connect time to a public server, pinned to that link.</summary>
    public static class LinkProbe
    {
        private static readonly IPEndPoint[] Targets =
        {
            new(IPAddress.Parse("1.1.1.1"), 443),
            new(IPAddress.Parse("8.8.8.8"), 443),
        };

        public static async Task<double?> PingAsync(LinkBinding? b, int timeoutMs = 2000)
        {
            if (b == null) return null;
            foreach (var t in Targets)
            {
                using var s = Socks5Proxy.CreatePinned(b, AddressFamily.InterNetwork);
                try
                {
                    using var cts = new CancellationTokenSource(timeoutMs);
                    var sw = Stopwatch.StartNew();
                    await s.ConnectAsync(t, cts.Token);
                    return sw.Elapsed.TotalMilliseconds;
                }
                catch { }
            }
            return null;
        }
    }

    public sealed record FoundGame(string Name, string Exe, string Source);

    /// <summary>Finds installed Steam and Epic Games Store games.</summary>
    public static class Games
    {
        private static readonly string[] SkipExe =
            { "unins", "crash", "setup", "redist", "vcredist", "dxsetup", "dotnet", "installer", "launcherhelper", "report", "cefprocess", "helper", "easyanticheat", "be_service", "battleye", "ue4prereq", "ueprereq", "update" };

        private static readonly string[] SkipDirs =
            { @"\Redistributables\", @"\_CommonRedist\", @"\Redist\", @"\Installer\", @"\Installers\", @"\Support\", @"\DirectX\", @"\EasyAntiCheat\", @"\BattlEye\" };

        public static List<FoundGame> Find()
        {
            var list = new List<FoundGame>();
            try { list.AddRange(Steam()); } catch (Exception ex) { Log.Write("Steam scan: " + ex.Message); }
            try { list.AddRange(Epic()); } catch (Exception ex) { Log.Write("Epic scan: " + ex.Message); }
            return list.GroupBy(g => g.Exe, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                       .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static IEnumerable<FoundGame> Steam()
        {
            string? root;
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) root = k?.GetValue("SteamPath") as string;
            if (string.IsNullOrEmpty(root)) yield break;
            root = root.Replace('/', '\\');
            var libs = new List<string> { root };
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    libs.Add(m.Groups[1].Value.Replace("\\\\", "\\"));
            foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var apps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(apps)) continue;
                foreach (var acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
                {
                    var text = File.ReadAllText(acf);
                    var name = Regex.Match(text, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                    var dir = Regex.Match(text, "\"installdir\"\\s+\"([^\"]+)\"").Groups[1].Value;
                    if (name == "" || dir == "" || name.Contains("Redistributable") || name.StartsWith("Steamworks")) continue;
                    var exe = MainExe(Path.Combine(apps, "common", dir));
                    if (exe != null) yield return new FoundGame(name, exe, "Steam");
                }
            }
        }

        private static IEnumerable<FoundGame> Epic()
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
            if (!Directory.Exists(dir)) yield break;
            foreach (var f in Directory.GetFiles(dir, "*.item"))
            {
                FoundGame? g = null;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f));
                    var r = doc.RootElement;
                    var name = r.GetProperty("DisplayName").GetString() ?? "";
                    var loc = r.GetProperty("InstallLocation").GetString() ?? "";
                    var exe = r.TryGetProperty("LaunchExecutable", out var le) ? le.GetString() ?? "" : "";
                    var full = Path.Combine(loc, exe);
                    if (name != "" && exe != "" && File.Exists(full)) g = new FoundGame(name, full, "Epic");
                }
                catch { }
                if (g != null) yield return g;
            }
        }

        /// <summary>Best guess at a game's main .exe: the biggest one near the top of its folder.</summary>
        private static string? MainExe(string dir)
        {
            if (!Directory.Exists(dir)) return null;
            IEnumerable<string> Exes(string d, int depth)
            {
                string[] files = Array.Empty<string>(), dirs = Array.Empty<string>();
                try { files = Directory.GetFiles(d, "*.exe"); dirs = Directory.GetDirectories(d); } catch { }
                foreach (var x in files) yield return x;
                if (depth > 0)
                    foreach (var s in dirs)
                        foreach (var x in Exes(s, depth - 1)) yield return x;
            }
            return Exes(dir, 2)
                .Where(p => !SkipExe.Any(s => Path.GetFileName(p).Contains(s, StringComparison.OrdinalIgnoreCase)))
                .Where(p => !SkipDirs.Any(d => p.Contains(d, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(p => { try { return new FileInfo(p).Length; } catch { return 0; } })
                .FirstOrDefault();
        }
    }

    /// <summary>
    /// Per-process TCP traffic from Windows' extended TCP statistics (needs admin).
    /// Only established IPv4 connections of the given processes are measured.
    /// </summary>
    public sealed class AppTraffic
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RowPid { public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort, Pid; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Row { public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort; }

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

        [DllImport("iphlpapi.dll")]
        private static extern uint SetPerTcpConnectionEStats(ref Row row, int type, IntPtr rw, uint rwVer, uint rwSize, uint offset);

        [DllImport("iphlpapi.dll")]
        private static extern uint GetPerTcpConnectionEStats(ref Row row, int type, IntPtr rw, uint rwVer, uint rwSize,
            IntPtr ros, uint rosVer, uint rosSize, IntPtr rod, uint rodVer, uint rodSize);

        private const int TcpConnectionEstatsData = 1;
        private const int RodSize = 96;
        private readonly Dictionary<(uint, uint, uint, uint), (long rx, long tx)> _last = new();
        private readonly IntPtr _rod = Marshal.AllocHGlobal(RodSize);
        private readonly IntPtr _rw = Marshal.AllocHGlobal(8);

        /// <summary>Bytes moved (in + out) per process since the last call.</summary>
        public Dictionary<int, long> Sample(ICollection<int> pids)
        {
            var result = new Dictionary<int, long>();
            if (pids.Count == 0) { _last.Clear(); return result; }
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 4, 0);
            if (size <= 0) return result;
            var buf = Marshal.AllocHGlobal(size);
            var seen = new HashSet<(uint, uint, uint, uint)>();
            try
            {
                if (GetExtendedTcpTable(buf, ref size, false, 2, 4, 0) != 0) return result;
                int n = Marshal.ReadInt32(buf);
                int rowSize = Marshal.SizeOf<RowPid>();
                for (int i = 0; i < n; i++)
                {
                    var r = Marshal.PtrToStructure<RowPid>(buf + 4 + i * rowSize);
                    if (r.State != 5 || !pids.Contains((int)r.Pid)) continue; // 5 = established
                    var key = (r.LocalAddr, r.LocalPort, r.RemoteAddr, r.RemotePort);
                    seen.Add(key);
                    var row = new Row { State = r.State, LocalAddr = r.LocalAddr, LocalPort = r.LocalPort, RemoteAddr = r.RemoteAddr, RemotePort = r.RemotePort };
                    if (!_last.ContainsKey(key))
                    {
                        Marshal.WriteByte(_rw, 1); // EnableCollection = TRUE
                        SetPerTcpConnectionEStats(ref row, TcpConnectionEstatsData, _rw, 0, 1, 0);
                    }
                    if (GetPerTcpConnectionEStats(ref row, TcpConnectionEstatsData, IntPtr.Zero, 0, 0, IntPtr.Zero, 0, 0, _rod, 0, RodSize) != 0)
                        continue;
                    long tx = Marshal.ReadInt64(_rod, 0);   // DataBytesOut
                    long rx = Marshal.ReadInt64(_rod, 16);  // DataBytesIn
                    if (_last.TryGetValue(key, out var prev))
                    {
                        long d = Math.Max(0, rx - prev.rx) + Math.Max(0, tx - prev.tx);
                        result[(int)r.Pid] = result.GetValueOrDefault((int)r.Pid) + d;
                    }
                    _last[key] = (rx, tx);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            foreach (var k in _last.Keys.Where(k => !seen.Contains(k)).ToList()) _last.Remove(k);
            return result;
        }
    }

    public static class Win32
    {
        /// <summary>True when NetSplit runs as administrator (needed for GoodbyeDPI, DNS and metrics).</summary>
        public static bool IsElevated { get; } = CheckElevated();

        private static bool CheckElevated()
        {
            try
            {
                using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        /// <summary>Starts this exe again as administrator (UAC prompt). False if the user said no.</summary>
        public static bool StartElevated(string args)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = true, Verb = "runas" })?.Dispose();
                return true;
            }
            catch { return false; }
        }

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int state);

        [DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

        /// <summary>True while a full-screen game / app (or presentation mode) is in front.</summary>
        public static bool FullScreenAppRunning()
        {
            try
            {
                if (SHQueryUserNotificationState(out int s) != 0) return false;
                return s is 2 or 3 or 4; // busy (full-screen app), D3D full-screen, presentation mode
            }
            catch { return false; }
        }

        /// <summary>Gives unused memory back to Windows (called when NetSplit goes to the tray).</summary>
        public static void TrimMemory()
        {
            try
            {
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                GC.WaitForPendingFinalizers();
                using var p = Process.GetCurrentProcess();
                SetProcessWorkingSetSize(p.Handle, (IntPtr)(-1), (IntPtr)(-1));
            }
            catch { }
        }

        /// <summary>Target of a .lnk shortcut, or null.</summary>
        public static string? ResolveShortcut(string lnk)
        {
            try
            {
                var t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return null;
                dynamic sh = Activator.CreateInstance(t)!;
                try
                {
                    dynamic sc = sh.CreateShortcut(lnk);
                    string target = sc.TargetPath;
                    return string.IsNullOrWhiteSpace(target) ? null : target;
                }
                finally { Marshal.FinalReleaseComObject(sh); }
            }
            catch { return null; }
        }

        /// <summary>ForceBindIP in its usual install folders.</summary>
        public static string? FindForceBindIp()
        {
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Store.ToolsDir,
            };
            foreach (var r in roots.Where(r => !string.IsNullOrEmpty(r)))
            {
                foreach (var sub in new[] { "ForceBindIP", "" })
                {
                    var p = Path.Combine(r, sub, "ForceBindIP.exe");
                    if (File.Exists(p)) return p;
                    var p64 = Path.Combine(r, sub, "ForceBindIP64.exe");
                    if (File.Exists(p64)) return p64;
                }
            }
            return null;
        }
    }
}
