using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using NetSplit.Core;

namespace NetSplit
{
    public sealed class AdapterChoice
    {
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
        public override string ToString() => Label;
    }

    /// <summary>App state + every user action. The UI and tray bind to this.</summary>
    public sealed partial class Controller : INotifyPropertyChanged
    {
        public static Controller I { get; private set; } = null!;

        private const double MiB = 1024 * 1024;
        private const int History = 60;

        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly DispatcherTimer _timer;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Dictionary<string, (long rx, long tx)> _lastBytes = new();
        private readonly long[] _lastProxy = new long[3];
        private readonly long[] _smartLast = new long[2];
        private readonly double[] _lanHist = new double[History], _wifiHist = new double[History];
        private readonly AppTraffic _appTraffic = new();
        private readonly Dictionary<string, double[]> _appHist = new();
        private readonly List<double> _dnsSamples = new();
        private readonly GoodbyeDpi _dpi = new();
        private readonly Timer _smartTimer, _gameTimer;
        private volatile AdapterInfo? _lan, _wifi;
        private volatile LinkBinding? _lanBind, _wifiBind;
        private bool? _lanWasUp, _wifiWasUp;
        private string _adapterKey = "";
        private double _lastT;
        private long _ticks;
        private bool _busy, _messageIsError, _uiVisible, _flyoutVisible, _windowVisible, _proxyFailed;
        private string _message = "Ready.";
        private string _page = "dash";
        private double _smartWeight = -1;
        private string? _profileBeforeGame;

        public AppSettings S { get; }
        public AppState St { get; }
        public Socks5Proxy Proxy { get; }
        public ObservableCollection<AppEntry> Apps => S.Apps;
        public List<AdapterInfo> AllAdapters { get; private set; } = new();

        public Controller()
        {
            I = this;
            S = Store.Load<AppSettings>(Store.SettingsPath);
            St = Store.Load<AppState>(Store.StatePath);
            St.FilePath = Store.StatePath;
            S.LanWeight = Math.Clamp(S.LanWeight, 0, 100);
            if (S.ProxyPort is < 1 or > 65535) S.ProxyPort = 1080;
            if (S.MasterMemory is not { Length: 3 }) S.MasterMemory = new[] { true, true, false };
            if (string.IsNullOrWhiteSpace(S.DpiMode)) S.DpiMode = "Recommended";
            FindParts();
            WatchZapretSites();
            Anim.Enabled = S.Animations;

            Proxy = new Socks5Proxy(r => r == Route.Lan ? _lanBind : r == Route.Wifi ? _wifiBind : null)
            {
                LanWeight = S.LanWeight,
            };
            Proxy.Message += m => Log.Write("[proxy] " + m);
            PinProxy = new Socks5Proxy(r => r == Route.Lan ? _lanBind : r == Route.Wifi ? _wifiBind : null);
            PinProxy.Message += m => Log.Write("[pin proxy] " + m);

            _dpi.Output += line => Ui(() => AddActivity(line, Palette.Text2));
            _dpi.Exited += () => Ui(OnDpiExited);

            foreach (var a in Apps) a.PropertyChanged += AppChanged;
            Apps.CollectionChanged += (_, _) => { Raise(nameof(HasNoApps), nameof(TopApps), nameof(RoutingStatus)); RestartGameWatch(); SyncIdm(); SyncAccess(); };

            foreach (var p in DnsService.Providers)
                Providers.Add(new ProviderVm { Name = p.Name, Ips = string.Join(" · ", p.V4), Note = p.Note });
            SyncProviderSelection();
            LoadCustomFields();

            RefreshAdapters(full: true);
            _lanWasUp = _lan?.Usable;
            _wifiWasUp = _wifi?.Usable;
            NetworkChange.NetworkAddressChanged += (_, _) => Ui(OnNetworkChanged);
            NetworkChange.NetworkAvailabilityChanged += (_, _) => Ui(OnNetworkChanged);

            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => Tick();
            _smartTimer = new Timer(_ => SmartTick(), null, Timeout.Infinite, Timeout.Infinite);
            _gameTimer = new Timer(_ => GameTick(), null, Timeout.Infinite, Timeout.Infinite);
            RestartGameWatch();
            AddActivity("NetSplit 3.2 started", Palette.Lan);
        }

        public async Task StartupAsync()
        {
            if (S.BoostEnabled) await SetBoostAsync(true);
            if (S.DpiEnabled) await SetDpiAsync(true);
            SyncIdm(); // IDM pinned to one link in App routing
            SyncAir(); // also puts Air Explorer back if NetSplit was closed unexpectedly
            SyncAccess(); // firewall rules (block / one link only) and speed limits
            try
            {
                bool on = await Autostart.IsEnabledAsync();
                if (on != S.StartWithWindows) { S.StartWithWindows = on; SaveSettings(); Raise(nameof(StartWithWindows)); }
            }
            catch { }
            UpdateHealth();
        }

        public async Task ShutdownAsync()
        {
            _timer.Stop();
            _smartTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _gameTimer.Change(Timeout.Infinite, Timeout.Infinite);
            Proxy.Stop();
            PinProxy.Stop();
            try { _shaper.Stop(); } catch { }
            if (St.Idm != null && (S.AutoConfigIdm || IdmConfig.PointsAt(PinPort))) { try { IdmConfig.Disable(St); } catch { } }
            try { SyncAir(); } catch { }
            if (_dpi.IsRunning || St.DpiPid != null) { _dpi.Stop(St.DpiPid); St.DpiPid = null; }
            St.Save();
            SaveSettings();
            await Task.CompletedTask;
        }

        // ================= Visibility (performance: no UI work while hidden) =================

        public string Page
        {
            get => _page;
            set { _page = value; Raise(); if (_uiVisible) Tick(); }
        }

        public void SetWindowVisible(bool v) { _windowVisible = v; UpdateUiVisible(); }
        public void SetFlyoutVisible(bool v) { _flyoutVisible = v; UpdateUiVisible(); }

        private void UpdateUiVisible()
        {
            bool v = _windowVisible || _flyoutVisible;
            if (v == _uiVisible) return;
            _uiVisible = v;
            if (v)
            {
                _lastT = 0;
                Tick();
                _timer.Start();
            }
            else
            {
                _timer.Stop();
                // Give the window time to finish hiding, then hand memory back to Windows.
                var t = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(2) };
                t.Tick += (_, _) => { t.Stop(); if (!_uiVisible) Win32.TrimMemory(); };
                t.Start();
            }
        }

        // ================= Live values =================

        public double LanMBps { get; private set; }
        public double WifiMBps { get; private set; }
        public double CombinedMBps { get; private set; }
        public double LanShare { get; private set; } = 0.5;
        public string LanShareText => $"LAN {Math.Round(LanShare * 100)}%";
        public string WifiShareText => $"Wi‑Fi {100 - Math.Round(LanShare * 100)}%";
        public string GainText { get; private set; } = "";
        public bool HasGain => GainText != "";
        public double[] LanSpark { get; private set; } = new double[History];
        public double[] WifiSpark { get; private set; } = new double[History];
        public string LanPing { get; private set; } = "—";
        public string WifiPing { get; private set; } = "—";
        public Brush LanPingBrush { get; private set; } = Palette.Muted;
        public Brush WifiPingBrush { get; private set; } = Palette.Muted;
        public string LanTitle { get; private set; } = "LAN · ETHERNET";
        public string WifiTitle { get; private set; } = "WI‑FI";
        public string LanState { get; private set; } = "";
        public string WifiState { get; private set; } = "";

        public string DashStatus { get; private set; } = "● LIVE";
        public Brush DashStatusBrush { get; private set; } = Palette.Good;

        public string DlTitle { get; private set; } = "Nothing downloading through Boost";
        public string DlDetail { get; private set; } = "";
        public string DlCaption { get; private set; } = "";
        public ObservableCollection<ChunkVm> DlChunks { get; } = new();
        public ObservableCollection<ChunkVm> MapChunks { get; } = new();
        public string MapTitle { get; private set; } = "CONNECTION MAP";
        public string MapSummary { get; private set; } = "";
        public bool HasConnections { get; private set; }

        public double ProxyLanMBps { get; private set; }
        public double ProxyWifiMBps { get; private set; }
        public double ProxyTotalMBps { get; private set; }
        public string ProxyLanSub { get; private set; } = "";
        public string ProxyWifiSub { get; private set; } = "";
        public string ProxyTotalSub { get; private set; } = "";

        public string TrayText { get; private set; } = "NetSplit";

        public ObservableCollection<HealthItem> Health { get; } = new();
        public ObservableCollection<ActivityLine> Activity { get; } = new();
        public ObservableCollection<ProviderVm> Providers { get; } = new();

        public bool Busy { get => _busy; private set { _busy = value; Raise(); } }
        public string Message { get => _message; private set { _message = value; Raise(); } }
        public bool MessageIsError { get => _messageIsError; private set { _messageIsError = value; Raise(); Raise(nameof(MessageBrush)); } }
        public Brush MessageBrush => MessageIsError ? Palette.Warn : Palette.Muted;

        public ObservableCollection<AdapterChoice> LanChoices { get; } = new();
        public ObservableCollection<AdapterChoice> WifiChoices { get; } = new();

        public AdapterInfo? Lan => _lan;
        public AdapterInfo? Wifi => _wifi;

        // ================= Master switch =================

        public bool AnyOn => BoostOn || DnsOn || DpiOn;
        public string MasterText => AnyOn ? "Turn all off" : "Turn all on";
        public string MasterTextLong => AnyOn ? "Turn everything off" : "Turn everything on";

        public async Task ToggleMasterAsync()
        {
            if (AnyOn)
            {
                S.MasterMemory = new[] { BoostOn, DnsOn, DpiOn };
                SaveSettings();
                if (BoostOn) await SetBoostAsync(false);
                if (DnsOn) await RestoreDnsAsync();
                if (DpiOn) await SetDpiAsync(false);
                if (!MessageIsError) Info("Everything is off. DNS is automatic again and IDM's proxy is off.");
            }
            else
            {
                var m = S.MasterMemory;
                if (!m.Any(x => x)) m = new[] { true, true, false };
                if (m[0]) await SetBoostAsync(true);
                if (m[1]) await ApplyDnsAsync();
                if (m[2] && File.Exists(DpiEnginePath)) await SetDpiAsync(true);
                if (!MessageIsError) Info("Turned back on with your last settings.");
            }
            RaiseMaster();
        }

        private void RaiseMaster() => Raise(nameof(AnyOn), nameof(MasterText), nameof(MasterTextLong));

        // ================= IDM Boost =================

        public bool BoostOn
        {
            get => Proxy.IsRunning;
            set { if (value != Proxy.IsRunning) _ = SetBoostAsync(value); }
        }

        public string BoostStatus => BoostOn
            ? $"● BOOST ON · {LinksActive} LINK{(LinksActive == 1 ? "" : "S")} ACTIVE"
            : "○ BOOST OFF";
        public Brush BoostStatusBrush => BoostOn ? (LinksActive >= 2 ? Palette.Good : Palette.Warn) : Palette.Muted;
        public string BoostButtonText => BoostOn ? "Turn Boost off" : "Turn Boost on";
        private int LinksActive => (_lanBind != null ? 1 : 0) + (_wifiBind != null ? 1 : 0);

        /// <summary>LAN share of new connections. Follows Smart split while that is on; the slider turns Smart split off.</summary>
        public int LanWeight
        {
            get => S.SmartSplit && _smartWeight >= 0 ? (int)Math.Round(_smartWeight) : S.LanWeight;
            set
            {
                value = Math.Clamp(value, 0, 100);
                bool wasSmart = S.SmartSplit;
                if (value == S.LanWeight && !wasSmart) return;
                S.SmartSplit = false;
                S.LanWeight = value;
                Proxy.LanWeight = value; // the running proxy uses it for the very next connection
                SaveSettings();
                if (wasSmart) { _smartTimer.Change(Timeout.Infinite, Timeout.Infinite); Raise(nameof(SmartSplit)); }
                RaiseWeight();
            }
        }

        public int WifiWeight => 100 - LanWeight;
        public double LanFraction => LanWeight / 100.0;

        private void RaiseWeight() => Raise(nameof(LanWeight), nameof(WifiWeight), nameof(LanFraction));

