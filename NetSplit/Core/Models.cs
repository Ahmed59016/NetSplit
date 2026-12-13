using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetSplit.Core
{
    public enum Link { Lan, Wifi }

    public enum DefaultRoute { Automatic, Lan, Wifi }

    /// <summary>An app the user launches through ForceBindIP.</summary>
    public sealed class AppEntry : INotifyPropertyChanged
    {
        private Link _link = Link.Lan;
        private string _liveSpeed = "—";
        private double[] _spark = new double[30];
        private object? _icon;
        private bool _running;

        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public string Arguments { get; set; } = "";

        public Link Link
        {
            get => _link;
            set
            {
                if (_link == value) return;
                _link = value;
                Raise();
                RaiseAccess();
            }
        }

        // ---- access control (Windows Firewall) ----
        private bool _blocked, _only;
        private double _down, _up;

        /// <summary>No internet at all for this app.</summary>
        public bool Blocked
        {
            get => _blocked;
            set { if (_blocked == value) return; _blocked = value; Raise(); RaiseAccess(); }
        }

        /// <summary>Only its own link: blocked on the other one, so it can never leak onto it.</summary>
        public bool Only
        {
            get => _only;
            set { if (_only == value) return; _only = value; Raise(); RaiseAccess(); }
        }

        /// <summary>Download limit in MB/s (0 = none).</summary>
        public double DownLimit
        {
            get => _down;
            set { value = Math.Max(0, Math.Round(value, 2)); if (_down == value) return; _down = value; Raise(); RaiseLimit(); }
        }

        /// <summary>Upload limit in MB/s (0 = none).</summary>
        public double UpLimit
        {
            get => _up;
            set { value = Math.Max(0, Math.Round(value, 2)); if (_up == value) return; _up = value; Raise(); RaiseLimit(); }
        }

        [JsonIgnore] public bool IsLan { get => Link == Link.Lan && !Blocked; set { if (value) { Link = Link.Lan; Blocked = false; } } }
        [JsonIgnore] public bool IsWifi { get => Link == Link.Wifi && !Blocked; set { if (value) { Link = Link.Wifi; Blocked = false; } } }
        [JsonIgnore] public bool IsBlocked { get => Blocked; set { if (value) Blocked = true; } }
        [JsonIgnore] public bool HasLimit => DownLimit > 0 || UpLimit > 0;
        [JsonIgnore] public string LimitText =>
            !HasLimit ? "No limit"
            : DownLimit > 0 && UpLimit > 0 ? $"↓{DownLimit:0.##} ↑{UpLimit:0.##} MB/s"
            : DownLimit > 0 ? $"↓ {Mb(DownLimit)}" : $"↑ {Mb(UpLimit)}";
        [JsonIgnore] public string OnlyTip => Link == Link.Lan
            ? "LAN only: Windows Firewall blocks this app on Wi‑Fi, so it can never use Wi‑Fi."
            : "Wi‑Fi only: Windows Firewall blocks this app on wired networks, so it can never use LAN.";

        public static string Mb(double mbps) => mbps >= 1 ? $"{mbps:0.##} MB/s" : $"{mbps * 1000:0} KB/s";

        private void RaiseAccess() { Raise(nameof(IsLan)); Raise(nameof(IsWifi)); Raise(nameof(IsBlocked)); Raise(nameof(OnlyTip)); }
        private void RaiseLimit() { Raise(nameof(HasLimit)); Raise(nameof(LimitText)); }
        [JsonIgnore] public string Initial => string.IsNullOrEmpty(Name) ? "?" : Name.Substring(0, 1).ToUpperInvariant();
        [JsonIgnore] public string FileName => System.IO.Path.GetFileName(Path);

        // ---- live values (not saved) ----
        [JsonIgnore] public string LiveSpeed { get => _liveSpeed; set { if (_liveSpeed != value) { _liveSpeed = value; Raise(); } } }
        [JsonIgnore] public double[] Spark { get => _spark; set { _spark = value; Raise(); } }
        [JsonIgnore] public object? Icon { get => _icon; set { _icon = value; Raise(); Raise(nameof(HasIcon)); } }
        [JsonIgnore] public bool HasIcon => _icon != null;
        [JsonIgnore] public bool Running { get => _running; set { if (_running != value) { _running = value; Raise(); } } }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Raise([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    /// <summary>A user-defined DNS server set.</summary>
    public sealed class CustomDns
    {
        public string Primary { get; set; } = "";
        public string Secondary { get; set; } = "";
        public string Doh { get; set; } = "";
        [JsonIgnore] public string Label => Primary + (string.IsNullOrWhiteSpace(Secondary) ? "" : " · " + Secondary) + (string.IsNullOrWhiteSpace(Doh) ? "" : " · DoH");
        public override string ToString() => Label;
    }

    public sealed class AppSettings
    {
        public string? LanAdapterId { get; set; }
        public string? WifiAdapterId { get; set; }
        public string ForceBindIpPath { get; set; } = "";
        public string GoodbyeDpiPath { get; set; } = "";
        public string GoodbyeDpiArgs { get; set; } = "-9";
        public int ProxyPort { get; set; } = 1080;
        public int LanWeight { get; set; } = 60;
        public bool BoostEnabled { get; set; }
        public string DnsProvider { get; set; } = "Cloudflare";
        public bool EncryptedDns { get; set; } = true;
        public bool DnsActive { get; set; }
        public bool DpiEnabled { get; set; }
        public DefaultRoute DefaultRoute { get; set; } = DefaultRoute.Automatic;
        public string Profile { get; set; } = "Normal";
        public bool StartWithWindows { get; set; }
        public bool StartMinimized { get; set; } = true;
        public ObservableCollection<AppEntry> Apps { get; set; } = new();

        // ---- v3 ----
        public bool SmartSplit { get; set; }
        public bool AutoConfigIdm { get; set; } = true;
        public bool AutoConfigAir { get; set; } = true;
        /// <summary>Simultaneous transfers Air Explorer gets while Boost is on.</summary>
        public int AirTransfers { get; set; } = 8;
        public List<CustomDns> CustomDns { get; set; } = new();
        public int CustomDnsIndex { get; set; }
        /// <summary>Recommended (-9), Compatible (-5), Light (-1) or Custom.</summary>
        public string DpiMode { get; set; } = "Recommended";
        /// <summary>Unblock engine: "GoodbyeDPI" or "Zapret".</summary>
        public string DpiEngine { get; set; } = "GoodbyeDPI";
        public string ZapretPath { get; set; } = "";
        public string ZapretCustomFlags { get; set; } = "";
        /// <summary>NetSplit added a Defender exclusion for its Zapret folder (removed again by Remove).</summary>
        public bool ZapretDefenderExclusion { get; set; }
        public string DpiCustomFlags { get; set; } = "-f 2 -e 2 --wrong-seq";
        public string Accent { get; set; } = "Blue";
        public bool Animations { get; set; } = true;
        public bool PauseAnimInGames { get; set; } = true;
        public bool AutoGaming { get; set; }
        public bool ConnectionAlerts { get; set; }
        /// <summary>What "Turn all on" brings back: the features that were on when "Turn all off" was pressed.</summary>
        public bool[] MasterMemory { get; set; } = { true, true, false };
    }

    // ---- Backups of everything NetSplit changes, so Undo can put it back ----

    public sealed class MetricBackup
    {
        public string Guid { get; set; } = "";
        public string Family { get; set; } = "IPv4";
        public int Metric { get; set; }
        public bool Automatic { get; set; }
    }

    public sealed class DnsBackup
    {
        public string Guid { get; set; } = "";
        /// <summary>Static IPv4 servers from the registry; empty = automatic (DHCP).</summary>
        public string V4 { get; set; } = "";
        public string V6 { get; set; } = "";
    }

    public sealed class DohGlobalBackup
    {
        public string Ip { get; set; } = "";
        public bool Existed { get; set; }
        public string Template { get; set; } = "";
        public bool AutoUpgrade { get; set; }
        public bool AllowFallback { get; set; }
    }

    public sealed class DohIfaceBackup
    {
        public string Guid { get; set; } = "";
        public string Family { get; set; } = "Doh";
        public string Ip { get; set; } = "";
        public bool Existed { get; set; }
        public long Flags { get; set; }
    }

    /// <summary>IDM's own proxy values from before NetSplit first changed them.</summary>
    public sealed class IdmBackup
    {
        public Dictionary<string, string?> Values { get; set; } = new();
        /// <summary>When NetSplit pointed IDM at the proxy. An IDM started before this still downloads directly.</summary>
        public DateTime AppliedUtc { get; set; }
    }

    public sealed class AppState
    {
        public List<MetricBackup> Metrics { get; set; } = new();
        public List<DnsBackup> Dns { get; set; } = new();
        public List<DohGlobalBackup> DohGlobal { get; set; } = new();
        public List<DohIfaceBackup> DohIface { get; set; } = new();
        public int? DpiPid { get; set; }
        public IdmBackup? Idm { get; set; }
        public AirBackup? Air { get; set; }

        /// <summary>Where this state is saved. Null = keep in memory only (self-test).</summary>
        [JsonIgnore] public string? FilePath { get; set; }

        [JsonIgnore]
        public bool HasChanges => Metrics.Count > 0 || Dns.Count > 0 || DohGlobal.Count > 0 || DohIface.Count > 0 || Idm != null || (Air != null && (Air.XmlApplied || Air.InetApplied));

        public void Save()
        {
            if (FilePath != null) Store.Save(FilePath, this);
        }
    }

    public static class Store
    {
        /// <summary>
        /// Portable copy: a file named "NetSplit.portable" next to NetSplit.exe keeps settings, backups, the log and
        /// downloaded tools in a "Data" folder beside it, so the whole folder can move between PCs or a USB stick.
        /// </summary>
        public static readonly bool Portable = File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "NetSplit.portable"));

        public static readonly string Dir = Portable
            ? System.IO.Path.Combine(AppContext.BaseDirectory, "Data")
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetSplit");

        public static string SettingsPath => System.IO.Path.Combine(Dir, "settings.json");
        public static string StatePath => System.IO.Path.Combine(Dir, "state.json");
        public static string LogPath => System.IO.Path.Combine(Dir, "netsplit.log");
        public static string ToolsDir => System.IO.Path.Combine(Dir, "tools");

        private static readonly JsonSerializerOptions Opt = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };

        public static T Load<T>(string path) where T : new()
        {
            try
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Opt) ?? new T();
            }
            catch (Exception ex)
            {
                Log.Write($"Could not read {path}: {ex.Message}");
                try { File.Copy(path, path + ".bad", true); } catch { }
            }
            return new T();
        }

        public static void Save<T>(string path, T obj)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(obj, Opt));
            File.Move(tmp, path, true);
        }
    }

    public static class Log
    {
        private static readonly object Gate = new();

        public static void Write(string message)
        {
            lock (Gate)
            {
                try
                {
                    Directory.CreateDirectory(Store.Dir);
                    var p = Store.LogPath;
                    if (File.Exists(p) && new FileInfo(p).Length > 1_000_000) File.Move(p, p + ".old", true);
                    File.AppendAllText(p, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
                }
                catch { }
            }
        }
    }
}
