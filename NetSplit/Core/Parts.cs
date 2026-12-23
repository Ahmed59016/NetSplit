using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

namespace NetSplit.Core
{
    /// <summary>
    /// The files NetSplit needs besides its own exe, and how to get each one back when it is missing or damaged.
    ///
    ///   WinDivert 2.2.2   speed limits              shipped with NetSplit, else github.com/basil00/WinDivert
    ///   GoodbyeDPI 0.2.2  Unblock                   shipped with NetSplit, else github.com/ValdikSS/GoodbyeDPI
    ///   ForceBindIP 1.32  Launch on LAN / Wi-Fi     r1ch.net (freeware, so it isn't shipped)
    ///   Visual C++        ForceBindIP needs it      Microsoft (signature checked)
    ///
    /// Downloads are pinned to one version and every file is checked against a known SHA-256 before it is used.
    /// </summary>
    public static class Parts
    {
        private const string WinDivertUrl = "https://github.com/basil00/WinDivert/releases/download/v2.2.2/WinDivert-2.2.2-A.zip";
        private const string GoodbyeUrl = "https://github.com/ValdikSS/GoodbyeDPI/releases/download/0.2.2/goodbyedpi-0.2.2.zip";
        private const string ForceBindUrl = "https://r1ch.net/assets/forcebindip/ForceBindIP-1.32.zip";

        private static readonly Dictionary<string, string> WinDivertFiles = new()
        {
            ["WinDivert.dll"] = "c1e060ee19444a259b2162f8af0f3fe8c4428a1c6f694dce20de194ac8d7d9a2",
            ["WinDivert64.sys"] = "8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2",
        };

        // GoodbyeDPI 0.2.2 has its own, older WinDivert (1.4). It can't run speed limits, so the two never mix.
        private static readonly Dictionary<string, string> GoodbyeFiles = new()
        {
            ["goodbyedpi.exe"] = "331ac6c1d22ba5a0a217f3f27d0d823051869cafc8b8ef7f2002fa2accebc74e",
            ["WinDivert.dll"] = "a97859785a2df1d4462e7d48d33ccbd89fedd40dac4970f4afd89e63f59ee1ec",
            ["WinDivert64.sys"] = "53ab28ec00be6e6f8aefa9ee76fc2735e94d7f3f9dbc06eb2b7ac8cd3084a6af",
        };

        private static readonly Dictionary<string, string> ForceBindFiles = new()
        {
            ["ForceBindIP.exe"] = "920678ee507ac8aee6f26a9137f208c48e3af9eb5aedc22aaa9b8e92d77b935e",
            ["ForceBindIP64.exe"] = "7deccb2683741ecda2246f268553d2f4c9427006746eb5b232f743d8ada063e9",
            ["BindIP.dll"] = "51921aa88f6b872d35b6e495ac1898cd731296a2745755300e240c8cf678dae4",
            ["BindIP64.dll"] = "10e347eebe0cc17897d5a72f7a061d23a81dfe3ea2205f534dc2ff15b43a3438",
        };

        /// <summary>Copies that come with NetSplit (next to NetSplit.exe).</summary>
        private static string Shipped(string name) => Path.Combine(AppContext.BaseDirectory, "tools", name);

        // ---------- checks ----------

        private static readonly ConcurrentDictionary<string, (long len, DateTime at, string hash)> Seen = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>SHA-256 of a file; read again only when its size or date changed.</summary>
        private static string? Hash(string file)
        {
            try
            {
                var fi = new FileInfo(file);
                if (!fi.Exists) return null;
                if (Seen.TryGetValue(file, out var s) && s.len == fi.Length && s.at == fi.LastWriteTimeUtc) return s.hash;
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var h = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
                Seen[file] = (fi.Length, fi.LastWriteTimeUtc, h);
                return h;
            }
            catch { return null; }
        }

        private static bool Good(string dir, Dictionary<string, string> files) => files.All(f => Hash(Path.Combine(dir, f.Key)) == f.Value);

        // ---------- WinDivert (speed limits) ----------

        public static string WinDivertDir => Path.Combine(Store.ToolsDir, "windivert");