        public bool SmartSplit
        {
            get => S.SmartSplit;
            set
            {
                if (value == S.SmartSplit) return;
                S.SmartSplit = value;
                SaveSettings();
                if (value)
                {
                    _smartWeight = S.LanWeight;
                    _smartLast[0] = Interlocked.Read(ref Proxy.Stats[0].Down);
                    _smartLast[1] = Interlocked.Read(ref Proxy.Stats[1].Down);
                    if (BoostOn) _smartTimer.Change(2000, 2000);
                    Info("Smart split on: NetSplit measures both links and gives the faster one more connections.");
                }
                else
                {
                    _smartTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    Proxy.LanWeight = S.LanWeight;
                }
                Raise();
                RaiseWeight();
            }
        }

        /// <summary>
        /// Smart split: every 2 s compare the download speed per connection on each link and move
        /// the split toward the faster link (smoothed, kept between 10 and 90 %).
        /// </summary>
        private void SmartTick()
        {
            try
            {
                if (!S.SmartSplit || !Proxy.IsRunning) return;
                long l = Interlocked.Read(ref Proxy.Stats[0].Down), w = Interlocked.Read(ref Proxy.Stats[1].Down);
                double dl = l - _smartLast[0], dw = w - _smartLast[1];
                _smartLast[0] = l; _smartLast[1] = w;
                int al = Volatile.Read(ref Proxy.Stats[0].Active), aw = Volatile.Read(ref Proxy.Stats[1].Active);
                double cur = _smartWeight < 0 ? S.LanWeight : _smartWeight;
                double target;
                if (_lanBind == null && _wifiBind != null) target = 0;
                else if (_wifiBind == null && _lanBind != null) target = 100;
                else if (al > 0 && aw > 0 && dl + dw > 400_000)
                {
                    double pl = dl / al, pw = dw / aw;
                    target = Math.Clamp(pl / (pl + pw) * 100, 10, 90);
                }
                else return; // not enough traffic to judge
                double next = Math.Round(cur * 0.6 + target * 0.4);
                if (Math.Abs(next - cur) < 1) return;
                _smartWeight = next;
                Proxy.LanWeight = (int)next;
                Ui(RaiseWeight);
            }
            catch (Exception ex) { Log.Write("Smart split: " + ex.Message); }
        }

        public string ProxyPort
        {
            get => S.ProxyPort.ToString();
            set
            {
                if (int.TryParse(value, out var p) && p is >= 1 and <= 65535)
                {
                    if (p != S.ProxyPort)
                    {
                        S.ProxyPort = p;
                        SaveSettings();
                        if (BoostOn) _ = RestartBoostAsync();
                    }
                }
                else Error("Proxy port must be a number from 1 to 65535.");
                Raise();
            }
        }

        private async Task RestartBoostAsync()
        {
            await SetBoostAsync(false);
            await SetBoostAsync(true);
        }

        public bool AutoConfigIdm
        {
            get => S.AutoConfigIdm;
            set
            {
                S.AutoConfigIdm = value;
                SaveSettings();
                try
                {
                    if (value && BoostOn) IdmConfig.Enable(S.ProxyPort, St);
                    else if (!value && St.Idm != null) IdmConfig.Disable(St);
                }
                catch (Exception ex) { Error("Could not change IDM's settings: " + ex.Message); }
                Raise();
                Raise(nameof(IdmStatus), nameof(IdmStatusOk), nameof(IdmStatusSub));
                UpdateHealth();
            }
        }

        private bool IdmPoints => IdmConfig.Installed && IdmConfig.PointsAt(S.ProxyPort);
        public bool IdmStatusOk => IdmConfig.Installed && (IdmPinActive ? IdmConfig.PointsAt(PinPort) : BoostOn == IdmPoints) && !IdmNeedsRestart;
        public string IdmStatus => !IdmConfig.Installed ? "IDM not found"
            : IdmNeedsRestart ? (IdmPinActive ? $"Restart IDM to keep it on {IdmPinName}" : "Restart IDM to use Boost")
            : IdmPinActive ? $"IDM uses {IdmPinName} only"
            : BoostOn && IdmPoints ? (S.AutoConfigIdm ? "IDM set up automatically" : "IDM uses the proxy")
            : BoostOn ? "IDM isn't using the proxy"
            : IdmPoints ? "IDM points at Boost, which is off"
            : S.AutoConfigIdm ? "IDM is set up when Boost turns on" : "IDM is not using Boost";
        public string IdmStatusSub => !IdmConfig.Installed ? "Set any app's SOCKS5 proxy to 127.0.0.1:" + S.ProxyPort
            : IdmNeedsRestart ? (IdmPinActive ? "IDM was already open, so it still downloads on its old link"
                                              : "IDM was already open, so it still downloads on one link only")
            : IdmPinActive ? $"App routing · SOCKS5 127.0.0.1:{PinPort}"
            : BoostOn && IdmPoints ? $"SOCKS5 · 127.0.0.1:{S.ProxyPort}"
            : !BoostOn && IdmPoints ? "IDM downloads fail until Boost is on. Turn Boost on, or press Undo all."
            : S.AutoConfigIdm ? "Turns IDM's proxy on and off with Boost" : "Turn on Auto-configure, or set it in IDM's options";

        // ---------- IDM pinned to one link (App routing) ----------
        //
        // ForceBindIP can't hold IDM: IDM's browser helper restarts IDM.exe on its own (without ForceBindIP),
        // and an IDM that is already open never gets pinned. IDM does follow its own SOCKS setting, so an IDM
        // rule in App routing points IDM at a second local proxy that only ever uses the chosen link.
        // While Boost is on, Boost wins (IDM splits); when Boost is off, the rule applies.

        public Socks5Proxy PinProxy { get; }
        private int PinPort => S.ProxyPort >= 65535 ? S.ProxyPort - 1 : S.ProxyPort + 1;
        private AppEntry? IdmRule => Apps.FirstOrDefault(a =>
            string.Equals(Path.GetFileName(a.Path), "IDMan.exe", StringComparison.OrdinalIgnoreCase));
        public bool IdmPinActive => !BoostOn && PinProxy.IsRunning && IdmRule != null;
        private string IdmPinName => IdmRule?.Link == Link.Lan ? "LAN" : "Wi‑Fi";

        /// <summary>Port IDM should point at right now (Boost or the App routing pin), or null.</summary>
        private int? IdmTargetPort => BoostOn ? S.ProxyPort : IdmPinActive ? PinPort : null;

