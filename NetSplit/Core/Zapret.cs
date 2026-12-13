using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace NetSplit.Core
{
    /// <summary>Microsoft Defender removed or blocked a file NetSplit was downloading.</summary>
    public sealed class DefenderBlockedException : Exception
    {
        public string Folder { get; }
        public DefenderBlockedException(string folder, Exception inner)
            : base("Microsoft Defender blocked the Zapret download.", inner) => Folder = folder;
    }

    /// <summary>
    /// Zapret (github.com/bol-van/zapret): its Windows engine winws.exe, set up by NetSplit.
    /// Only binaries\windows-x86_64 is kept, and each file is checked against the release's sha256sum.txt.
    /// </summary>
    public static class Zapret
    {
        public const string Repo = "bol-van/zapret";
        public static string Dir => Path.Combine(Store.ToolsDir, "zapret");

        /// <summary>
        /// Sites Zapret works on. Zapret only touches these and leaves every other site alone; it adds a site by
        /// itself when it sees its connections being blocked (--hostlist-auto). Kept outside the install folder.
        /// </summary>
        public static string ListPath => Path.Combine(Store.Dir, "zapret-sites.txt");

        public static void EnsureList()
        {
            Directory.CreateDirectory(Store.Dir);
            if (!File.Exists(ListPath)) File.WriteAllText(ListPath, "");
        }

        public static List<string> ReadList()
        {
            try { return File.Exists(ListPath) ? File.ReadAllLines(ListPath).Select(Clean).Where(s => s.Length > 0).Distinct().OrderBy(s => s).ToList() : new(); }
            catch { return new(); }
        }

        public static void WriteList(IEnumerable<string> hosts)
        {
            EnsureList();
            File.WriteAllLines(ListPath, hosts.Select(Clean).Where(s => s.Length > 0).Distinct().OrderBy(s => s));
        }

        /// <summary>"https://www.Site.com/x" → "site.com" (a site in the list also covers its subdomains).</summary>
        public static string Clean(string s)
        {
            s = (s ?? "").Trim().ToLowerInvariant();
            if (s.StartsWith("#")) return "";
            if (s.Contains("://")) s = s[(s.IndexOf("://") + 3)..];
            s = s.Split('/', '?', '#', ':', ' ')[0].Trim('.');
            if (s.StartsWith("www.")) s = s[4..];
            return s.Contains('.') && s.All(c => char.IsLetterOrDigit(c) || c is '.' or '-') ? s : "";
        }

        /// <summary>Preset winws options. Only sites in the list are touched; new blocked sites are learned automatically.</summary>
        public static string Args(string mode)
        {
            EnsureList();
            string list = $"--hostlist-auto=\"{ListPath}\" --hostlist-auto-fail-threshold=1 --hostlist-auto-fail-time=60 --hostlist-auto-retrans-threshold=3";
            string strategy = mode switch
            {
                "Compatible" => "--dpi-desync=multisplit --dpi-desync-split-pos=1,midsld",
                "Light" => "--dpi-desync=multisplit --dpi-desync-split-pos=2",
                _ => "--dpi-desync=fake,multidisorder --dpi-desync-split-pos=1,midsld --dpi-desync-repeats=6 --dpi-desync-fooling=badseq,md5sig",
            };
            return $"--wf-tcp=80,443 --filter-tcp=80,443 {list} {strategy}";
        }

        public static string? FindInstalled()
        {
            try
            {
                if (!Directory.Exists(Dir)) return null;
                return Directory.GetFiles(Dir, "winws.exe", SearchOption.AllDirectories)
                                .FirstOrDefault(p => File.Exists(Path.Combine(Path.GetDirectoryName(p)!, "WinDivert64.sys")));
            }
            catch { return null; }
        }

        private static string Hash(string file)
        {
            using var fs = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }

        // ERROR_VIRUS_INFECTED (225) / ERROR_VIRUS_DELETED (226)
        private static bool IsDefender(Exception ex) =>
            ex is IOException or UnauthorizedAccessException &&
            ((ex.HResult & 0xFFFF) is 225 or 226 || ex.Message.Contains("virus", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("unwanted software", StringComparison.OrdinalIgnoreCase));

        /// <summary>Downloads the latest Zapret release, keeps the 64-bit Windows engine, verifies it, returns winws.exe.</summary>
        public static async Task<string> DownloadAsync(Action<string> progress)
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NetSplit/3.0");
            progress("Looking up the latest Zapret release…");
            var json = await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest");
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            string? zipUrl = null, sumUrl = null;
            foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var n = a.GetProperty("name").GetString() ?? "";
                var u = a.GetProperty("browser_download_url").GetString();
                if (n.Equals($"zapret-{tag}.zip", StringComparison.OrdinalIgnoreCase)) zipUrl = u;
                else if (n.Equals("sha256sum.txt", StringComparison.OrdinalIgnoreCase)) sumUrl = u;
            }
            string prefix = $"https://github.com/{Repo}/releases/";
            if (zipUrl == null || !zipUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Could not find the Zapret download on GitHub.");
            if (sumUrl == null || !sumUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The Zapret release has no checksum list, so NetSplit won't install it.");

            // sha256sum.txt lines: "<hash>  zapret-vX/binaries/windows-x86_64/winws.exe"
            var sums = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in (await http.GetStringAsync(sumUrl)).Split('\n'))
            {
                var parts = line.Trim().Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[1].Contains("/binaries/windows-x86_64/")) sums[Path.GetFileName(parts[1].Trim())] = parts[0].ToLowerInvariant();
            }
            if (!sums.ContainsKey("winws.exe")) throw new InvalidOperationException("The Zapret checksum list has no Windows engine.");

            Directory.CreateDirectory(Dir);
            var zip = Path.Combine(Dir, $"zapret-{tag}.zip");
            var target = Path.Combine(Dir, tag);
            try
            {
                progress($"Downloading Zapret {tag}…");
                await using (var s = await http.GetStreamAsync(zipUrl))
                await using (var f = File.Create(zip))
                    await s.CopyToAsync(f);

                progress("Checking and unpacking the Windows engine…");
                // Never wipe the folder: once Zapret has run, Windows keeps the WinDivert driver loaded and its
                // WinDivert64.sys locked. Files that already match the release are kept; only the rest are written.
                Directory.CreateDirectory(target);
                int n = 0;
                using (var z = ZipFile.OpenRead(zip))
                {
                    foreach (var e in z.Entries.Where(e => e.FullName.Contains("/binaries/windows-x86_64/") && e.Name.Length > 0))
                    {
                        if (!sums.TryGetValue(e.Name, out var want)) continue; // only files the release lists
                        var dest = Path.Combine(target, e.Name);
                        if (File.Exists(dest) && Hash(dest) == want) { n++; continue; }
                        var tmp = dest + ".new";
                        e.ExtractToFile(tmp, true);
                        if (Hash(tmp) != want)
                        {
                            File.Delete(tmp);
                            throw new InvalidOperationException($"{e.Name} doesn't match the release checksum, so it was not installed.");
                        }
                        try { File.Move(tmp, dest, true); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            File.Delete(tmp);
                            throw new InvalidOperationException($"{e.Name} is in use. Turn Unblock off (or restart Windows) and press Download again.", ex);
                        }
                        n++;
                    }
                }
                var exe = Path.Combine(target, "winws.exe");
                if (!File.Exists(exe) || !File.Exists(Path.Combine(target, "WinDivert64.sys")))
                    throw new FileNotFoundException("The download did not contain the Windows engine (winws.exe).");
                Log.Write($"Zapret {tag} installed to {target} ({n} files, checksums OK)");
                return exe;
            }
            catch (Exception ex) when (IsDefender(ex) || ex.InnerException is { } i && IsDefender(i))
            {
                Log.Write("Zapret download blocked by Microsoft Defender: " + ex.Message);
                throw new DefenderBlockedException(Dir, ex);
            }
            finally
            {
                try { if (File.Exists(zip)) File.Delete(zip); } catch { }
            }
        }

        /// <summary>Lets Microsoft Defender leave NetSplit's Zapret folder alone (only that folder). Needs admin.</summary>
        public static async Task AllowInDefenderAsync()
        {
            Directory.CreateDirectory(Dir);
            var r = await Shell.PowerShellAsync($"Add-MpPreference -ExclusionPath {Shell.Q(Dir)}; (Get-MpPreference).ExclusionPath -contains {Shell.Q(Dir)}");
            if (!r.Contains("True")) throw new InvalidOperationException("Defender didn't accept the exclusion (it may be managed by your organization, or Tamper Protection blocks it).");
            Log.Write("Defender exclusion added for " + Dir);
        }

        public static async Task RemoveDefenderExclusionAsync()
        {
            await Shell.PowerShellAsync($"Remove-MpPreference -ExclusionPath {Shell.Q(Dir)}");
            Log.Write("Defender exclusion removed for " + Dir);
        }
    }
}