        /// <summary>
        /// Folder with the right WinDivert version, or null. A missing, damaged or wrong-version copy is replaced
        /// from the one shipped with NetSplit (or from Zapret, which uses the same version). No internet needed.
        /// </summary>
        public static string? FindWinDivert()
        {
            if (Good(WinDivertDir, WinDivertFiles)) return WinDivertDir;
            var sources = new List<string> { Shipped("windivert") };
            try
            {
                var z = Zapret.Dir;
                if (Directory.Exists(z)) sources.AddRange(Directory.GetFiles(z, "WinDivert.dll", SearchOption.AllDirectories).Select(f => Path.GetDirectoryName(f)!));
            }
            catch { }
            foreach (var src in sources)
            {
                if (!Good(src, WinDivertFiles)) continue;
                try
                {
                    Directory.CreateDirectory(WinDivertDir);
                    foreach (var f in WinDivertFiles.Keys) File.Copy(Path.Combine(src, f), Path.Combine(WinDivertDir, f), true);
                    Log.Write("Speed limit driver restored from " + src);
                    if (Good(WinDivertDir, WinDivertFiles)) return WinDivertDir;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                return src; // our copy is in use or can't be written: use the source as it is
            }
            return null;
        }

        // ---------- GoodbyeDPI ----------

        /// <summary>True if this goodbyedpi.exe can start: its WinDivert files are still next to it.</summary>
        public static bool GoodbyeReady(string? exe)
        {
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return false;
            var d = Path.GetDirectoryName(exe)!;
            return File.Exists(Path.Combine(d, "WinDivert.dll")) && File.Exists(Path.Combine(d, "WinDivert64.sys"));
        }

        private static string GoodbyeDir => Path.Combine(Store.ToolsDir, "goodbyedpi", "goodbyedpi-0.2.2", "x86_64");

        public static string? FindGoodbye()
        {
            foreach (var d in new[] { Shipped("goodbyedpi"), GoodbyeDir })
                if (Good(d, GoodbyeFiles)) return Path.Combine(d, "goodbyedpi.exe");
            return null;
        }

        public static async Task<string> GetGoodbyeAsync(Action<string> progress)
        {
            if (FindGoodbye() is { } have) return have;
            await FetchAsync("GoodbyeDPI", GoodbyeUrl, "/x86_64/", GoodbyeDir, GoodbyeFiles, progress);
            return Path.Combine(GoodbyeDir, "goodbyedpi.exe");
        }

        // ---------- ForceBindIP + Visual C++ runtime ----------

        private static string ForceBindDir => Path.Combine(Store.ToolsDir, "ForceBindIP");

        /// <summary>ForceBindIP can't start without VCRUNTIME140.dll, for 32-bit and 64-bit apps.</summary>
        public static bool HasVcRuntime
        {
            get
            {
                var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                return File.Exists(Path.Combine(win, "System32", "vcruntime140.dll")) && File.Exists(Path.Combine(win, "SysWOW64", "vcruntime140.dll"));
            }
        }

        public static bool ForceBindReady(string? exe)
        {
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return false;
            var d = Path.GetDirectoryName(exe)!;
            return File.Exists(Path.Combine(d, "BindIP.dll")) && File.Exists(Path.Combine(d, "BindIP64.dll"));
        }

        public static async Task<string> GetForceBindAsync(Action<string> progress, bool ownCopy = false)
        {
            if (!ownCopy && Win32.FindForceBindIp() is { } have && ForceBindReady(have)) return have;
            await FetchAsync("ForceBindIP", ForceBindUrl, "", ForceBindDir, ForceBindFiles, progress);
            return Path.Combine(ForceBindDir, "ForceBindIP.exe");
        }

        public static async Task GetVcRuntimeAsync(Action<string> progress)
        {
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            foreach (var (arch, folder) in new[] { ("x64", "System32"), ("x86", "SysWOW64") })
            {
                if (File.Exists(Path.Combine(win, folder, "vcruntime140.dll"))) continue;
                if (!Win32.IsElevated) throw new InvalidOperationException("installing it needs admin rights");
                progress($"Downloading the Visual C++ runtime ({arch}) from Microsoft…");
                Directory.CreateDirectory(Store.ToolsDir);
                var file = Path.Combine(Store.ToolsDir, $"vc_redist.{arch}.exe");
                try
                {
                    await DownloadAsync($"https://aka.ms/vs/17/release/vc_redist.{arch}.exe", file);
                    // Kept open for reading while it is checked and started, so nothing can swap the file in between.
                    using var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (!Trust.IsSignedByMicrosoft(file)) throw new InvalidOperationException("the download isn't signed by Microsoft, so it was not run");
                    progress($"Installing the Visual C++ runtime ({arch})…");
                    var r = await Shell.RunAsync(file, "/install /quiet /norestart", 300_000);
                    if (r.ExitCode is not (0 or 1638 or 3010 or 1641)) throw new InvalidOperationException($"Microsoft's installer stopped with code {r.ExitCode}");
                    Log.Write($"Visual C++ runtime {arch} installed (code {r.ExitCode})");
                }
                finally { try { File.Delete(file); } catch { } }
            }
        }

        // ---------- everything at once ----------

        public static async Task GetWinDivertAsync(Action<string> progress)
        {
            if (FindWinDivert() != null) return;
            await FetchAsync("the speed limit driver (WinDivert)", WinDivertUrl, "/x64/", WinDivertDir, WinDivertFiles, progress);
        }

        /// <summary>Gets every missing part. One failure doesn't stop the others; returns the problems as text.</summary>
        public static async Task<List<string>> RepairAsync(Action<string> progress)
        {
            var errors = new List<string>();
            foreach (var (name, get) in new (string, Func<Task>)[]
            {
                ("Speed limit driver", () => GetWinDivertAsync(progress)),
                ("GoodbyeDPI", () => GetGoodbyeAsync(progress)),
                ("ForceBindIP", () => GetForceBindAsync(progress)),
                ("Visual C++ runtime", () => GetVcRuntimeAsync(progress)),
            })
            {
                try { await get(); }
                catch (Exception ex)
                {
                    Log.Write($"Repair, {name}: {ex}");
                    errors.Add($"{name}: {Explain(ex)}");
                }
            }
            return errors;
        }

        private static string Explain(Exception ex) => ex switch
        {
            HttpRequestException => "couldn't download it (check the internet connection)",
            TaskCanceledException => "the download took too long",
            _ when (ex.HResult & 0xFFFF) is 225 or 226 => "your antivirus blocked it",
            _ => ex.Message,
        };

        // ---------- download helpers ----------

        private static async Task DownloadAsync(string url, string file)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NetSplit/3.2");
            using var r = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            r.EnsureSuccessStatusCode();
            await using var s = await r.Content.ReadAsStreamAsync();
            await using var f = File.Create(file);
            await s.CopyToAsync(f);
        }