        /// <summary>Starts/stops the pinned proxy and sets IDM's SOCKS setting to match the IDM App routing rule.</summary>
        public void SyncIdm()
        {
            var rule = IdmRule;
            bool want = !BoostOn && rule != null && IdmConfig.Installed;
            try
            {
                if (want)
                {
                    PinProxy.Pinned = rule!.Link == Link.Lan ? Route.Lan : Route.Wifi;
                    if (!PinProxy.IsRunning) PinProxy.Start(PinPort);
                    bool was = IdmConfig.PointsAt(PinPort);
                    IdmConfig.Enable(PinPort, St);
                    if (!was) Log.Write($"IDM pinned to {IdmPinName} (App routing)");
                }
                else
                {
                    PinProxy.Stop();
                    if (St.Idm != null && IdmConfig.PointsAt(PinPort))
                    {
                        // Moving off the pin: Boost on takes IDM over, otherwise IDM goes back to its own setting.
                        if (BoostOn) IdmConfig.Enable(S.ProxyPort, St);
                        else IdmConfig.Disable(St);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("IDM pin: " + ex.Message);
                if (want) Error($"Could not keep IDM on {IdmPinName}: {ex.Message}");
            }
            _idmNeedWas = IdmNeedsRestart;
            Raise(nameof(IdmStatus), nameof(IdmStatusOk), nameof(IdmStatusSub), nameof(IdmNeedsRestart), nameof(RoutingStatus));
            SyncAir(); // keeps the IDM watch timer running while the pin is on
        }

        // ---------- Air Explorer (Windows proxy script + transfer settings) ----------

        private Timer? _airTimer;
        private bool _airWasRunning;
        private string? _airProblem;

        private bool AirWanted => BoostOn && S.AutoConfigAir && AirExplorerConfig.Installed;

        public bool AutoConfigAir
        {
            get => S.AutoConfigAir;
            set
            {
                S.AutoConfigAir = value;
                SaveSettings();
                Raise();
                SyncAir();
            }
        }

        public bool AirInstalled => AirExplorerConfig.Installed;
        private object? _idmIcon, _airIcon;
        public object? IdmIcon => _idmIcon ??= IdmConfig.ExePath is { } p && File.Exists(p) ? IconFactory.ForFile(p) : null;
        public object? AirIcon => _airIcon ??= AirExplorerConfig.ExePath is { } p ? IconFactory.ForFile(p) : null;
        public bool AirNeedsRestart { get; private set; }

        /// <summary>
        /// Brings Air Explorer to the wanted state: proxy script on/off now; transfer settings only while
        /// Air Explorer is closed (it rewrites its settings file on exit), otherwise flagged "needs restart".
        /// </summary>
        public void SyncAir()
        {
            bool want = AirWanted;
            _airProblem = null;
            try
            {
                var b = St.Air;
                if (want)
                {
                    b ??= St.Air = new AirBackup();
                    if (!b.InetApplied)
                    {
                        var foreign = AirExplorerConfig.ForeignProxy(S.ProxyPort);
                        if (foreign != null) _airProblem = $"Windows already uses a {foreign}, so NetSplit left it alone.";
                        else
                        {
                            AirExplorerConfig.ApplyPac(S.ProxyPort, b);
                            if (b.InetApplied) b.PacAppliedUtc = DateTime.UtcNow;
                        }
                    }
                    bool running = AirExplorerConfig.IsRunning;
                    if (!running) AirExplorerConfig.ApplyTransfers(S.AirTransfers, b); // also re-asserts after Air Explorer exits
                    // Air Explorer reads the Windows proxy only when it starts: one opened before Boost goes direct.
                    bool startedBefore = b.InetApplied && Proc.StartedUtc("AirExplorer") is { } st0 && st0 < b.PacAppliedUtc;
                    AirNeedsRestart = running && (startedBefore || !AirExplorerConfig.TransfersApplied(S.AirTransfers));
                }
                else if (b != null)
                {
                    AirExplorerConfig.RestorePac(b);
                    bool running = AirExplorerConfig.IsRunning;
                    if (!running)
                    {
                        AirExplorerConfig.RestoreTransfers(b);
                        St.Air = null; // all put back
                    }
                    AirNeedsRestart = false;
                }
                else AirNeedsRestart = false;
                St.Save();
            }
            catch (Exception ex)
            {
                _airProblem = "Could not change Air Explorer's settings: " + ex.Message;
                Log.Write("Air Explorer: " + ex.Message);
            }
            Proxy.PacScript = AirWanted ? AirExplorerConfig.PacScript(S.ProxyPort) : null;

            // Watch Air Explorer while there is something to keep in step (its exit rewrites its settings).
            // Also watch IDM while Boost is on (restart needed / settings rewritten when it exits).
            bool watch = AirWanted || St.Air != null || BoostOn || IdmPinActive;
            _airTimer ??= new Timer(_ => AirWatchTick(), null, Timeout.Infinite, Timeout.Infinite);
            _airTimer.Change(watch ? 3000 : Timeout.Infinite, watch ? 3000 : Timeout.Infinite);
            if (watch) _airWasRunning = AirExplorerConfig.IsRunning;
            Raise(nameof(AirStatus), nameof(AirStatusOk), nameof(AirStatusSub), nameof(AirNeedsRestart), nameof(AirInstalled));
            UpdateHealth();
        }

        private void AirWatchTick()
        {
            bool running = AirExplorerConfig.IsRunning;
            bool exited = _airWasRunning && !running;
            _airWasRunning = running;
            if (exited) Ui(() => { SyncAir(); if (AirWanted) Log.Write("Air Explorer closed: Boost settings re-applied"); });

            // IDM: while it is closed, make sure its proxy setting is still ours (IDM can write its own on exit).
            bool idmRunning = IdmConfig.IsRunning;
            int? keep = BoostOn ? (S.AutoConfigIdm ? S.ProxyPort : null) : IdmPinActive ? PinPort : null;
            if (keep is { } kp && IdmConfig.Installed && !idmRunning && !IdmConfig.PointsAt(kp))
                Ui(() =>
                {
                    try { IdmConfig.Enable(kp, St); Log.Write("IDM closed: NetSplit proxy setting re-applied"); } catch { }
                });
            bool need = IdmNeedsRestart;
            if (need != _idmNeedWas)
            {
                _idmNeedWas = need;
                Ui(() => { Raise(nameof(IdmNeedsRestart), nameof(IdmStatus), nameof(IdmStatusOk), nameof(IdmStatusSub)); UpdateHealth(); });
            }
        }

        private bool _idmNeedWas;

        /// <summary>IDM reads its proxy only when it starts: one that was open before Boost set it still downloads directly.</summary>
        public bool IdmNeedsRestart => IdmTargetPort is { } p && IdmConfig.Installed && IdmConfig.PointsAt(p)
                                       && St.Idm is { AppliedUtc: var t } && t > DateTime.MinValue
                                       && IdmConfig.StartedUtc is { } s && s < t;

        /// <summary>Ends IDM, re-applies the proxy setting and starts IDM again so it picks the setting up.</summary>
        public async Task RestartIdmAsync()
        {
            var exe = IdmConfig.ExePath;
            if (!await IdmConfig.KillAsync())
            {
                Error("IDM didn't close. Close it from its tray icon (Exit), then start it again.");
                return;
            }
            await Task.Delay(500);
            bool pin = IdmPinActive;
            try { IdmConfig.Enable(pin ? PinPort : S.ProxyPort, St); } catch (Exception ex) { Log.Write("IDM config: " + ex.Message); }
            if (exe != null && File.Exists(exe))
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{exe}\"") { UseShellExecute = true })?.Dispose(); } catch { }
            }
            _idmNeedWas = false;
            Log.Write(pin ? $"IDM restarted on {IdmPinName}" : "IDM restarted for Boost");
            Info(pin ? $"IDM restarted. Its downloads now use {IdmPinName} only. Resume any paused downloads."
                     : "IDM restarted. Its downloads now split between LAN and Wi‑Fi. Resume any paused downloads.");
            Raise(nameof(IdmNeedsRestart), nameof(IdmStatus), nameof(IdmStatusOk), nameof(IdmStatusSub));
            UpdateHealth();
        }

        public bool AirStatusOk => !AirExplorerConfig.Installed ? false
            : _airProblem != null ? false
            : AirWanted ? !AirNeedsRestart : St.Air == null;

        public string AirStatus => !AirExplorerConfig.Installed ? "Air Explorer not found"
            : _airProblem != null ? "Air Explorer not set up"
            : AirWanted ? (AirNeedsRestart ? "Restart Air Explorer to use Boost" : "Air Explorer set up automatically")
            : St.Air != null ? "Air Explorer settings go back when it closes"
            : S.AutoConfigAir ? "Air Explorer is set up when Boost turns on" : "Air Explorer is not using Boost";

        public string AirStatusSub => !AirExplorerConfig.Installed ? "Install Air Explorer to boost cloud transfers"
            : _airProblem ?? (AirWanted
                ? $"Cloud storage via Boost · {S.AirTransfers} transfers · parallel segments"
                : "Sets its proxy, transfers and parallel segments with Boost, and puts them back after");

        /// <summary>Closes Air Explorer politely, applies the settings, and starts it again.</summary>
        public async Task RestartAirExplorerAsync()
        {
            var exe = AirExplorerConfig.ExePath;
            var procs = Process.GetProcessesByName("AirExplorer");
            foreach (var p in procs)
            {
                try { exe ??= p.MainModule?.FileName; } catch { }
                try { p.CloseMainWindow(); } catch { }
            }
            var until = DateTime.UtcNow.AddSeconds(20);
            while (AirExplorerConfig.IsRunning && DateTime.UtcNow < until) await Task.Delay(300);
            foreach (var p in procs) p.Dispose();
            if (AirExplorerConfig.IsRunning)
            {
                Error("Air Explorer didn't close (it may be busy or asking something). Close it yourself, then start it again.");
                return;
            }
            await Task.Delay(500);
            SyncAir();
            if (exe != null)
            {
                // Through Explorer, so Air Explorer runs as the normal user, not as admin like NetSplit.
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{exe}\"") { UseShellExecute = true })?.Dispose(); } catch { }
            }
            _airWasRunning = true;
            Info("Air Explorer restarted with Boost settings.");
        }

        public async Task SetBoostAsync(bool on)
        {
            try
            {
                if (on)
                {
                    Proxy.LanWeight = S.SmartSplit && _smartWeight >= 0 ? (int)_smartWeight : S.LanWeight;
                    Proxy.Start(S.ProxyPort);
                    _proxyFailed = false;
                    S.BoostEnabled = true;
                    if (S.AutoConfigIdm && IdmConfig.Installed)
                    {
                        try { IdmConfig.Enable(S.ProxyPort, St); }
                        catch (Exception ex) { Log.Write("IDM config: " + ex.Message); }
                    }
                    if (S.SmartSplit) _smartTimer.Change(2000, 2000);
                    if (_lanBind == null || _wifiBind == null)
                        Info($"IDM Boost on at 127.0.0.1:{S.ProxyPort}. Only one link is connected right now, so everything uses that one.");
                    else
                        Info($"IDM Boost on at 127.0.0.1:{S.ProxyPort}. New connections split {LanWeight}/{100 - LanWeight} between LAN and Wi‑Fi.");
                }
                else
                {
                    Proxy.Stop();
                    _smartTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    S.BoostEnabled = false;
                    if (S.AutoConfigIdm && St.Idm != null)
                    {
                        try { IdmConfig.Disable(St); }
                        catch (Exception ex) { Log.Write("IDM config: " + ex.Message); }
                    }
                    Info("IDM Boost off." + (IdmRule != null && IdmConfig.Installed ? $" IDM goes back to {IdmPinName} only (App routing)."
                                             : S.AutoConfigIdm ? " IDM's proxy is off again." : " Set IDM back to \"No proxy\" or its downloads will fail."));
                }
                Log.Write($"Boost {(on ? "on" : "off")}");
            }
            catch (Exception ex)
            {
                S.BoostEnabled = false;
                _proxyFailed = true;
                Error($"Could not start the proxy on port {S.ProxyPort}: {ex.Message}");
            }
            SaveSettings();
            Raise(nameof(BoostOn), nameof(BoostStatus), nameof(BoostStatusBrush), nameof(BoostButtonText),
                  nameof(IdmStatus), nameof(IdmStatusOk), nameof(IdmStatusSub), nameof(BoostSub));
            SyncIdm(); // also runs SyncAir
            RaiseMaster();
            UpdateHealth();
            await Task.CompletedTask;
        }

        public string BoostSub => BoostOn ? $"LAN + Wi‑Fi · {LanWeight}/{100 - LanWeight}" : "LAN + Wi‑Fi together";

        /// <summary>Starts a short test download through the proxy so the split can be seen working.</summary>
        public async Task TestDownloadAsync()
        {
            if (!BoostOn) await SetBoostAsync(true);
            if (!BoostOn) return;
            Info("Test: downloading 8 × 10 MB through Boost…");
            var sw = Stopwatch.StartNew();
            long before0 = Proxy.Stats[0].Total, before1 = Proxy.Stats[1].Total;
            try
            {
                var handler = new System.Net.Http.SocketsHttpHandler
                {
                    Proxy = new System.Net.WebProxy($"socks5://127.0.0.1:{Proxy.Port}"),
                    MaxConnectionsPerServer = 8,
                    PooledConnectionLifetime = TimeSpan.Zero,
                };
                using var http = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2) };
                long total = 0;
                var tasks = Enumerable.Range(0, 8).Select(async i =>
                {
                    using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, $"https://speed.cloudflare.com/__down?bytes=10000000&n={i}");
                    req.Headers.ConnectionClose = true;
                    using var r = await http.SendAsync(req, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
                    r.EnsureSuccessStatusCode();
                    var buf = new byte[81920];
                    await using var s = await r.Content.ReadAsStreamAsync();
                    int n;
                    while ((n = await s.ReadAsync(buf)) > 0) Interlocked.Add(ref total, n);
                }).ToList();
                await Task.WhenAll(tasks);
                double secs = sw.Elapsed.TotalSeconds;
                long l = Proxy.Stats[0].Total - before0, w = Proxy.Stats[1].Total - before1;
                Info($"Test done: {total / MiB:0} MB in {secs:0.0} s ({total / MiB / secs:0.0} MB/s). Connections: {l} on LAN, {w} on Wi‑Fi.");
            }
            catch (Exception ex)
            {
                Error("Test download failed: " + ex.Message);
            }
        }

        // ================= Default route / profiles =================

        public DefaultRoute DefaultRoute
        {
            get => S.DefaultRoute;
            set { if (value != S.DefaultRoute) _ = SetDefaultRouteAsync(value); }
        }

        public string Profile
        {
            get => S.Profile;
            set { if (value != S.Profile) _ = ApplyProfileAsync(value); }
        }

        public async Task SetDefaultRouteAsync(DefaultRoute r)
        {
            await RunGated(async () =>
            {
                if (r == DefaultRoute.Automatic)
                {
                    var errs = await MetricService.RestoreAsync(St);
                    if (errs.Count > 0) throw new InvalidOperationException(string.Join("; ", errs));
                    S.DefaultRoute = r;
                    Info("Everything else: automatic. Original interface metrics restored.");
                }
                else
                {
                    var pref = r == DefaultRoute.Lan ? _lan : _wifi;
                    var other = r == DefaultRoute.Lan ? _wifi : _lan;
                    if (pref == null) throw new InvalidOperationException($"No {(r == DefaultRoute.Lan ? "LAN" : "Wi‑Fi")} adapter found.");
                    await MetricService.PreferAsync(pref, other, St);
                    S.DefaultRoute = r;
                    Info($"Everything else now uses {(r == DefaultRoute.Lan ? "LAN" : "Wi‑Fi")}.");
                }
                SaveSettings();
            });
            Raise(nameof(DefaultRoute));
        }

        public async Task ApplyProfileAsync(string name)
        {
            switch (name)
            {
                case "Gaming":
                    await SetDefaultRouteAsync(DefaultRoute.Lan);
                    await SetBoostAsync(true);
                    break;
                case "Download":
                    await SetDefaultRouteAsync(DefaultRoute.Automatic);
                    await SetBoostAsync(true);
                    break;
                default:
                    name = "Normal";
                    await SetDefaultRouteAsync(DefaultRoute.Automatic);
                    await SetBoostAsync(false);
                    break;
            }
            S.Profile = name;
            SaveSettings();
            if (!MessageIsError) Info($"{name} profile on.");
            Raise(nameof(Profile));
        }

        // ================= DNS =================

        public string DnsProvider => S.DnsProvider;

        private DnsProvider CurrentProvider()
        {
            if (S.DnsProvider == "Custom" && S.CustomDns.Count > 0)
                return DnsService.FromCustom(S.CustomDns[Math.Clamp(S.CustomDnsIndex, 0, S.CustomDns.Count - 1)]);
            return DnsService.Get(S.DnsProvider);
        }

        public async Task PickProviderAsync(string name)
        {
            S.DnsProvider = name;
            SaveSettings();
            SyncProviderSelection();
            await ApplyDnsAsync();
        }

        private void SyncProviderSelection()
        {
            foreach (var p in Providers) p.Selected = S.DnsActive && p.Name == S.DnsProvider;
            Raise(nameof(CustomSelected));
        }

        public bool CustomSelected => S.DnsActive && S.DnsProvider == "Custom";

        public bool EncryptedDns
        {
            get => S.EncryptedDns;
            set
            {
                if (value == S.EncryptedDns) return;
                S.EncryptedDns = value;
                SaveSettings();
                Raise();
                if (S.DnsActive) _ = ApplyDnsAsync();
                else RaiseDns();
            }
        }

        public bool CanEncrypt => DnsService.IsWindows11;

        /// <summary>Dashboard / tray switch: on = chosen provider (encrypted on Windows 11), off = automatic.</summary>
        public bool DnsOn
        {
            get => S.DnsActive;
            set { if (value != S.DnsActive) _ = value ? ApplyDnsAsync() : RestoreDnsAsync(); }
        }

        public string DnsSub
        {
            get
            {
                var p = CurrentProvider();
                bool doh = S.EncryptedDns && DnsService.IsWindows11 && !string.IsNullOrEmpty(p.DohTemplate);
                return (p.Name == "Custom" ? "Custom " + p.Primary : p.Name) + (doh ? " · DoH" : "");
            }
        }

        public string DnsHeadline
        {
            get
            {
                if (!S.DnsActive) return "○ AUTOMATIC · FROM YOUR ROUTER";
                var p = CurrentProvider();
                bool doh = S.EncryptedDns && DnsService.IsWindows11 && !string.IsNullOrEmpty(p.DohTemplate);
                return $"● {(doh ? "ENCRYPTED" : "STANDARD")} · {p.Name.ToUpperInvariant()}";
            }
        }

        public Brush DnsHeadlineBrush => S.DnsActive ? Palette.Good : Palette.Muted;
        public string DnsActiveName => S.DnsActive ? CurrentProvider().Name : "Automatic";

        public string DnsActiveIp
        {
            get
            {
                if (S.DnsActive) return string.Join(" · ", CurrentProvider().V4.Concat(CurrentProvider().V6).Take(2));
                var a = new[] { _lan, _wifi }.FirstOrDefault(x => x is { Usable: true });
                var d = a?.Dns.Where(x => x.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Take(2).ToList();
                return d is { Count: > 0 } ? string.Join(" · ", d) + " (router)" : "From your router (DHCP)";
            }
        }

        public string DnsLookupMs { get; private set; } = "—";
        public string DnsLookupNote { get; private set; } = "Measuring…";

        private void RaiseDns()
        {
            SyncProviderSelection();
            Raise(nameof(DnsOn), nameof(DnsSub), nameof(DnsHeadline), nameof(DnsHeadlineBrush), nameof(DnsActiveName), nameof(DnsActiveIp), nameof(CustomSelected));
            _dnsSamples.Clear();
            DnsLookupMs = "—";
            DnsLookupNote = "Measuring…";
            Raise(nameof(DnsLookupMs), nameof(DnsLookupNote));
            RaiseMaster();
            UpdateHealth();
        }

        public async Task ApplyDnsAsync()
        {
            await RunGated(async () =>
            {
                var adapters = DnsAdapters();
                var p = CurrentProvider();
                Info($"Switching DNS to {(p.Name == "Custom" ? p.Primary : p.Name)}…");
                await DnsService.ApplyAsync(p, S.EncryptedDns, adapters, St);
                S.DnsActive = true;
                SaveSettings();
                bool doh = S.EncryptedDns && DnsService.IsWindows11 && !string.IsNullOrEmpty(p.DohTemplate);
                Info($"DNS set to {(p.Name == "Custom" ? "your servers (" + p.Primary + ")" : p.Name)}{(doh ? " with DNS-over-HTTPS" : "")} on {string.Join(" and ", adapters.Select(a => a.Name))}.");
            });
            RaiseDns();
        }

        public async Task RestoreDnsAsync()
        {
            await RunGated(async () =>
            {
                var adapters = DnsAdapters();
                await DnsService.ResetToDhcpAsync(adapters, St);
                S.DnsActive = false;
                SaveSettings();
                Info("DNS set back to automatic (from your router).");
            });
            RaiseDns();
        }

        /// <summary>Name of a connected adapter whose DNS was changed outside NetSplit (Windows, a VPN, a new adapter), or null.</summary>
        private string? DnsDrifted()
        {
            var want = CurrentProvider().V4.FirstOrDefault();
            return new[] { _lan, _wifi }.FirstOrDefault(a => a is { Usable: true } && want != null
                       && !DnsService.SplitList(DnsService.ReadNameServer(a.Id)).Contains(want))?.Name;
        }

        private List<AdapterInfo> DnsAdapters()
        {
            var list = new[] { _lan, _wifi }.Where(a => a != null).Cast<AdapterInfo>()
                                             .GroupBy(a => a.Id).Select(g => g.First()).ToList();
            if (list.Count == 0) throw new InvalidOperationException("No LAN or Wi‑Fi adapter found.");
            return list;
        }

        // ---- Custom DNS ----

        public string CustomPrimary { get; set; } = "";
        public string CustomSecondary { get; set; } = "";
        public string CustomDoh { get; set; } = "";
        public List<CustomDns> SavedCustom => S.CustomDns.ToList();
        public bool HasSavedCustom => S.CustomDns.Count > 0;

        public int CustomIndex
        {
            get => S.CustomDnsIndex;
            set
            {
                if (value < 0 || value >= S.CustomDns.Count || value == S.CustomDnsIndex) return;
                S.CustomDnsIndex = value;
                SaveSettings();
                LoadCustomFields();
                if (S.DnsProvider == "Custom" && S.DnsActive) _ = ApplyDnsAsync();
                Raise();
            }
        }

        private void LoadCustomFields()
        {
            if (S.CustomDns.Count == 0) return;
            var c = S.CustomDns[Math.Clamp(S.CustomDnsIndex, 0, S.CustomDns.Count - 1)];
            CustomPrimary = c.Primary;
            CustomSecondary = c.Secondary;
            CustomDoh = c.Doh;
            Raise(nameof(CustomPrimary), nameof(CustomSecondary), nameof(CustomDoh));
        }

        public async Task SaveCustomDnsAsync()
        {
            var c = new CustomDns { Primary = CustomPrimary.Trim(), Secondary = CustomSecondary.Trim(), Doh = CustomDoh.Trim() };
            var err = DnsService.Validate(c);
            if (err != null) { Error(err); return; }
            int idx = S.CustomDns.FindIndex(x => x.Primary == c.Primary && x.Secondary == c.Secondary);
            if (idx >= 0) S.CustomDns[idx] = c;
            else { S.CustomDns.Add(c); idx = S.CustomDns.Count - 1; }
            S.CustomDnsIndex = idx;
            S.DnsProvider = "Custom";
            SaveSettings();
            Raise(nameof(SavedCustom), nameof(HasSavedCustom), nameof(CustomIndex));
            await ApplyDnsAsync();
        }

        public void DeleteCustomDns()
        {
            if (S.CustomDns.Count == 0) return;
            int i = Math.Clamp(S.CustomDnsIndex, 0, S.CustomDns.Count - 1);
            S.CustomDns.RemoveAt(i);
            S.CustomDnsIndex = 0;
            SaveSettings();
            if (S.CustomDns.Count > 0) LoadCustomFields();
            else { CustomPrimary = CustomSecondary = CustomDoh = ""; Raise(nameof(CustomPrimary), nameof(CustomSecondary), nameof(CustomDoh)); }
            Raise(nameof(SavedCustom), nameof(HasSavedCustom), nameof(CustomIndex));
            Info("Saved DNS entry removed.");
        }

        private async Task MeasureProvidersAsync()
        {
            var tasks = Providers.Select(async vm =>
            {
                var p = DnsService.Get(vm.Name);
                var ms = await DnsService.MeasureAsync(p.Primary, "cloudflare.com");
                vm.Ms = ms is double d ? $"{d:0}" : "—";
                vm.Bar = ms is double d2 ? Math.Clamp(1 - d2 / 150.0, 0.08, 1) : 0;
            });
            await Task.WhenAll(tasks);
        }

        private async Task MeasureActiveDnsAsync()
        {
            string? server = S.DnsActive ? CurrentProvider().V4.FirstOrDefault()
                : new[] { _lan, _wifi }.FirstOrDefault(x => x is { Usable: true })?.Dns
                    .FirstOrDefault(x => x.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.ToString();
            if (server == null) return;
            var names = new[] { "example.com", "wikipedia.org", "github.com", "microsoft.com", "cloudflare.com" };
            var ms = await DnsService.MeasureAsync(server, names[_ticks % names.Length]);
            if (ms is not double d) return;
            _dnsSamples.Add(d);
            if (_dnsSamples.Count > 50) _dnsSamples.RemoveAt(0);
            DnsLookupMs = $"{_dnsSamples.Average():0}";
            DnsLookupNote = $"Average of last {_dnsSamples.Count} lookup{(_dnsSamples.Count == 1 ? "" : "s")}";
            Raise(nameof(DnsLookupMs), nameof(DnsLookupNote));
        }

        // ================= Unblock (GoodbyeDPI) =================

        public bool DpiOn
        {
            get => _dpi.IsRunning;
            set { if (value != _dpi.IsRunning) _ = SetDpiAsync(value); }
        }

        public string DpiMode
        {
            get => S.DpiMode;
            set
            {
                if (value == S.DpiMode) return;
                S.DpiMode = value;
                SaveSettings();
                Raise();
                Raise(nameof(IsCustomDpi), nameof(DpiSub));
                if (value != "Custom" && DpiOn) _ = RestartDpiAsync();
            }
        }

        public bool IsZapret => S.DpiEngine == "Zapret";
        public string DpiEngineName => IsZapret ? "Zapret" : "GoodbyeDPI";

        /// <summary>Unblock engine. Switching while Unblock is on restarts it with the other engine.</summary>
        public string DpiEngine
        {
            get => S.DpiEngine;
            set
            {
                if (value == S.DpiEngine || (value != "Zapret" && value != "GoodbyeDPI")) return;
                bool wasOn = DpiOn;
                _ = SwitchEngineAsync(value, wasOn);
            }
        }

        private async Task SwitchEngineAsync(string engine, bool wasOn)
        {
            if (wasOn) await SetDpiAsync(false);
            S.DpiEngine = engine;
            if (engine == "Zapret" && !File.Exists(S.ZapretPath) && Zapret.FindInstalled() is { } found) S.ZapretPath = found;
            SaveSettings();
            AddActivity($"engine: {DpiEngineName}", Palette.Lan);
            RaiseEngine();
            if (wasOn && File.Exists(DpiEnginePath)) await SetDpiAsync(true);
        }

        // ---------- Zapret site list (auto-learned blocked sites) ----------

        public ObservableCollection<string> ZapretSites { get; } = new();
        private FileSystemWatcher? _siteWatch;
        public string ZapretSitesTitle => ZapretSites.Count == 0 ? "SITES ZAPRET UNBLOCKS" : $"SITES ZAPRET UNBLOCKS · {ZapretSites.Count}";
        public bool HasNoZapretSites => ZapretSites.Count == 0;

        private void WatchZapretSites()
        {
            try
            {
                Zapret.EnsureList();
                LoadZapretSites(false);
                _siteWatch = new FileSystemWatcher(Path.GetDirectoryName(Zapret.ListPath)!, Path.GetFileName(Zapret.ListPath))
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                    EnableRaisingEvents = true,
                };
                _siteWatch.Changed += (_, _) => Ui(() => LoadZapretSites(true));
                _siteWatch.Created += (_, _) => Ui(() => LoadZapretSites(true));
            }
            catch (Exception ex) { Log.Write("Zapret site list: " + ex.Message); }
        }

        private void LoadZapretSites(bool announce)
        {
            var now = Zapret.ReadList();
            if (announce && DpiOn && IsZapret)
                foreach (var added in now.Except(ZapretSites))
                    AddActivity($"learned a blocked site: {added} (reload it in your browser)", Palette.Good);
            if (now.SequenceEqual(ZapretSites)) return;
            ZapretSites.Clear();
            foreach (var s in now) ZapretSites.Add(s);
            Raise(nameof(ZapretSitesTitle), nameof(HasNoZapretSites));
        }

        /// <summary>Adds a site by hand. Zapret picks up the change by itself.</summary>
        public void AddZapretSite(string text)
        {
            var s = Zapret.Clean(text);
            if (s.Length == 0) { Error("Type a site like example.com"); return; }
            if (ZapretSites.Contains(s)) { Info($"{s} is already in the list."); return; }
            Zapret.WriteList(ZapretSites.Append(s));
            LoadZapretSites(false);
            AddActivity($"site added: {s}", Palette.Lan);
        }

        public void RemoveZapretSite(string s)
        {
            Zapret.WriteList(ZapretSites.Where(x => x != s));
            LoadZapretSites(false);
            AddActivity($"site removed: {s}", Palette.Muted);
        }

        /// <summary>Snapshot mode only: shows another engine without saving it.</summary>
        public void PreviewEngine(string engine) { S.DpiEngine = engine; RaiseEngine(); }

        private void RaiseEngine()
        {
            Raise(nameof(DpiEngine), nameof(IsZapret), nameof(DpiEngineName), nameof(DpiSub), nameof(DpiFlags), nameof(DpiEnginePath), nameof(DpiPathTag),
                  nameof(DpiDownloadText), nameof(DpiBlurb), nameof(DpiHeader), nameof(DpiFlagsTag), nameof(ModeRecommended), nameof(ModeCompatible),
                  nameof(ModeLight), nameof(ModeCustom), nameof(ZapretDefenderExclusion), nameof(Tools));
            UpdateHealth();
        }

        public string DpiEnginePath
        {
            get => Shown(IsZapret ? S.ZapretPath : S.GoodbyeDpiPath);
            set
            {
                var v = (value ?? "").Trim().Trim('"');
                if (IsZapret) S.ZapretPath = v; else S.GoodbyeDpiPath = v;
                SaveSettings();
                RaiseEngine();
            }
        }

        public string ZapretPathForSettings
        {
            get => S.ZapretPath;
            set { S.ZapretPath = (value ?? "").Trim().Trim('"'); SaveSettings(); RaiseEngine(); }
        }

        public string DpiPathTag => IsZapret ? "Not installed · press Download, or pick winws.exe" : "Not set · pick goodbyedpi.exe or download it";
        public string DpiDownloadText => IsZapret ? "Download Zapret for me" : "Download GoodbyeDPI for me";
        public string DpiHeader => (IsZapret ? "ZAPRET" : "GOODBYEDPI") + " · NO VPN · SAME IP";
        public string DpiFlagsTag => IsZapret ? "e.g. --wf-tcp=443 --filter-tcp=443 --dpi-desync=multisplit" : "e.g. -f 2 -e 2 --wrong-seq --native-frag";
        public string DpiBlurb => $"{DpiEngineName} gets around ISP blocks that inspect your traffic. Your IP address and location stay the same, and your speed isn't routed anywhere else.";
        public bool ZapretDefenderExclusion => S.ZapretDefenderExclusion;

        public ModeInfo ModeRecommended => IsZapret ? new() { Name = "Recommended", Flag = "fake", Note = "Unblocks the most sites. Only blocked sites are touched. Start here." }
                                                    : new() { Name = "Recommended", Flag = "-9", Note = "Unblocks the most sites. Start here." };
        public ModeInfo ModeCompatible => IsZapret ? new() { Name = "Compatible", Flag = "multisplit", Note = "No fake packets. Use if a site or game breaks with Recommended." }
                                                   : new() { Name = "Compatible", Flag = "-5", Note = "Use if a game or app acts strange with Recommended." };
        public ModeInfo ModeLight => IsZapret ? new() { Name = "Light", Flag = "https", Note = "Gentlest: only splits HTTPS. Fewest side effects, unblocks less." }
                                              : new() { Name = "Light", Flag = "-1", Note = "Gentlest mode. Fewest side effects, unblocks less." };
        public ModeInfo ModeCustom => new() { Name = "Custom", Flag = "your flags", Note = $"Type your own {DpiEngineName} options." };

        public bool IsCustomDpi => S.DpiMode == "Custom";

        public string DpiFlags
        {
            get => IsZapret ? S.ZapretCustomFlags : S.DpiCustomFlags;
            set { if (IsZapret) S.ZapretCustomFlags = value ?? ""; else S.DpiCustomFlags = value ?? ""; Raise(); }
        }

        public string DpiArgs => IsZapret
            ? (S.DpiMode == "Custom" ? (string.IsNullOrWhiteSpace(S.ZapretCustomFlags) ? Zapret.Args("Recommended") : S.ZapretCustomFlags.Trim()) : Zapret.Args(S.DpiMode))
            : S.DpiMode switch
        {
            "Compatible" => "-5",
            "Light" => "-1",
            "Custom" => string.IsNullOrWhiteSpace(S.DpiCustomFlags) ? "-9" : S.DpiCustomFlags.Trim(),
            _ => "-9",
        };

        public string DpiSub => $"{DpiEngineName} · {S.DpiMode}";
        public string DpiTitle => DpiOn ? "Unblock is on" : "Unblock is off";

        public async Task SaveDpiFlagsAsync()
        {
            if (string.IsNullOrWhiteSpace(DpiFlags)) { Error(IsZapret ? "Type some Zapret (winws) options first." : "Type some GoodbyeDPI flags first, for example -9."); return; }
            DpiFlags = DpiFlags.Trim();
            SaveSettings();
            AddActivity($"custom flags saved: {DpiFlags}", Palette.Lan);
            if (DpiOn) await RestartDpiAsync();
            else await SetDpiAsync(true);
        }

        private async Task RestartDpiAsync()
        {
            await SetDpiAsync(false);
            await SetDpiAsync(true);
        }

        public async Task SetDpiAsync(bool on)
        {
            await RunGated(async () =>
            {
                if (on && !Win32.IsElevated)
                {
                    AddActivity("needs admin rights: NetSplit isn't running as administrator", Palette.Warn);
                    Error("Unblock needs admin rights. Use \"Restart as admin\" in the health list, or start NetSplit with Run as administrator.");
                    return;
                }
                if (on)
                {
                    try
                    {
                        if (!IsZapret) S.GoodbyeDpiArgs = DpiArgs;
                        AddActivity($"starting {DpiEngineName} in {S.DpiMode} mode ({DpiArgs})", Palette.Good);
                        St.DpiPid = await _dpi.StartAsync(DpiEnginePath, DpiArgs, DpiEngineName);
                        St.Save();
                        S.DpiEnabled = true;
                        AddActivity($"running (PID {St.DpiPid})", Palette.Good);
                        Info($"Unblock on ({DpiEngineName}, {S.DpiMode}).");
                    }
                    catch (Exception ex)
                    {
                        S.DpiEnabled = false;
                        St.DpiPid = null;
                        St.Save();
                        AddActivity("error: " + ex.Message, Palette.Warn);
                        throw;
                    }
                }
                else
                {
                    _dpi.Stop(St.DpiPid);
                    St.DpiPid = null;
                    St.Save();
                    S.DpiEnabled = false;
                    AddActivity("stopped", Palette.Muted);
                    Info("Unblock off.");
                }
                SaveSettings();
            });
            RaiseDpi();
        }

        private void RaiseDpi()
        {
            Raise(nameof(DpiOn), nameof(DpiTitle), nameof(DpiSub), nameof(GoodbyeDpiPath), nameof(GoodbyeDpiPathText), nameof(DpiEnginePath));
            RaiseMaster();
            UpdateHealth();
        }

        private void OnDpiExited()
        {
            if (!S.DpiEnabled) return;
            S.DpiEnabled = false;
            St.DpiPid = null;
            St.Save();
            SaveSettings();
            AddActivity($"{DpiEngineName} stopped by itself", Palette.Warn);
            Error($"{DpiEngineName} stopped by itself. Check the activity log on the Unblock page.");
            RaiseDpi();
        }

        public void AddActivity(string text, Brush timeBrush)
        {
            Activity.Add(new ActivityLine { Time = DateTime.Now.ToString("HH:mm:ss"), Text = text, TimeBrush = timeBrush });
            while (Activity.Count > 200) Activity.RemoveAt(0);
        }

        public async Task DownloadGoodbyeDpiAsync()
        {
            await RunGated(async () =>
            {
                AddActivity("getting GoodbyeDPI (its copy in NetSplit, else github.com/ValdikSS/GoodbyeDPI)", Palette.Lan);
                var exe = await Parts.GetGoodbyeAsync(m => Ui(() => Info(m)));
                S.GoodbyeDpiPath = exe;
                SaveSettings();
                AddActivity("installed: " + exe, Palette.Good);
                Info("GoodbyeDPI is ready. Turn Unblock on to use it.");
            });
            RaiseDpi();
            Raise(nameof(Tools));
        }

        /// <summary>Downloads whichever engine is selected.</summary>
        public async Task DownloadDpiEngineAsync()
        {
            if (!IsZapret) { await DownloadGoodbyeDpiAsync(); return; }
            await DownloadZapretAsync();
        }

        public async Task DownloadZapretAsync(bool retried = false)
        {
            bool blocked = false;
            await RunGated(async () =>
            {
                if (!Win32.IsElevated) { Error("Installing Zapret needs admin rights. Use \"Restart as admin\" in the health list."); return; }
                AddActivity("downloading Zapret from github.com/bol-van/zapret", Palette.Lan);
                try
                {
                    var exe = await Zapret.DownloadAsync(m => Ui(() => Info(m)));
                    S.ZapretPath = exe;
                    SaveSettings();
                    AddActivity("installed (checksums OK): " + exe, Palette.Good);
                    Info("Zapret installed. Turn Unblock on to use it.");
                }
                catch (DefenderBlockedException)
                {
                    AddActivity("Microsoft Defender blocked the download", Palette.Warn);
                    blocked = true;
                }
            });
            RaiseEngine();
            RaiseDpi();
            if (blocked && !retried) ZapretBlocked?.Invoke();
            else if (blocked) Error("Microsoft Defender blocked Zapret again. It may be managed by your organization; see the log.");
        }

        /// <summary>Raised when Defender blocks the Zapret download; the Unblock page asks the user what to do.</summary>
        public event Action? ZapretBlocked;

        /// <summary>The user agreed: exclude only NetSplit's Zapret folder from Defender, then download again.</summary>
        public async Task AllowZapretAndRetryAsync()
        {
            try
            {
                await Zapret.AllowInDefenderAsync();
                S.ZapretDefenderExclusion = true;
                SaveSettings();
                AddActivity("Defender exclusion added for " + Zapret.Dir, Palette.Lan);
            }
            catch (Exception ex) { Error(ex.Message); return; }
            await DownloadZapretAsync(retried: true);
        }

        /// <summary>Deletes NetSplit's Zapret copy and removes the Defender exclusion it added.</summary>
        public async Task RemoveZapretAsync()
        {
            if (IsZapret && DpiOn) await SetDpiAsync(false);
            // The WinDivert driver stays loaded (and its file locked) after Zapret exits; unload it if nothing uses it.
            // (Process objects from GetProcessesByName hold handles until disposed; Proc reads one shared snapshot.)
            Proc.Invalidate();
            if (!Proc.Running("winws") && !Proc.Running("goodbyedpi") && !_shaper.Running)
                await Shell.RunAsync(Path.Combine(Environment.SystemDirectory, "sc.exe"), "stop windivert");
            try { if (Directory.Exists(Zapret.Dir)) Directory.Delete(Zapret.Dir, true); }
            catch (Exception ex) { Log.Write("Zapret remove: " + ex.Message); Error("Some Zapret files are still in use and will go after a restart of Windows."); }
            bool hadExclusion = S.ZapretDefenderExclusion;
            if (hadExclusion)
            {
                try { await Zapret.RemoveDefenderExclusionAsync(); } catch (Exception ex) { Log.Write("Zapret exclusion: " + ex.Message); }
                S.ZapretDefenderExclusion = false;
            }
            if (S.ZapretPath.StartsWith(Zapret.Dir, StringComparison.OrdinalIgnoreCase)) S.ZapretPath = "";
            SaveSettings();
            AddActivity("Zapret removed", Palette.Muted);
            Info("Zapret removed" + (hadExclusion ? ", and Defender scans that folder again." : "."));
            RaiseEngine();
        }

        // ================= Paths / adapters / startup =================

        public string ForceBindIpPath
        {
            get => S.ForceBindIpPath;
            set { S.ForceBindIpPath = (value ?? "").Trim().Trim('"'); SaveSettings(); Raise(); Raise(nameof(Tools)); UpdateHealth(); }
        }

        public string GoodbyeDpiPath
        {
            get => S.GoodbyeDpiPath;
            set { S.GoodbyeDpiPath = (value ?? "").Trim().Trim('"'); SaveSettings(); Raise(); Raise(nameof(GoodbyeDpiPathText), nameof(Tools)); UpdateHealth(); }
        }

        /// <summary>Screenshot mode hides the Windows user name in paths.</summary>
        private string Shown(string p)
        {
            if (!PreviewOnly || string.IsNullOrEmpty(p)) return p;
            string lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return p.StartsWith(lad, StringComparison.OrdinalIgnoreCase) ? "%LOCALAPPDATA%" + p.Substring(lad.Length) : p;
        }

        /// <summary>Settings & logs folder as shown in Settings: the portable Data folder, or %LOCALAPPDATA%\NetSplit.</summary>
        public string DataFolderText => Store.Portable ? Store.Dir + "  (portable)" : "%LOCALAPPDATA%\\NetSplit";

        public string GoodbyeDpiPathText => string.IsNullOrWhiteSpace(S.GoodbyeDpiPath) ? "Not set" : S.GoodbyeDpiPath;

        public List<ToolVm> Tools => new()
        {
            Shaper.Find() is { } wd
                ? new ToolVm { Name = "Speed limit driver", Path = Shown(wd), Ok = true, Button = "Check" }
                : new ToolVm { Name = "Speed limit driver", Path = "Missing · needed for speed limits", Ok = false, Button = "Install" },
            ForceBindOk
                ? new ToolVm { Name = "ForceBindIP", Path = Shown(S.ForceBindIpPath), Ok = true, Button = "Change" }
                : new ToolVm { Name = "ForceBindIP", Path = "Not found · needed to pin apps to a link", Ok = false, Button = "Install" },
            Parts.GoodbyeReady(S.GoodbyeDpiPath)
                ? new ToolVm { Name = "GoodbyeDPI", Path = Shown(S.GoodbyeDpiPath), Ok = true, Button = "Change" }
                : new ToolVm { Name = "GoodbyeDPI", Path = "Not found · needed for Unblock", Ok = false, Button = "Install" },
            File.Exists(S.ZapretPath)
                ? new ToolVm { Name = "Zapret", Path = Shown(S.ZapretPath), Ok = true, Button = "Change" }
                : new ToolVm { Name = "Zapret", Path = "Not installed · optional Unblock engine", Ok = false, Button = "Install" },
        };

        public string LanAdapterId
        {
            get => S.LanAdapterId ?? "";
            set
            {
                if (value == null) return; // ComboBox clears selection while its list is rebuilt
                S.LanAdapterId = value == "" ? null : value;
                SaveSettings();
                RefreshAdapters(full: true);
                Raise();
                UpdateHealth();
            }
        }

        public string WifiAdapterId
        {
            get => S.WifiAdapterId ?? "";
            set
            {
                if (value == null) return;
                S.WifiAdapterId = value == "" ? null : value;
                SaveSettings();
                RefreshAdapters(full: true);
                Raise();
                UpdateHealth();
            }
        }

        public bool StartWithWindows
        {
            get => S.StartWithWindows;
            set { if (value != S.StartWithWindows) _ = SetAutostartAsync(value); }
        }

        public bool StartMinimized
        {
            get => S.StartMinimized;
            set { S.StartMinimized = value; SaveSettings(); Raise(); }
        }

        public bool Animations
        {
            get => S.Animations;
            set { S.Animations = value; Anim.Enabled = value; SaveSettings(); Raise(); }
        }

        public bool PauseAnimInGames
        {
            get => S.PauseAnimInGames;
            set { S.PauseAnimInGames = value; SaveSettings(); Raise(); }
        }

        public bool AutoGaming
        {
            get => S.AutoGaming;
            set { S.AutoGaming = value; SaveSettings(); Raise(); RestartGameWatch(); }
        }

        public bool ConnectionAlerts
        {
            get => S.ConnectionAlerts;
            set { S.ConnectionAlerts = value; SaveSettings(); Raise(); }
        }

        public static readonly (string Name, Color Color)[] AccentColors =
        {
            ("Blue", Color.FromRgb(0x4D, 0xB3, 0xFF)),
            ("Violet", Color.FromRgb(0xA0, 0x8C, 0xFF)),
            ("Green", Color.FromRgb(0x5B, 0xE4, 0x9B)),
            ("Amber", Color.FromRgb(0xFF, 0xB5, 0x47)),
        };

        public List<SwatchVm> Swatches => AccentColors.Select(a => new SwatchVm { Name = a.Name, Brush = Palette.F(a.Color), Selected = a.Name == S.Accent }).ToList();

        public string Accent
        {
            get => S.Accent;
            set
            {
                if (AccentColors.All(a => a.Name != value)) return;
                S.Accent = value;
                SaveSettings();
                ApplyAccent();
                Raise();
                Raise(nameof(Swatches));
            }
        }

        public void ApplyAccent()
        {
            var c = AccentColors.FirstOrDefault(a => a.Name == S.Accent).Color;
            if (c == default) c = AccentColors[0].Color;
            var res = Application.Current.Resources;
            res["AccentColor"] = c;
            res["AccentBrush"] = Palette.F(c);
            // Soft accent background: 14% accent over the card colour.
            Color bg = Color.FromRgb(0x0B, 0x11, 0x18);
            byte Mix(byte a, byte b) => (byte)(a * 0.16 + b * 0.84);
            res["AccentSoftBrush"] = Palette.F(Color.FromRgb(Mix(c.R, bg.R), Mix(c.G, bg.G), Mix(c.B, bg.B)));
            res["AccentGlow"] = Color.FromArgb(0x73, c.R, c.G, c.B);
        }

        public string VersionText => $"NETSPLIT 3.2 · WINDOWS {(DnsService.IsWindows11 ? "11" : "10")} · BUILD {Environment.OSVersion.Version.Build}";

        // ================= Apps =================

        public bool HasNoApps => Apps.Count == 0;
        public List<AppEntry> TopApps => Apps.Take(4).ToList();
        public string RoutingStatus
        {
            get
            {
                int blocked = Apps.Count(a => a.Blocked);
                int lan = Apps.Count(a => a.Link == Link.Lan && !a.Blocked);
                int limited = Apps.Count(a => a.HasLimit && !a.Blocked);
                return $"{Apps.Count} APP{(Apps.Count == 1 ? "" : "S")} · {lan} ON LAN · {Apps.Count - lan - blocked} ON WI‑FI"
                       + (blocked > 0 ? $" · {blocked} BLOCKED" : "") + (limited > 0 ? $" · {limited} LIMITED" : "");
            }
        }

        public bool AddApp(string path, string? name = null, Link link = Link.Lan, bool quiet = false)
        {
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                var target = Win32.ResolveShortcut(path);
                if (target == null || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    Error($"{Path.GetFileName(path)} doesn't point to a program.");
                    return false;
                }
                name ??= Path.GetFileNameWithoutExtension(path);
                path = target;
            }
            if (!File.Exists(path)) { Error($"Not found: {path}"); return false; }
            var existing = Apps.FirstOrDefault(a => a.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (quiet) { existing.Link = link; return true; }
                Info($"{Path.GetFileName(path)} is already in the list.");
                return false;
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                try { name = FileVersionInfo.GetVersionInfo(path).FileDescription; } catch { }
                if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(path);
            }
            var e = new AppEntry { Name = name!.Trim(), Path = path, Link = link };
            e.Icon = IconFactory.ForFile(path);
            e.PropertyChanged += AppChanged;
            Apps.Add(e);
            SaveSettings();
            if (!quiet) Info($"Added {e.Name}. It will use {(link == Link.Lan ? "LAN" : "Wi‑Fi")}; change it with the switch.");
            return true;
        }

        public void RemoveApp(AppEntry e)
        {
            e.PropertyChanged -= AppChanged;
            Apps.Remove(e);
            SaveSettings();
        }

        public void LoadAppIcons()
        {
            foreach (var a in Apps) if (a.Icon == null) a.Icon = IconFactory.ForFile(a.Path);
        }

        public void LaunchApp(AppEntry e)
        {
            if (e == IdmRule && IdmConfig.Installed)
            {
                // IDM is held on its link by its proxy setting, not ForceBindIP (see SyncIdm).
                SyncIdm();
                if (IdmNeedsRestart) { _ = RestartIdmAsync(); return; }
                if (!IdmConfig.IsRunning)
                    try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{e.Path}\"") { UseShellExecute = true })?.Dispose(); } catch { }
                Info(BoostOn ? "IDM started. Boost is on, so its downloads split between LAN and Wi‑Fi."
                             : $"IDM started on {IdmPinName} only.");
                return;
            }
            try
            {
                var b = e.Link == Link.Lan ? _lanBind : _wifiBind;
                var kind = e.Link == Link.Lan ? "LAN" : "Wi‑Fi";
                if (b == null) throw new InvalidOperationException($"{kind} is not connected, so {e.Name} can't be pinned to it.");
                AppLauncher.Launch(S.ForceBindIpPath, b.Ip, e.Path, e.Arguments);
                Info($"Launched {e.Name} on {kind} ({b.Ip}).");
            }
            catch (Exception ex)
            {
                Error(ex.Message);
            }
        }

        private void AppChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(AppEntry.Link):
                    SaveSettings(); Raise(nameof(RoutingStatus));
                    if (sender == IdmRule) SyncIdm();
                    if (sender is AppEntry { Only: true }) SyncAccess();
                    break;
                case nameof(AppEntry.Blocked):
                case nameof(AppEntry.Only):
                case nameof(AppEntry.DownLimit):
                case nameof(AppEntry.UpLimit):
                    SaveSettings(); Raise(nameof(RoutingStatus));
                    SyncAccess();
                    break;
            }
        }

        // ---- Auto Gaming profile ----

        private void RestartGameWatch()
        {
            bool on = S.AutoGaming && Apps.Count > 0;
            _gameTimer.Change(on ? 1000 : Timeout.Infinite, on ? 4000 : Timeout.Infinite);
        }

        private void GameTick()
        {
            try
            {
                var names = Apps.Select(a => (a, n: Path.GetFileNameWithoutExtension(a.Path))).ToList();
                var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (_, n) in Proc.All()) running.Add(n);
                bool any = false;
                foreach (var (a, n) in names)
                {
                    bool r = running.Contains(n);
                    any |= r;
                    if (a.Running != r) Ui(() => a.Running = r);
                }
                if (any && S.Profile != "Gaming" && _profileBeforeGame == null)
                {
                    _profileBeforeGame = S.Profile;
                    Ui(async () =>
                    {
                        await ApplyProfileAsync("Gaming");
                        App.Current.TrayBalloon("A game started, so NetSplit switched to the Gaming profile.");
                    });
                }
                else if (!any && _profileBeforeGame != null)
                {
                    var back = _profileBeforeGame;
                    _profileBeforeGame = null;
                    if (S.Profile == "Gaming") Ui(async () => await ApplyProfileAsync(back));
                }
            }
            catch (Exception ex) { Log.Write("Game watch: " + ex.Message); }
        }

        // ================= Timer (only while a window is visible) =================

        private void Tick()
        {
            _ticks++;
            double now = _clock.Elapsed.TotalSeconds;
            double dt = _lastT == 0 ? 1 : Math.Max(0.2, now - _lastT);
            bool first = _lastT == 0;
            _lastT = now;

            RefreshAdapters();

            // Adapter download speeds
            LanMBps = Rate(_lan, dt, first);
            WifiMBps = Rate(_wifi, dt, first);
            CombinedMBps = LanMBps + WifiMBps;
            Push(_lanHist, LanMBps);
            Push(_wifiHist, WifiMBps);
            LanSpark = (double[])_lanHist.Clone();
            WifiSpark = (double[])_wifiHist.Clone();
            if (CombinedMBps > 0.05) LanShare = LanMBps / CombinedMBps;
            else LanShare = BoostOn ? LanWeight / 100.0 : _lanBind != null && _wifiBind == null ? 1 : _wifiBind != null && _lanBind == null ? 0 : 0.5;
            double best = Math.Max(LanMBps, WifiMBps);
            GainText = LanMBps > 0.1 && WifiMBps > 0.1 && best > 0 ? $"+{(CombinedMBps / best - 1) * 100:0}% vs one link" : "";
            (LanTitle, LanState) = LinkText(_lan, "LAN · ETHERNET", "LAN");
            (WifiTitle, WifiState) = LinkText(_wifi, "WI‑FI", "Wi‑Fi");

            // Proxy traffic per link
            double[] pr = new double[2];
            for (int i = 0; i < 2; i++)
            {
                var st = Proxy.Stats[i];
                long total = Interlocked.Read(ref st.Down) + Interlocked.Read(ref st.Up);
                pr[i] = first ? 0 : Math.Max(0, total - _lastProxy[i]) / dt / MiB;
                _lastProxy[i] = total;
            }
            ProxyLanMBps = pr[0];
            ProxyWifiMBps = pr[1];
            ProxyTotalMBps = pr[0] + pr[1];
            ProxyLanSub = Conns(Proxy.Stats[0]);
            ProxyWifiSub = Conns(Proxy.Stats[1]);
            double pbest = Math.Max(pr[0], pr[1]);
            ProxyTotalSub = pr[0] > 0.1 && pr[1] > 0.1 ? $"+{(ProxyTotalMBps / pbest - 1) * 100:0}% vs fastest single link"
                : BoostOn ? "waiting for downloads" : "Boost is off";

            if (_page is "dash" or "boost") UpdateConnections();
            if (_page == "routing" && _windowVisible) UpdateAppTraffic(dt);
            if (_page == "dns" && _windowVisible && _ticks % 3 == 1) _ = MeasureActiveDnsAsync();
            if (_ticks % 3 == 1) _ = PingLinksAsync();
            if (_ticks % 2 == 0) UpdateHealth();
            if (S.PauseAnimInGames) Anim.Enabled = S.Animations && !Win32.FullScreenAppRunning();

            DashStatus = BoostOn ? $"● LIVE · BOOST ACTIVE · {LanWeight}/{100 - LanWeight}" : AnyOn ? "● LIVE · PROTECTED" : "○ LIVE · ALL OFF";
            DashStatusBrush = BoostOn || AnyOn ? Palette.Good : Palette.Muted;
            TrayText = $"NetSplit\nLAN {LanMBps:0.0} MB/s · Wi‑Fi {WifiMBps:0.0} MB/s";

            Raise(nameof(LanMBps), nameof(WifiMBps), nameof(CombinedMBps), nameof(LanShare), nameof(LanShareText), nameof(WifiShareText),
                  nameof(GainText), nameof(HasGain), nameof(LanSpark), nameof(WifiSpark), nameof(LanTitle), nameof(WifiTitle),
                  nameof(LanState), nameof(WifiState), nameof(ProxyLanMBps), nameof(ProxyWifiMBps), nameof(ProxyTotalMBps),
                  nameof(ProxyLanSub), nameof(ProxyWifiSub), nameof(ProxyTotalSub), nameof(DashStatus), nameof(DashStatusBrush),
                  nameof(TrayText), nameof(BoostStatus), nameof(BoostStatusBrush), nameof(DpiOn));
            // IDM's status reads the registry and the process list: refresh it every 3 s, and only raise on a change.
            if (_ticks % 3 == 0 && _page == "boost" && _windowVisible)
            {
                var k = IdmStatus + "\n" + IdmStatusSub + "\n" + IdmNeedsRestart;
                if (k != _idmStatusKey) { _idmStatusKey = k; Raise(nameof(IdmStatus), nameof(IdmStatusOk), nameof(IdmStatusSub), nameof(IdmNeedsRestart)); }
            }
        }

        private string _idmStatusKey = "";

        private static string Conns(RouteStats s) =>
            $"{Volatile.Read(ref s.Active)} open · {Interlocked.Read(ref s.Total)} total · {Interlocked.Read(ref s.Failed)} failed";

        private static void Push(double[] hist, double v)
        {
            Array.Copy(hist, 1, hist, 0, hist.Length - 1);
            hist[^1] = v;
        }

        private (string, string) LinkText(AdapterInfo? a, string title, string kind)
        {
            if (a == null) return (title, $"No {kind} adapter found");
            if (!a.IsUp) return (title, "Not connected");
            if (a.IPv4 == null) return (title, "No IPv4 address");
            return (title, a.IPv4.ToString());
        }

        private double Rate(AdapterInfo? a, double dt, bool first)
        {
            if (a == null) return 0;
            double rx = 0;
            if (_lastBytes.TryGetValue(a.Id, out var last) && !first)
                rx = Math.Max(0, a.BytesReceived - last.rx) / dt / MiB;
            _lastBytes[a.Id] = (a.BytesReceived, a.BytesSent);
            return rx;
        }

        /// <summary>Speeds for the tray tooltip while the UI timer is stopped.</summary>
        public string TooltipNow()
        {
            if (_uiVisible) return TrayText;
            double now = _clock.Elapsed.TotalSeconds;
            double dt = _lastT == 0 ? 1 : now - _lastT;
            if (dt < 0.8) return TrayText;
            bool first = _lastT == 0;
            _lastT = now;
            RefreshAdapters();
            double l = Rate(_lan, dt, first), w = Rate(_wifi, dt, first);
            TrayText = first ? "NetSplit" : $"NetSplit\nLAN {l:0.0} MB/s · Wi‑Fi {w:0.0} MB/s" + (BoostOn ? "\nBoost on" : "");
            return TrayText;
        }

        private bool _pinging;

        private async Task PingLinksAsync()
        {
            if (_pinging) return;
            _pinging = true;
            try
            {
                var lt = LinkProbe.PingAsync(_lanBind);
                var wt = LinkProbe.PingAsync(_wifiBind);
                var l = await lt;
                var w = await wt;
                (LanPing, LanPingBrush) = PingText(l, _lanBind != null);
                (WifiPing, WifiPingBrush) = PingText(w, _wifiBind != null);
                Raise(nameof(LanPing), nameof(WifiPing), nameof(LanPingBrush), nameof(WifiPingBrush));
            }
            finally { _pinging = false; }
        }

        private static (string, Brush) PingText(double? ms, bool up) =>
            !up ? ("offline", Palette.Muted) : ms is double d ? ($"{d:0} ms", d < 60 ? Palette.Good : Palette.Warn) : ("no reply", Palette.Warn);

        private void UpdateConnections()
        {
            var live = Proxy.IsRunning ? Proxy.Live() : Array.Empty<ConnInfo>();
            HasConnections = live.Length > 0;
            if (live.Length == 0)
            {
                DlTitle = BoostOn ? "Waiting for IDM…" : "Nothing downloading through Boost";
                DlDetail = "";
                DlCaption = BoostOn ? $"Start a download in IDM. Each connection will show here, coloured by the link it uses."
                                    : "Turn on IDM Boost, then download with IDM to see each connection here.";
                if (DlChunks.Count > 0) DlChunks.Clear();
                if (MapChunks.Count > 0) MapChunks.Clear();
                MapTitle = "CONNECTION MAP";
                MapSummary = $"0 connections · {Interlocked.Read(ref Proxy.Stats[0].Failed) + Interlocked.Read(ref Proxy.Stats[1].Failed)} failed";
            }
            else
            {
                // The download is the host with the most bytes right now.
                var top = live.GroupBy(c => c.Host).OrderByDescending(g => g.Sum(c => c.Down)).First();
                var conns = top.OrderBy(c => c.Id).ToList();
                long max = Math.Max(1, conns.Max(c => Interlocked.Read(ref c.Down)));
                long sum = conns.Sum(c => Interlocked.Read(ref c.Down));
                int lanN = conns.Count(c => c.Route == Route.Lan), wifiN = conns.Count(c => c.Route == Route.Wifi);
                void Chunks(ObservableCollection<ChunkVm> target, int limit)
                {
                    int n = Math.Min(limit, conns.Count);
                    while (target.Count > n) target.RemoveAt(target.Count - 1);
                    for (int i = 0; i < n; i++)
                    {
                        var c = conns[i];
                        if (i == target.Count) target.Add(new ChunkVm());
                        var vm = target[i];
                        long down = Interlocked.Read(ref c.Down);
                        vm.Number = i + 1;
                        vm.LinkText = c.Route == Route.Lan ? "LAN" : c.Route == Route.Wifi ? "WIFI" : "AUTO";
                        vm.Color = c.Route == Route.Wifi ? Palette.Wifi : c.Route == Route.Lan ? Palette.Lan : Palette.Muted;
                        vm.Fill = Math.Clamp(down / (double)max, 0.03, 1);
                        vm.Tip = $"#{i + 1} · {(c.Route == Route.Lan ? "LAN" : c.Route == Route.Wifi ? "Wi‑Fi" : "Direct")} · {FormatBytes(down)}";
                    }
                }
                DlTitle = top.Key;
                DlDetail = $"{FormatBytes(sum)} · {ProxyTotalMBps:0.0} MB/s";
                DlCaption = $"{conns.Count} connection{(conns.Count == 1 ? "" : "s")} ({lanN} LAN · {wifiN} Wi‑Fi) · each block is one connection, coloured by the link it uses";
                if (_page == "dash") Chunks(DlChunks, 32);
                if (_page == "boost") Chunks(MapChunks, 48);
                MapTitle = "CONNECTION MAP · " + top.Key.ToUpperInvariant();
                MapSummary = $"{live.Length} connection{(live.Length == 1 ? "" : "s")} · {Interlocked.Read(ref Proxy.Stats[0].Failed) + Interlocked.Read(ref Proxy.Stats[1].Failed)} failed";
            }
            Raise(nameof(DlTitle), nameof(DlDetail), nameof(DlCaption), nameof(MapTitle), nameof(MapSummary), nameof(HasConnections));
        }

        private void UpdateAppTraffic(double dt)
        {
            try
            {
                var byApp = new Dictionary<AppEntry, List<int>>();
                var pids = new HashSet<int>();
                foreach (var a in Apps)
                {
                    var list = Proc.Ids(Path.GetFileNameWithoutExtension(a.Path));
                    foreach (var id in list) pids.Add(id);
                    byApp[a] = list;
                    a.Running = list.Count > 0;
                }
                var bytes = _appTraffic.Sample(pids);
                foreach (var (a, list) in byApp)
                {
                    double bps = list.Sum(id => bytes.GetValueOrDefault(id)) * 8 / dt;
                    if (!_appHist.TryGetValue(a.Id, out var h)) _appHist[a.Id] = h = new double[30];
                    Push(h, bps);
                    a.Spark = (double[])h.Clone();
                    a.LiveSpeed = list.Count == 0 ? "—" : FormatRate(bps);
                }
            }
            catch (Exception ex) { Log.Write("App traffic: " + ex.Message); }
        }

        // ================= Health =================

        private string _healthKey = "";

        public void UpdateHealth()
        {
            var items = new List<HealthItem>();
            if (!Win32.IsElevated && !PreviewOnly)
                items.Add(new HealthItem
                {
                    Text = "Not running as admin (Unblock, DNS won't work)",
                    FixText = "Restart as admin",
                    Fix = async () =>
                    {
                        if (Win32.StartElevated("--restarted")) App.Current.Quit();
                        else Error("Windows didn't allow admin rights, so nothing changed.");
                        await Task.CompletedTask;
                    },
                });
            if (BoostOn)
            {
                if (IdmConfig.Installed)
                {
                    if (IdmNeedsRestart) items.Add(new HealthItem
                    {
                        Text = "IDM needs a restart to use Boost",
                        FixText = "Restart",
                        Fix = RestartIdmAsync,
                    });
                    else if (IdmConfig.PointsAt(S.ProxyPort)) items.Add(new HealthItem { Ok = true, Text = "IDM using proxy" });
                    else items.Add(new HealthItem
                    {
                        Text = "IDM isn't using the proxy",
                        FixText = "Fix",
                        Fix = async () =>
                        {
                            IdmConfig.Enable(S.ProxyPort, St);
                            if (!S.AutoConfigIdm) { S.AutoConfigIdm = true; SaveSettings(); Raise(nameof(AutoConfigIdm)); }
                            Info("IDM now uses NetSplit's proxy." + (IdmConfig.IsRunning ? " If downloads don't split, restart IDM once." : ""));
                            await Task.CompletedTask;
                        },
                    });
                }
            }
            else if (IdmPinActive)
            {
                if (IdmNeedsRestart) items.Add(new HealthItem
                {
                    Text = $"IDM needs a restart to use {IdmPinName} only",
                    FixText = "Restart",
                    Fix = RestartIdmAsync,
                });
                else if (IdmConfig.PointsAt(PinPort)) items.Add(new HealthItem { Ok = true, Text = $"IDM on {IdmPinName} only" });
            }
            else if (IdmPoints)
            {
                items.Add(new HealthItem
                {
                    Text = "IDM points at Boost, which is off",
                    FixText = "Fix",
                    Fix = async () =>
                    {
                        IdmConfig.Disable(St);
                        Info("IDM's proxy turned off, so IDM downloads work again without Boost.");
                        Raise(nameof(IdmStatus), nameof(IdmStatusOk), nameof(IdmStatusSub));
                        await Task.CompletedTask;
                    },
                });
            }
            if (AirWanted && AirNeedsRestart)
                items.Add(new HealthItem
                {
                    Text = "Air Explorer needs a restart to use Boost",
                    FixText = "Restart",
                    Fix = RestartAirExplorerAsync,
                });
            else if (AirWanted && _airProblem != null)
                items.Add(new HealthItem { Text = "Air Explorer: " + _airProblem });
            if (!BoostOn && _proxyFailed)
            {
                items.Add(new HealthItem
                {
                    Text = $"Port {S.ProxyPort} is busy",
                    FixText = "Fix",
                    Fix = async () =>
                    {
                        S.ProxyPort = FreePort();
                        SaveSettings();
                        Raise(nameof(ProxyPort));
                        await SetBoostAsync(true);
                    },
                });
            }

            bool lanMissing = S.LanAdapterId != null && _lan == null, wifiMissing = S.WifiAdapterId != null && _wifi == null;
            if (lanMissing || wifiMissing)
                items.Add(new HealthItem
                {
                    Text = $"Chosen {(lanMissing ? "LAN" : "Wi‑Fi")} adapter not found",
                    FixText = "Fix",
                    Fix = async () =>
                    {
                        if (lanMissing) S.LanAdapterId = null;
                        if (wifiMissing) S.WifiAdapterId = null;
                        SaveSettings();
                        RefreshAdapters(full: true);
                        Raise(nameof(LanAdapterId), nameof(WifiAdapterId));
                        Info("Adapters are back on auto-detect.");
                        await Task.CompletedTask;
                    },
                });
            else if (_lanBind != null && _wifiBind != null) items.Add(new HealthItem { Ok = true, Text = "Both links online" });
            else items.Add(new HealthItem { Text = _lanBind == null && _wifiBind == null ? "No link is online" : _lanBind == null ? "LAN is not connected" : "Wi‑Fi is not connected" });

            if (S.DnsActive && DnsDrifted() is { } off)
                items.Add(new HealthItem { Text = $"{off} isn't using the chosen DNS", FixText = "Fix", Fix = ApplyDnsAsync });
            else if (S.DnsActive)
                items.Add(new HealthItem { Ok = true, Text = S.EncryptedDns && DnsService.IsWindows11 && !string.IsNullOrEmpty(CurrentProvider().DohTemplate) ? "Encrypted DNS on" : $"DNS: {CurrentProvider().Name}" });
            else
                items.Add(new HealthItem { Text = "Encrypted DNS is off", FixText = "Fix", Fix = ApplyDnsAsync });

            PartsHealth(items);
            if (DpiOn)
                items.Add(new HealthItem { Ok = true, Text = $"Unblock on ({DpiEngineName}, {S.DpiMode})" });
            AccessHealth(items);

            var key = string.Join("|", items.Select(i => i.Key));
            if (key == _healthKey) return;
            _healthKey = key;
            Health.Clear();
            foreach (var i in items) Health.Add(i);
        }

        private static int FreePort()
        {
            foreach (var p in new[] { 1080, 1081, 1082, 10808, 10809, 20800 })
            {
                try { var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, p); l.Start(); l.Stop(); return p; } catch { }
            }
            var x = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            x.Start();
            int port = ((System.Net.IPEndPoint)x.LocalEndpoint).Port;
            x.Stop();
            return port;
        }

        // ================= Adapters =================

        private void OnNetworkChanged()
        {
            RefreshAdapters(full: true);
            bool? l = _lan?.Usable, w = _wifi?.Usable;
            if (S.ConnectionAlerts)
            {
                if (_lanWasUp == true && l != true) App.Current.TrayBalloon("LAN dropped." + (w == true && BoostOn ? " Boost keeps going on Wi‑Fi." : ""));
                else if (_lanWasUp == false && l == true) App.Current.TrayBalloon("LAN is back.");
                if (_wifiWasUp == true && w != true) App.Current.TrayBalloon("Wi‑Fi dropped." + (l == true && BoostOn ? " Boost keeps going on LAN." : ""));
                else if (_wifiWasUp == false && w == true) App.Current.TrayBalloon("Wi‑Fi is back.");
            }
            _lanWasUp = l ?? false;
            _wifiWasUp = w ?? false;
            UpdateHealth();
            Raise(nameof(BoostStatus), nameof(BoostStatusBrush));
        }

        private long _fullScanAt = -1_000_000; // "long ago" without overflowing now - _fullScanAt

        /// <summary>
        /// The full adapter scan (every interface, its addresses, gateways, DNS) runs only when Windows reports a
        /// network change, when an adapter goes up/down, or every 15 s as a safety net. Other seconds read just
        /// the two links' byte counters.
        /// </summary>
        private void RefreshAdapters(bool full = false)
        {
            long now = Environment.TickCount64;
            if (!full && now - _fullScanAt < 15000 && (_lan != null || _wifi != null)
                && (_lan == null || Adapters.RefreshCounters(_lan))
                && (_wifi == null || Adapters.RefreshCounters(_wifi)))
                return;
            _fullScanAt = now;
            AllAdapters = Adapters.Scan();
            _lan = Adapters.Pick(AllAdapters, S.LanAdapterId, false);
            _wifi = Adapters.Pick(AllAdapters, S.WifiAdapterId, true);
            _lanBind = Bind(_lan, _lanBind);
            _wifiBind = Bind(_wifi, _wifiBind);

            var key = string.Join("|", AllAdapters.Select(a => a.Id + a.Name + a.IPv4));
            if (key == _adapterKey) return;
            _adapterKey = key;
            Rebuild(LanChoices, S.LanAdapterId, "Auto-detect (first wired adapter)");
            Rebuild(WifiChoices, S.WifiAdapterId, "Auto-detect (first Wi‑Fi adapter)");
            Raise(nameof(LanAdapterId), nameof(WifiAdapterId));
        }

        private static LinkBinding? Bind(AdapterInfo? a, LinkBinding? old)
        {
            if (a is not { Usable: true } || a.IPv4 == null) return null;
            if (old != null && old.Ip.Equals(a.IPv4) && old.IfIndex == a.IfIndex) return old;
            return new LinkBinding(a.IPv4, a.IfIndex);
        }

        private void Rebuild(ObservableCollection<AdapterChoice> list, string? selected, string autoLabel)
        {
            list.Clear();
            list.Add(new AdapterChoice { Id = "", Label = autoLabel });
            foreach (var a in AllAdapters)
                list.Add(new AdapterChoice { Id = a.Id, Label = $"{a.Name} · {a.Description}{(a.IPv4 != null ? " · " + a.IPv4 : "")}" });
            if (!string.IsNullOrEmpty(selected) && list.All(c => c.Id != selected))
                list.Add(new AdapterChoice { Id = selected, Label = "Chosen adapter (not connected now)" });
        }

        // ================= Undo =================

        /// <summary>Stops everything and restores DNS, metrics and IDM. Each step runs even if another fails.</summary>
        public async Task UndoAllAsync()
        {
            var errors = new List<string>();
            await _gate.WaitAsync();
            Busy = true;
            try
            {
                try { Proxy.Stop(); PinProxy.Stop(); } catch (Exception ex) { errors.Add("proxy: " + ex.Message); }
                _smartTimer.Change(Timeout.Infinite, Timeout.Infinite);
                S.BoostEnabled = false;
                try { if (St.Idm != null || IdmPoints) IdmConfig.Disable(St); } catch (Exception ex) { errors.Add("IDM: " + ex.Message); }
                try { SyncAir(); if (_airProblem != null && St.Air != null) errors.Add("Air Explorer: " + _airProblem); } catch (Exception ex) { errors.Add("Air Explorer: " + ex.Message); }
                try { _dpi.Stop(St.DpiPid); St.DpiPid = null; } catch (Exception ex) { errors.Add("GoodbyeDPI: " + ex.Message); }
                S.DpiEnabled = false;
                try { errors.AddRange(await DnsService.RestoreAsync(St)); } catch (Exception ex) { errors.Add("DNS: " + ex.Message); }
                try { errors.AddRange(await MetricService.RestoreAsync(St)); } catch (Exception ex) { errors.Add("metrics: " + ex.Message); }
                await UndoAccessAsync(errors);
                S.DnsActive = false;
                S.DefaultRoute = DefaultRoute.Automatic;
                S.Profile = "Normal";
                try { St.Save(); } catch { }
                SaveSettings();
            }
            finally
            {
                Busy = false;
                _gate.Release();
            }
            Log.Write("Undo all: " + (errors.Count == 0 ? "ok" : string.Join("; ", errors)));
            AddActivity("undo all", Palette.Muted);
            if (errors.Count == 0) Info("Undo complete: Boost and Unblock stopped; DNS, connection priority, IDM and Air Explorer are back to how they were; app blocks and speed limits are removed." + (St.Air != null ? " Air Explorer's transfer settings go back when you close it." : ""));
            else Error("Undo finished, but some items could not be restored yet: " + string.Join("; ", errors) + ". They stay saved; press Undo again later.");
            Raise(nameof(BoostOn), nameof(BoostStatus), nameof(BoostStatusBrush), nameof(BoostButtonText), nameof(BoostSub),
                  nameof(DpiOn), nameof(DpiTitle), nameof(DnsOn), nameof(DefaultRoute), nameof(Profile),
                  nameof(IdmStatus), nameof(IdmStatusOk), nameof(IdmStatusSub));
            RaiseDns();
            RaiseMaster();
        }

        // ================= Helpers =================

        private async Task SetAutostartAsync(bool on)
        {
            await RunGated(async () =>
            {
                if (on) await Autostart.EnableAsync(Environment.ProcessPath ?? throw new InvalidOperationException("Unknown exe path"));
                else await Autostart.DisableAsync();
                S.StartWithWindows = on;
                SaveSettings();
                Info(on ? "NetSplit will start in the tray when you sign in (no UAC prompt)." : "NetSplit won't start with Windows.");
            });
            Raise(nameof(StartWithWindows));
        }

        private async Task RunGated(Func<Task> action)
        {
            await _gate.WaitAsync();
            Busy = true;
            try { await action(); }
            catch (Exception ex)
            {
                Log.Write("Error: " + ex);
                Error(ex.Message);
            }
            finally
            {
                Busy = false;
                _gate.Release();
            }
        }

        public void SaveSettings()
        {
            if (PreviewOnly) return;
            try { Store.Save(Store.SettingsPath, S); }
            catch (Exception ex) { Log.Write("Settings save failed: " + ex.Message); }
        }

        public void Info(string m) { MessageIsError = false; Message = m; }
        public void Error(string m) { MessageIsError = true; Message = m; }

        private static void Ui(Action a)
        {
            var d = Application.Current?.Dispatcher;
            if (d == null) return;
            if (d.CheckAccess()) a();
            else d.BeginInvoke(a);
        }

        public static string FormatRate(double bitsPerSec)
        {
            if (bitsPerSec >= 1e9) return $"{bitsPerSec / 1e9:0.00} Gbps";
            if (bitsPerSec >= 1e6) return $"{bitsPerSec / 1e6:0.0} Mbps";
            if (bitsPerSec >= 1e3) return $"{bitsPerSec / 1e3:0} Kbps";
            return bitsPerSec > 0 ? "<1 Kbps" : "0 Kbps";
        }

        public static string FormatBytes(long b)
        {
            if (b >= 1L << 30) return $"{b / (double)(1L << 30):0.00} GB";
            if (b >= 1L << 20) return $"{b / (double)(1L << 20):0.0} MB";
            if (b >= 1L << 10) return $"{b / 1024.0:0} KB";
            return $"{b} B";
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Raise([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
        private void Raise(string a, string b, params string[] rest)
        {
            Raise(a);
            Raise(b);
            foreach (var n in rest) Raise(n);
        }

        // Expose a few things the pages call when they become visible.
        public void OnPageShown(string page)
        {
            Page = page;
            if (page == "dns") _ = MeasureProvidersAsync();
            if (page == "routing") LoadAppIcons();
            if (page == "settings") Raise(nameof(Tools));
            if (page == "boost") { _idmStatusKey = ""; Raise(nameof(IdmStatus), nameof(IdmStatusOk), nameof(IdmStatusSub), nameof(IdmNeedsRestart)); }
        }
    }
}
