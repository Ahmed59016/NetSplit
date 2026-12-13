using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace NetSplit.Core
{
    /// <summary>What NetSplit changed for Air Explorer, so it can be put back exactly.</summary>
    public sealed class AirBackup
    {
        /// <summary>Original values of the managed keys in airexplorer.xml (null = key was not there).</summary>
        public Dictionary<string, string?> Xml { get; set; } = new();
        /// <summary>Original Windows proxy values (Internet Settings), null = value was not there.</summary>
        public Dictionary<string, string?> Inet { get; set; } = new();
        public bool XmlApplied { get; set; }
        public bool InetApplied { get; set; }
        /// <summary>When the proxy script was set. An Air Explorer started before this ignores it.</summary>
        public DateTime PacAppliedUtc { get; set; }
    }

    /// <summary>
    /// Air Explorer has no proxy setting of its own: it uses the Windows proxy configuration. NetSplit points
    /// Windows at a small proxy script (PAC) served by Boost that sends only cloud-storage hosts through Boost
    /// ("PROXY 127.0.0.1:port; DIRECT", so they still work if NetSplit is closed) and everything else direct.
    /// Simultaneous transfers and parallel segments are set in %APPDATA%\AirExplorer\airexplorer.xml.
    /// Air Explorer rewrites that file when it exits, so it is only edited while Air Explorer is closed.
    /// </summary>
    public static class AirExplorerConfig
    {
        public const string PacPath = "/netsplit.pac";
        private const string InetKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        private static readonly string[] InetNames = { "AutoConfigURL", "ProxyEnable", "ProxyServer" };
        private static readonly string[] TransferKeys = { "SimultaneousDownloads", "SimultaneousDownloadsLarge", "SimultaneousUploads", "SimultaneousUploadsLarge" };
        private const string ChunksKey = "EnableParallelChunks";

        /// <summary>Cloud storage services Air Explorer talks to. Only these go through Boost.</summary>
        public static readonly string[] CloudHosts =
        {
            "googleapis.com", "googleusercontent.com", "drive.google.com", "docs.google.com",
            "dropbox.com", "dropboxapi.com", "dropboxusercontent.com",
            "onedrive.live.com", "1drv.com", "1drv.ms", "storage.live.com", "api.onedrive.com", "graph.microsoft.com", "sharepoint.com", "files.1drv.com",
            "box.com", "boxcloud.com", "mega.nz", "mega.co.nz", "mega.io", "pcloud.com", "pcloud.link",
            "yandex.net", "disk.yandex.com", "disk.yandex.ru", "cloud.mail.ru", "mediafire.com", "4shared.com",
            "amazonaws.com", "wasabisys.com", "backblazeb2.com", "blob.core.windows.net", "digitaloceanspaces.com",
            "icloud.com", "icloud-content.com", "opendrive.com", "hidrive.strato.com", "koofr.net",
        };

        public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AirExplorer");
        /// <summary>Self-test only: work on a copy instead of the real settings file.</summary>
        public static string? XmlPathOverride { get; set; }
        public static string XmlPath => XmlPathOverride ?? Path.Combine(Dir, "airexplorer.xml");

        public static string? ExePath
        {
            get
            {
                foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
                {
                    var p = Path.Combine(root, "AirExplorer", "AirExplorer.exe");
                    if (File.Exists(p)) return p;
                }
                return null;
            }
        }

        public static bool Installed => File.Exists(XmlPath) || ExePath != null;

        public static bool IsRunning => Proc.Running("AirExplorer");

        public static string PacUrl(int port) => $"http://127.0.0.1:{port}{PacPath}";

        public static string PacScript(int port)
        {
            var sb = new StringBuilder();
            sb.Append("// NetSplit Boost: cloud storage uses both links, everything else is direct.\n");
            sb.Append("function FindProxyForURL(url, host) {\n  host = host.toLowerCase();\n  var d = [");
            sb.Append(string.Join(",", CloudHosts.Select(h => "\"" + h + "\"")));
            sb.Append("];\n  for (var i = 0; i < d.length; i++)\n");
            sb.Append("    if (host == d[i] || dnsDomainIs(host, \".\" + d[i])) return \"PROXY 127.0.0.1:").Append(port).Append("; DIRECT\";\n");
            sb.Append("  return \"DIRECT\";\n}\n");
            return sb.ToString();
        }

        // ---------- Windows proxy (PAC) ----------

        /// <summary>A proxy the user (or a VPN/company) already set up. NetSplit leaves it alone.</summary>
        public static string? ForeignProxy(int port)
        {
            using var k = Registry.CurrentUser.OpenSubKey(InetKey);
            if (k == null) return null;
            var pac = k.GetValue("AutoConfigURL") as string;
            if (!string.IsNullOrWhiteSpace(pac) && !pac.Equals(PacUrl(port), StringComparison.OrdinalIgnoreCase) && !pac.Contains(PacPath))
                return "proxy script " + pac;
            if (k.GetValue("ProxyEnable") is int en && en == 1 && k.GetValue("ProxyServer") is string srv && !string.IsNullOrWhiteSpace(srv))
                return "proxy server " + srv;
            return null;
        }

        public static bool PacActive(int port)
        {
            using var k = Registry.CurrentUser.OpenSubKey(InetKey);
            return k?.GetValue("AutoConfigURL") is string s && s.Equals(PacUrl(port), StringComparison.OrdinalIgnoreCase);
        }

        public static void ApplyPac(int port, AirBackup b)
        {
            using var k = Registry.CurrentUser.CreateSubKey(InetKey, true);
            if (!b.InetApplied)
            {
                b.Inet.Clear();
                foreach (var n in InetNames) b.Inet[n] = k.GetValue(n)?.ToString();
            }
            k.SetValue("AutoConfigURL", PacUrl(port), RegistryValueKind.String);
            b.InetApplied = true;
            Notify();
            Log.Write($"Windows proxy script set to {PacUrl(port)} (Air Explorer Boost)");
        }

        public static void RestorePac(AirBackup b)
        {
            if (!b.InetApplied) return;
            using var k = Registry.CurrentUser.CreateSubKey(InetKey, true);
            var orig = b.Inet.GetValueOrDefault("AutoConfigURL");
            var cur = k.GetValue("AutoConfigURL") as string;
            // Only undo our own script; if something else changed it since, leave that alone.
            if (cur == null || cur.Contains(PacPath))
            {
                if (orig == null) k.DeleteValue("AutoConfigURL", false);
                else k.SetValue("AutoConfigURL", orig, RegistryValueKind.String);
            }
            b.InetApplied = false;
            Notify();
            Log.Write("Windows proxy script removed (Air Explorer Boost off)");
        }

        [DllImport("wininet.dll", SetLastError = true)]
        private static extern bool InternetSetOption(IntPtr h, int option, IntPtr buffer, int len);

        public static void NotifyInet() => Notify();

        private static void Notify()
        {
            try
            {
                InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0); // INTERNET_OPTION_SETTINGS_CHANGED
                InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0); // INTERNET_OPTION_REFRESH
            }
            catch { }
        }

        // ---------- airexplorer.xml ----------

        /// <summary>Current transfers / parallel-segments values as Air Explorer has them saved.</summary>
        public static (int downloads, bool chunks)? ReadTransfers()
        {
            try
            {
                var props = Load(out _);
                if (props == null) return null;
                int.TryParse(Get(props, "SimultaneousDownloads")?.Attribute("value")?.Value, out var d);
                bool.TryParse(Get(props, ChunksKey)?.Attribute("value")?.Value, out var c);
                return (d, c);
            }
            catch { return null; }
        }

        public static bool TransfersApplied(int transfers)
        {
            var r = ReadTransfers();
            return r is { } v && v.downloads == transfers && v.chunks;
        }

        /// <summary>Writes the boosted transfer settings. Call only while Air Explorer is closed.</summary>
        public static void ApplyTransfers(int transfers, AirBackup b)
        {
            var props = Load(out var doc) ?? throw new InvalidOperationException("Air Explorer's settings file was not found.");
            if (!b.XmlApplied && b.Xml.Count == 0)
                foreach (var key in TransferKeys.Append(ChunksKey))
                    b.Xml[key] = Get(props, key)?.Attribute("value")?.Value;
            foreach (var key in TransferKeys) Put(props, key, transfers.ToString(), "int");
            Put(props, ChunksKey, "True", "bool");
            Save(doc!);
            b.XmlApplied = true;
            Log.Write($"Air Explorer set to {transfers} simultaneous transfers with parallel segments");
        }

        /// <summary>Puts the user's own transfer settings back. Call only while Air Explorer is closed.</summary>
        public static void RestoreTransfers(AirBackup b)
        {
            if (b.Xml.Count == 0) { b.XmlApplied = false; return; }
            var props = Load(out var doc);
            if (props != null)
            {
                foreach (var (key, val) in b.Xml)
                {
                    if (val == null) Get(props, key)?.Remove();
                    else Put(props, key, val, key == ChunksKey ? "bool" : "int");
                }
                Save(doc!);
            }
            b.XmlApplied = false;
            Log.Write("Air Explorer transfer settings restored");
        }

        private static XElement? Load(out XDocument? doc)
        {
            doc = null;
            if (!File.Exists(XmlPath)) return null;
            doc = XDocument.Load(XmlPath, LoadOptions.PreserveWhitespace);
            return doc.Root?.Element("properties");
        }

        private static XElement? Get(XElement props, string key) =>
            props.Elements("property").FirstOrDefault(p => (string?)p.Attribute("key") == key);

        private static void Put(XElement props, string key, string value, string type)
        {
            var e = Get(props, key);
            if (e == null)
            {
                e = new XElement("property", new XAttribute("key", key), new XAttribute("value", value), new XAttribute("type", type));
                props.Add(new XText("  "), e, new XText("\n  "));
            }
            else e.SetAttributeValue("value", value);
        }

        private static void Save(XDocument doc)
        {
            var tmp = XmlPath + ".netsplit.tmp";
            var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false };
            using (var w = XmlWriter.Create(tmp, settings)) doc.Save(w);
            var bak = Path.Combine(Store.Dir, "airexplorer.xml.bak");
            try { if (XmlPathOverride == null && !File.Exists(bak)) File.Copy(XmlPath, bak); } catch { }
            File.Copy(tmp, XmlPath, true);
            File.Delete(tmp);
        }
    }
}