        /// <summary>Downloads a zip and installs only the listed files, each checked against its SHA-256.</summary>
        private static async Task FetchAsync(string name, string url, string folderInZip, string dir, Dictionary<string, string> files, Action<string> progress)
        {
            progress($"Downloading {name}…");
            Directory.CreateDirectory(dir);
            var zip = Path.Combine(dir, "download.tmp");
            try
            {
                await DownloadAsync(url, zip);
                using var z = ZipFile.OpenRead(zip);
                foreach (var (file, want) in files)
                {
                    var dest = Path.Combine(dir, file);
                    if (Hash(dest) == want) continue; // fine already (and maybe in use)
                    var e = z.Entries.FirstOrDefault(x => x.Name.Equals(file, StringComparison.OrdinalIgnoreCase) && x.FullName.Contains(folderInZip, StringComparison.OrdinalIgnoreCase))
                            ?? throw new InvalidOperationException($"{file} isn't in the download");
                    var tmp = dest + ".new";
                    try
                    {
                        e.ExtractToFile(tmp, true);
                        if (Hash(tmp) != want) throw new InvalidOperationException($"{file} doesn't match the known version (or your antivirus changed it), so it was not installed");
                        File.Move(tmp, dest, true);
                    }
                    finally { try { File.Delete(tmp); } catch { } }
                }
                if (!Good(dir, files)) throw new InvalidOperationException("the files disappeared right after installing. Your antivirus probably removed them");
                Log.Write($"{name} downloaded to {dir} (checksums OK)");
            }
            finally { try { File.Delete(zip); } catch { } }
        }
    }

    /// <summary>Asks Windows whether a file has a valid Microsoft signature.</summary>
    internal static class Trust
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FileInfoW { public int Size; public string Path; public IntPtr File; public IntPtr Subject; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TrustData
        {
            public int Size; public IntPtr Policy, Sip; public int Ui, Revocation, Union; public IntPtr File; public int State;
            public IntPtr StateData, Url; public int Flags, UiContext; public IntPtr SignatureSettings;
        }

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref TrustData data);

        public static bool IsSignedByMicrosoft(string file)
        {
            var p = Marshal.AllocHGlobal(Marshal.SizeOf<FileInfoW>());
            try
            {
                Marshal.StructureToPtr(new FileInfoW { Size = Marshal.SizeOf<FileInfoW>(), Path = file }, p, false);
                var d = new TrustData { Size = Marshal.SizeOf<TrustData>(), Ui = 2, Union = 1, File = p, Flags = 0x10 };
                var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
                if (WinVerifyTrust(new IntPtr(-1), ref action, ref d) != 0) return false;
            }
            finally { Marshal.DestroyStructure<FileInfoW>(p); Marshal.FreeHGlobal(p); }
            try
            {
#pragma warning disable SYSLIB0057
                return X509Certificate.CreateFromSignedFile(file).Subject.Contains("O=Microsoft Corporation");
#pragma warning restore SYSLIB0057
            }
            catch { return false; }
        }
    }
}
