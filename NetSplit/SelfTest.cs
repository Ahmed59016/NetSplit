using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NetSplit.Core;

namespace NetSplit
{
    /// <summary>
    /// NetSplit.exe --selftest [report.txt]
    /// Exercises the admin-only parts (DNS + DoH, interface metrics, autostart task, Undo) on the real
    /// adapters and puts everything back. Uses its own in-memory backup state, never the app's.
    /// </summary>
    public static class SelfTest
    {
        private static readonly StringBuilder Report = new();
        private static int _fails;

        private static void Line(string s) { Report.AppendLine(s); }
        private static void Check(bool ok, string what) { Line($"[{(ok ? "PASS" : "FAIL")}] {what}"); if (!ok) _fails++; }

        public static async Task<int> RunAsync(string reportPath, string[] extra)
        {
            Line($"NetSplit self-test  {DateTime.Now:yyyy-MM-dd HH:mm:ss}  Windows build {Environment.OSVersion.Version.Build} (Windows 11: {DnsService.IsWindows11})");
            try
            {
                if (extra.Contains("serve")) await ServeTest(int.Parse(extra.SkipWhile(x => x != "serve").Skip(1).FirstOrDefault() ?? "60"));
                else if (extra.Contains("split")) await SplitTest(); // no admin needed
                else if (extra.Contains("counters")) CountersTest();
                else if (extra.Contains("air")) await AirTest(); // no admin needed
                else if (extra.Contains("zapret")) await ZapretTest();
                else if (extra.Contains("access")) await AccessTest(); // admin: firewall rules + speed limits
                else if (extra.Contains("limits")) await AccessTest(firewall: false); // admin: speed limits only
                else if (extra.Contains("parts")) await PartsTest(); // no admin; use a portable copy, it deletes and restores tools
                else if (extra.Contains("dns")) await Run(dnsOnly: true); // admin: DNS only
                else await Run();
            }
            catch (Exception ex) { Check(false, "unexpected error: " + ex); }
            Line(_fails == 0 ? "ALL PASSED" : $"{_fails} FAILED");
            try { File.WriteAllText(reportPath, Report.ToString()); } catch { }
            return _fails == 0 ? 0 : 1;
        }

        // ---------- App access (firewall) and speed limits ----------
        //
        // Uses a private copy of Windows' curl.exe as the "app", so no real program is touched, and its own
        // firewall group, so the user's NetSplit rules stay as they are. Everything is removed at the end.

        private const string TestGroup = "NetSplit self-test";

        private static async Task<(int exit, string output)> Curl(string exe, string args, int timeoutSec = 40)
        {
            var r = await Shell.RunAsync(exe, $"-s -S --max-time {timeoutSec} {args}", (timeoutSec + 10) * 1000);
            return (r.ExitCode, (r.Out + " " + r.Err).Trim());
        }

        private static async Task AccessTest(bool firewall = true)
        {
            var all = Adapters.Scan();
            var lan = Adapters.Pick(all, null, false);
            var wifi = Adapters.Pick(all, null, true);
            Line($"LAN: {lan?.Label ?? "none"}   Wi-Fi: {wifi?.Label ?? "none"}   admin: {Win32.IsElevated}");
            var dir = Path.Combine(Path.GetTempPath(), "netsplit-selftest");
            Directory.CreateDirectory(dir);
            var exe = Path.Combine(dir, "nstestapp.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "curl.exe"), exe, true);
            const string trace = "https://www.cloudflare.com/cdn-cgi/trace";
            string Bind(AdapterInfo a) => $"--interface {a.IPv4}";

            try
            {
                if (firewall)
                {
                Check(AppFirewall.Enabled(), "Windows Firewall is on");
                var (code, _) = await Curl(exe, $"-o NUL {trace}", 15);
                Check(code == 0, "test app reaches the internet before any rule");

                // Block completely
                AppFirewall.Sync(new[] { new AppFirewall.Want("selftest", "test app", exe, AppFirewall.Kind.BlockAll) }, TestGroup);
                await Task.Delay(500);
                (code, var o) = await Curl(exe, $"-o NUL {trace}", 10);
                Check(code != 0, $"Block: test app has no internet (curl exit {code})");

                // LAN only (blocked on Wi-Fi)
                if (lan != null && wifi != null)
                {
                    AppFirewall.Sync(new[] { new AppFirewall.Want("selftest", "test app", exe, AppFirewall.Kind.BlockWifi) }, TestGroup);
                    await Task.Delay(500);
                    var (viaLan, _) = await Curl(exe, $"{Bind(lan)} -o NUL {trace}", 15);
                    var (viaWifi, _) = await Curl(exe, $"{Bind(wifi)} -o NUL {trace}", 10);
                    Check(viaLan == 0 && viaWifi != 0, $"LAN only: works on LAN (exit {viaLan}), blocked on Wi-Fi (exit {viaWifi})");

                    AppFirewall.Sync(new[] { new AppFirewall.Want("selftest", "test app", exe, AppFirewall.Kind.BlockLan) }, TestGroup);
                    await Task.Delay(500);
                    (viaLan, _) = await Curl(exe, $"{Bind(lan)} -o NUL {trace}", 10);
                    (viaWifi, _) = await Curl(exe, $"{Bind(wifi)} -o NUL {trace}", 15);
                    Check(viaLan != 0 && viaWifi == 0, $"Wi-Fi only: blocked on LAN (exit {viaLan}), works on Wi-Fi (exit {viaWifi})");
                }
                else Line("(one link missing: LAN only / Wi-Fi only not tested)");

                int removed = AppFirewall.Sync(Array.Empty<AppFirewall.Want>(), TestGroup);
                await Task.Delay(500);
                (code, _) = await Curl(exe, $"-o NUL {trace}", 15);
                Check(removed == 2 && code == 0, $"rules removed ({removed}), test app online again");
                }

                // Speed limits
                const string down = "https://speed.cloudflare.com/__down?bytes=25000000";
                double Speed(string output) => double.TryParse(output.Split(' ')[0], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var v) ? v / 1e6 : -1;
                var (c0, o0) = await Curl(exe, $"-o NUL -w \"%{{speed_download}}\" {down}", 60);
                Line($"  no limit: {Speed(o0):0.00} MB/s (exit {c0})");

                using var shaper = new Shaper();
                foreach (var limit in new[] { 2.0, 0.5, 5.0 })
                {
                    shaper.Update(new[] { (exe, limit * 1e6, 0.0) });
                    var bytes = (long)(limit * 1e6 * 8); // ~8 seconds of traffic
                    double s = -1;
                    int c1 = -1;
                    string o1 = "";
                    for (int attempt = 0; attempt < 3 && s <= 0; attempt++)
                    {
                        if (attempt > 0) await Task.Delay(3000); // the speed-test server sometimes answers with an error
                        (c1, o1) = await Curl(exe, $"-f -o NUL -w \"%{{speed_download}} %{{http_code}} %{{size_download}}\" \"https://speed.cloudflare.com/__down?bytes={bytes}&r={attempt}\"", 60);
                        s = c1 == 0 ? Speed(o1) : -1;
                        if (s <= 0) Line($"  (attempt {attempt + 1}: exit {c1}, curl says '{o1}')");
                    }
                    Check(c1 == 0 && s > limit * 0.75 && s < limit * 1.15, $"download limit {limit} MB/s: measured {s:0.00} MB/s (exit {c1})");
                }

                shaper.Update(new[] { (exe, 0.0, 1e6) });
                var up = Path.Combine(dir, "up.bin");
                File.WriteAllBytes(up, new byte[6_000_000]);
                var (c2, o2) = await Curl(exe, $"-o NUL -w \"%{{speed_upload}}\" --data-binary @\"{up}\" https://speed.cloudflare.com/__up", 60);
                double su = Speed(o2);
                Check(c2 == 0 && su > 0.75 && su < 1.15, $"upload limit 1 MB/s: measured {su:0.00} MB/s (exit {c2})");

                shaper.Update(Array.Empty<(string, double, double)>());
                Check(!shaper.Running, "limits off: driver handles closed");
                var (c3, o3) = await Curl(exe, $"-o NUL -w \"%{{speed_download}}\" {down}", 60);
                Check(c3 == 0 && Speed(o3) > 3, $"after removing the limit: {Speed(o3):0.00} MB/s");
            }
            finally
            {
                if (firewall) try { AppFirewall.Sync(Array.Empty<AppFirewall.Want>(), TestGroup); } catch { }
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        /// <summary>Missing, damaged and wrong-version parts are restored or downloaded.</summary>
        private static async Task PartsTest()
        {
            if (!Store.Portable) { Check(false, "run this from a portable copy, so your own tools stay as they are"); return; }
            void Say(string m) => Line("  " + m);
            var shipped = Path.Combine(AppContext.BaseDirectory, "tools");
            bool hasShipped = Directory.Exists(shipped);
            Line($"shipped parts: {hasShipped}   VC++ runtime: {Parts.HasVcRuntime}");
            if (Directory.Exists(Store.ToolsDir)) Directory.Delete(Store.ToolsDir, true);

            if (hasShipped)
            {
                Check(Parts.FindWinDivert() == Parts.WinDivertDir, "clean PC: speed limit driver is there without a download");
                Check(Parts.GoodbyeReady(Parts.FindGoodbye()), "clean PC: GoodbyeDPI is there without a download");
                File.Copy(Path.Combine(shipped, "goodbyedpi", "WinDivert.dll"), Path.Combine(Parts.WinDivertDir, "WinDivert.dll"), true);
                Check(Parts.FindWinDivert() != null, "wrong driver version (1.4, what \"Get it\" used to install) is replaced by itself");
                File.Delete(Path.Combine(Parts.WinDivertDir, "WinDivert64.sys"));
                Check(Parts.FindWinDivert() != null && File.Exists(Path.Combine(Parts.WinDivertDir, "WinDivert64.sys")), "deleted driver file is restored by itself");
                var aside = shipped + ".aside";
                Directory.Move(shipped, aside);
                try { await Download(); } finally { Directory.Move(aside, shipped); }
            }
            else await Download();

            async Task Download()
            {
                if (Directory.Exists(Store.ToolsDir)) Directory.Delete(Store.ToolsDir, true);
                Check(Parts.FindWinDivert() == null && Parts.FindGoodbye() == null, "with every copy gone, the parts are reported missing");
                var errors = await Parts.RepairAsync(Say);
                Check(errors.Count == 0, "repair ran without errors " + string.Join("; ", errors));
                Check(Parts.FindWinDivert() != null && Parts.GoodbyeReady(Parts.FindGoodbye()), "repair downloaded the driver and GoodbyeDPI (checksums OK)");
                var fb = await Parts.GetForceBindAsync(Say, ownCopy: true);
                Check(Parts.ForceBindReady(fb), "ForceBindIP downloaded (checksums OK)");
            }
            var ps = Path.Combine(Environment.SystemDirectory, "vcruntime140.dll");
            Check(!File.Exists(ps) || Trust.IsSignedByMicrosoft(ps), "a Microsoft-signed file passes the signature check");
            Check(!Trust.IsSignedByMicrosoft(Path.Combine(Parts.WinDivertDir, "WinDivert.dll")), "an unsigned file fails the signature check");
        }

        private static async Task Run(bool dnsOnly = false)
        {
            var all = Adapters.Scan();
            var lan = Adapters.Pick(all, null, false);
            var wifi = Adapters.Pick(all, null, true);
            Line($"LAN: {lan?.Label ?? "none"}   Wi-Fi: {wifi?.Label ?? "none"} ({wifi?.IPv4})");
            var targets = new[] { lan, wifi }.Where(a => a != null).Cast<AdapterInfo>().ToList();
            if (targets.Count == 0) { Check(false, "no adapters to test"); return; }

            var st = new AppState(); // in memory only

            // ---------- Undo with nothing to undo ----------
            Check((await DnsService.RestoreAsync(st)).Count == 0 && (await MetricService.RestoreAsync(st)).Count == 0,
                  "Undo with nothing changed is a no-op without errors");

            // ---------- DNS ----------
            var before = targets.ToDictionary(a => a.Id, a => (v4: DnsService.ReadNameServer(a.Id), v6: DnsService.ReadNameServer(a.Id, true)));
            var dohBefore = await DohTable();
            Line("DNS before: " + string.Join(" | ", before.Select(kv => $"{Name(targets, kv.Key)} v4='{kv.Value.v4}' v6='{kv.Value.v6}'")));

            foreach (var provider in new[] { "Cloudflare", "AdGuard" })
            {
                var p = DnsService.Get(provider);
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    await DnsService.ApplyAsync(p, true, targets, st);
                    Line($"  switching to {provider} took {sw.ElapsedMilliseconds} ms");
                    foreach (var a in targets)
                    {
                        var v4 = DnsService.ReadNameServer(a.Id);
                        Check(v4.Contains(p.V4[0]), $"{provider}: {a.Name} DNS servers set ({v4})");
                    }
                    if (DnsService.IsWindows11)
                    {
                        var table = await DohTable();
                        var row = table.FirstOrDefault(r => r.ip == p.V4[0]);
                        Check(row.ip != null && row.auto && !row.fallback && row.template == p.DohTemplate,
                              $"{provider}: DoH on for {p.V4[0]} (auto-upgrade={row.auto}, udp fallback={row.fallback}, {row.template})");
                    }
                    var resolve = await Shell.PowerShellAsync("(Resolve-DnsName example.com -Type A -DnsOnly -QuickTimeout | Where-Object { $_.IPAddress } | Select-Object -First 1).IPAddress");
                    Check(!string.IsNullOrWhiteSpace(resolve), $"{provider}: name lookups work (example.com → {resolve})");
                }
                catch (Exception ex) { Check(false, $"{provider}: apply failed: {ex.Message}"); }
            }

            // Encryption off → DoH table back to original
            try
            {
                await DnsService.ApplyAsync(DnsService.Get("Google"), false, targets, st);
                var t = await DohTable();
                Check(SameDoh(t, dohBefore), "switching to Google without encryption leaves the DoH table as it was");
            }
            catch (Exception ex) { Check(false, "Google unencrypted failed: " + ex.Message); }

            var errs = await DnsService.RestoreAsync(st);
            Check(errs.Count == 0, "DNS undo ran without errors" + (errs.Count > 0 ? ": " + string.Join("; ", errs) : ""));
            foreach (var a in targets)
            {
                var v4 = DnsService.ReadNameServer(a.Id);
                var v6 = DnsService.ReadNameServer(a.Id, true);
                Check(Norm(v4) == Norm(before[a.Id].v4) && Norm(v6) == Norm(before[a.Id].v6),
                      $"{a.Name} DNS back to original (v4='{v4}', v6='{v6}')");
            }
            Check(SameDoh(await DohTable(), dohBefore), "DoH table back to original");
            Check(st.Dns.Count == 0 && st.DohGlobal.Count == 0 && st.DohIface.Count == 0, "no DNS backups left over after undo");

            // Restore default (DHCP) path
            try
            {
                await DnsService.ApplyAsync(DnsService.Get("Quad9"), true, targets, st);
                await DnsService.ResetToDhcpAsync(targets, st);
                foreach (var a in targets)
                    Check(DnsService.ReadNameServer(a.Id) == "", $"Restore default: {a.Name} DNS is automatic (DHCP)");
                var e2 = await DnsService.RestoreAsync(st);
                Check(e2.Count == 0 && targets.All(a => Norm(DnsService.ReadNameServer(a.Id)) == Norm(before[a.Id].v4)),
                      "Undo after Restore default puts the original DNS back");
            }
            catch (Exception ex) { Check(false, "restore default failed: " + ex.Message); }

            // ---------- Custom DNS ----------
            Check(DnsService.Validate(new CustomDns { Primary = "1.2.3" }) != null &&
                  DnsService.Validate(new CustomDns { Primary = "127.0.0.1" }) != null &&
                  DnsService.Validate(new CustomDns { Primary = "9.9.9.9", Doh = "http://not-https/dns-query" }) != null &&
                  DnsService.Validate(new CustomDns { Primary = "9.9.9.9", Secondary = "149.112.112.112", Doh = "https://dns.quad9.net/dns-query" }) == null,
                  "custom DNS validation rejects bad addresses and accepts good ones");
            try
            {
                var custom = DnsService.FromCustom(new CustomDns { Primary = "9.9.9.9", Secondary = "149.112.112.112", Doh = "https://dns.quad9.net/dns-query" });
                await DnsService.ApplyAsync(custom, true, targets, st);
                foreach (var a in targets)
                    Check(DnsService.ReadNameServer(a.Id).Contains("9.9.9.9"), $"custom DNS set on {a.Name} ({DnsService.ReadNameServer(a.Id)})");
                var r = await Shell.PowerShellAsync("(Resolve-DnsName example.com -Type A -DnsOnly -ErrorAction Stop | Select-Object -First 1).IPAddress");
                Check(!string.IsNullOrWhiteSpace(r), $"name lookups work with custom DNS (example.com → {r.Trim()})");
            }
            catch (Exception ex) { Check(false, "custom DNS apply failed: " + ex.Message); }
            var ce = await DnsService.RestoreAsync(st);
            Check(ce.Count == 0 && targets.All(a => Norm(DnsService.ReadNameServer(a.Id)) == Norm(before[a.Id].v4)) && SameDoh(await DohTable(), dohBefore),
                  "Undo after custom DNS puts DNS and the DoH table back");

            if (dnsOnly) return;

            // ---------- IDM auto-configure (HKCU\Software\DownloadManager) ----------
            if (IdmConfig.Installed)
            {
                var snap = IdmSnapshot();
                Line("IDM before: " + string.Join(", ", new[] { "bUseSocks", "SocksType", "SocksHost", "SocksPort" }.Select(n => $"{n}={(snap.TryGetValue(n, out var v) ? v.val : "(none)")}")));
                var ist = new AppState();
                try
                {
                    IdmConfig.Enable(18999, ist);
                    Check(IdmConfig.PointsAt(18999), "Boost on: IDM set to SOCKS5 127.0.0.1:18999");
                    IdmConfig.Enable(18999, ist);
                    Check(ist.Idm != null && ist.Idm.Values.GetValueOrDefault("SocksPort") == snap.GetValueOrDefault("SocksPort").val?.ToString(),
                          "turning on twice keeps IDM's original values in the backup");
                    IdmConfig.Disable(ist);
                    Check(!IdmConfig.PointsAt(18999) && ist.Idm == null, "Boost off: IDM no longer uses NetSplit's proxy");

                    // A user with their own SOCKS proxy gets it back.
                    using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\DownloadManager", true)!)
                    {
                        k.SetValue("bUseSocks", 1, Microsoft.Win32.RegistryValueKind.DWord);
                        k.SetValue("SocksType", 5, Microsoft.Win32.RegistryValueKind.DWord);
                        k.SetValue("SocksHost", "10.20.30.40", Microsoft.Win32.RegistryValueKind.String);
                        k.SetValue("SocksPort", "1081", Microsoft.Win32.RegistryValueKind.String);
                    }
                    IdmConfig.Enable(18999, ist);
                    IdmConfig.Disable(ist);
                    using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\DownloadManager")!)
                        Check(k.GetValue("SocksHost") as string == "10.20.30.40" && Convert.ToInt32(k.GetValue("SocksPort")) == 1081 && Convert.ToInt32(k.GetValue("bUseSocks")) == 1,
                              "a user's own SOCKS proxy (10.20.30.40:1081) is put back when Boost turns off");
                    var mid = IdmSnapshot();
                    Check(snap.Where(kv => kv.Key is not ("bUseSocks" or "SocksType" or "SocksHost" or "SocksPort" or "nProxyMode"))
                              .All(kv => mid.TryGetValue(kv.Key, out var m) && Equals(m.val?.ToString(), kv.Value.val?.ToString())),
                          $"no other IDM setting touched ({snap.Count} values compared)");
                }
                catch (Exception ex) { Check(false, "IDM configure failed: " + ex.Message); }
                finally { IdmRestore(snap); }
                var after = IdmSnapshot();
                Check(after.Count == snap.Count && snap.All(kv => after.TryGetValue(kv.Key, out var a) && a.kind == kv.Value.kind && Equals(a.val?.ToString(), kv.Value.val?.ToString())),
                      "IDM's registry is exactly as it was before the test");
            }
            else Line("[SKIP] IDM not installed for this user");

            // ---------- Interface metrics ----------
            var pref = wifi ?? lan!;
            var other = pref == wifi ? lan : wifi;
            var mBefore = await MetricService.ReadAsync(pref.Id);
            Line("Metrics before: " + string.Join(", ", mBefore.Select(m => $"{m.Family}={m.Metric}{(m.Automatic ? " (auto)" : "")}")));
            try
            {
                await MetricService.PreferAsync(pref, other, st);
                var mid = await MetricService.ReadAsync(pref.Id);
                Check(mid.Any(m => m.Family == "IPv4" && m.Metric == MetricService.PreferredMetric && !m.Automatic),
                      $"{pref.Name} IPv4 metric set to {MetricService.PreferredMetric}");
                await MetricService.PreferAsync(pref, other, st); // second call must not overwrite the saved originals
                Check(st.Metrics.Where(m => m.Guid == pref.Id).All(m => mBefore.Any(b => b.Family == m.Family && b.Metric == m.Metric && b.Automatic == m.Automatic)),
                      "applying twice keeps the original metrics in the backup");
            }
            catch (Exception ex) { Check(false, "metric change failed: " + ex.Message); }
            var mErr = await MetricService.RestoreAsync(st);
            Check(mErr.Count == 0, "metric undo ran without errors" + (mErr.Count > 0 ? ": " + string.Join("; ", mErr) : ""));
            var mAfter = await MetricService.ReadAsync(pref.Id);
            Check(mBefore.All(b => mAfter.Any(a => a.Family == b.Family && a.Automatic == b.Automatic && (b.Automatic || a.Metric == b.Metric))),
                  "metrics back to original: " + string.Join(", ", mAfter.Select(m => $"{m.Family}={m.Metric}{(m.Automatic ? " (auto)" : "")}")));

            // ---------- Autostart task ----------
            bool wasOn = await Autostart.IsEnabledAsync();
            if (!wasOn)
            {
                try
                {
                    await Autostart.EnableAsync(Environment.ProcessPath!);
                    var xml = await Shell.PowerShellAsync("$t = Get-ScheduledTask -TaskName 'NetSplit'; \"$($t.Principal.RunLevel)|$($t.Triggers[0].CimClass.CimClassName)|$($t.Actions[0].Execute) $($t.Actions[0].Arguments)\"");
                    Check(xml.StartsWith("Highest|MSFT_TaskLogonTrigger"), $"autostart task created: {xml}");
                }
                catch (Exception ex) { Check(false, "autostart enable failed: " + ex.Message); }
                await Autostart.DisableAsync();
                Check(!await Autostart.IsEnabledAsync(), "autostart task removed again");
            }
            else Line("[SKIP] autostart task already exists; left untouched");

            // ---------- GoodbyeDPI ----------
            var settings = Store.Load<AppSettings>(Store.SettingsPath);
            var dpi = new GoodbyeDpi();
            bool missingThrew = false;
            try { await dpi.StartAsync(@"C:\nope\goodbyedpi.exe", "-9"); } catch (FileNotFoundException) { missingThrew = true; }
            Check(missingThrew && !dpi.IsRunning, "GoodbyeDPI with a wrong path gives a clear error");
            if (File.Exists(settings.GoodbyeDpiPath))
            {
                try
                {
                    await dpi.StartAsync(settings.GoodbyeDpiPath, settings.GoodbyeDpiArgs);
                    Check(dpi.IsRunning, "GoodbyeDPI started");
                }
                catch (Exception ex) { Check(false, "GoodbyeDPI start: " + ex.Message); }
                dpi.Stop(null);
                Check(!dpi.IsRunning, "GoodbyeDPI stopped");
            }
            else Line("[SKIP] goodbyedpi.exe not set in Settings, start/stop not tested");
        }

        /// <summary>Air Explorer Boost: proxy script on/off in Windows, and transfer settings on a copy of its settings file.</summary>
        /// <summary>Runs the real proxy on 1080 for a while and records every connection an app makes through it.</summary>
        private static async Task ServeTest(int seconds)
        {
            var all = Adapters.Scan();
            var lan = Adapters.Pick(all, null, false);
            var wifi = Adapters.Pick(all, null, true);
            LinkBinding? B(AdapterInfo? a) => a is { Usable: true } && a.IPv4 != null ? new LinkBinding(a.IPv4, a.IfIndex) : null;
            var lb = B(lan); var wb = B(wifi);
            var proxy = new Socks5Proxy(r => r == Route.Lan ? lb : r == Route.Wifi ? wb : null) { LanWeight = 50 };
            proxy.Message += m => Line("  proxy: " + m);
            var pinArg = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("pin="))?.Substring(4);
            if (pinArg == "wifi") proxy.Pinned = Route.Wifi;
            else if (pinArg == "lan") proxy.Pinned = Route.Lan;
            int port = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("port="))?.Substring(5) is { } ps ? int.Parse(ps) : 1080;
            proxy.PacScript = AirExplorerConfig.PacScript(port);
            proxy.Start(port);
            var seen = new Dictionary<int, ConnInfo>();
            var pacBackup = new AirBackup();
            bool pac = Environment.GetCommandLineArgs().Contains("pac");
            if (pac) { AirExplorerConfig.ApplyPac(1080, pacBackup); Line("  Windows proxy script set for the test"); }
            bool idm = Environment.GetCommandLineArgs().Contains("idm");
            var idmSnap = idm ? IdmSnapshot() : null;
            var idmState = new AppState(); // in memory only
            if (idm)
            {
                IdmConfig.Enable(port, idmState);
                using var ik = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\DownloadManager")!;
                Line($"  IDM set up by NetSplit: points at Boost = {IdmConfig.PointsAt(port)}, SocksPort [{ik.GetValueKind("SocksPort")}] '{ik.GetValue("SocksPort")}', nProxyMode {ik.GetValue("nProxyMode")}");
            }
            bool fixedProxy = Environment.GetCommandLineArgs().Contains("static");
            const string inet = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
            var saved = new Dictionary<string, object?>();
            if (fixedProxy)
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(inet, true);
                foreach (var n in new[] { "ProxyEnable", "ProxyServer", "ProxyOverride" }) saved[n] = k.GetValue(n);
                k.SetValue("ProxyServer", "127.0.0.1:1080");
                k.SetValue("ProxyOverride", "<local>");
                k.SetValue("ProxyEnable", 1, Microsoft.Win32.RegistryValueKind.DWord);
                AirExplorerConfig.NotifyInet();
                Line("  Windows fixed proxy set for the test: " + string.Join(", ", saved.Select(kv => $"{kv.Key} was '{kv.Value}'")));
            }
            try
            {
                for (int i = 0; i < seconds * 2; i++)
                {
                    await Task.Delay(500);
                    foreach (var c in proxy.Live()) seen[c.Id] = c;
                }
            }
            finally
            {
                if (pac) { AirExplorerConfig.RestorePac(pacBackup); Line("  Windows proxy script restored"); }
                if (idm && idmSnap != null)
                {
                    IdmConfig.Disable(idmState);
                    Line($"  NetSplit turned IDM's proxy off again: points at Boost = {IdmConfig.PointsAt(port)}");
                }
                if (fixedProxy)
                {
                    using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(inet, true);
                    foreach (var (n, v) in saved)
                    {
                        if (v == null) k.DeleteValue(n, false);
                        else k.SetValue(n, v, n == "ProxyEnable" ? Microsoft.Win32.RegistryValueKind.DWord : Microsoft.Win32.RegistryValueKind.String);
                    }
                    AirExplorerConfig.NotifyInet();
                    Line("  Windows fixed proxy restored");
                }
                proxy.Stop();
            }
            foreach (var c in seen.Values) Line($"  conn {c.Id}: {c.Route} {c.Host}:{c.Port} down {c.Down / 1e6:F1} MB");
            Line($"  totals: LAN {proxy.Stats[0].Down / 1e6:F1} MB ({proxy.Stats[0].Total} conns), Wi-Fi {proxy.Stats[1].Down / 1e6:F1} MB ({proxy.Stats[1].Total} conns)");
            Check(proxy.Stats[0].Total + proxy.Stats[1].Total > 0, "an app used the proxy");
        }

        /// <summary>Real proxy + real adapters: parallel downloads through it, then which adapter the bytes used.</summary>
        /// <summary>The fast per-second counter read must match .NET's full adapter scan, and cost much less.</summary>
        private static void CountersTest()
        {
            var all = Adapters.Scan();
            foreach (var a in all.Where(x => x.IsUp))
            {
                var copy = new AdapterInfo { IfIndex = a.IfIndex, IsUp = true };
                bool ok = Adapters.RefreshCounters(copy);
                var ni = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().First(n => n.Id == a.Id).GetIPStatistics();
                long dRx = Math.Abs(copy.BytesReceived - ni.BytesReceived), dTx = Math.Abs(copy.BytesSent - ni.BytesSent);
                Check(ok && dRx < 5_000_000 && dTx < 5_000_000, $"{a.Name}: fast rx {copy.BytesReceived:N0} vs .NET {ni.BytesReceived:N0}, tx {copy.BytesSent:N0} vs {ni.BytesSent:N0}");
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 200; i++) Adapters.Scan();
            double scan = sw.Elapsed.TotalMilliseconds / 200;
            var up = all.Where(x => x.IsUp).ToList();
            sw.Restart();
            for (int i = 0; i < 200; i++) foreach (var a in up) Adapters.RefreshCounters(a);
            double fast = sw.Elapsed.TotalMilliseconds / 200;
            Line($"full scan {scan:N2} ms · counters only {fast:N3} ms (per tick)");
            sw.Restart();
            for (int i = 0; i < 50; i++) { System.Diagnostics.Process.GetProcessesByName("IDMan").ToList().ForEach(p => p.Dispose()); }
            double old = sw.Elapsed.TotalMilliseconds / 50;
            sw.Restart();
            for (int i = 0; i < 50; i++) { Proc.Invalidate(); Proc.Running("IDMan"); }
            double neu = sw.Elapsed.TotalMilliseconds / 50;
            Line($"process lookup: GetProcessesByName {old:N2} ms · Toolhelp {neu:N2} ms");
        }

        private static async Task SplitTest()
        {
            var all = Adapters.Scan();
            var lan = Adapters.Pick(all, null, false);
            var wifi = Adapters.Pick(all, null, true);
            Line($"LAN: {lan?.Label} {lan?.IPv4} idx {lan?.IfIndex} usable={lan?.Usable}   Wi-Fi: {wifi?.Label} {wifi?.IPv4} idx {wifi?.IfIndex} usable={wifi?.Usable}");
            LinkBinding? B(AdapterInfo? a) => a is { Usable: true } && a.IPv4 != null ? new LinkBinding(a.IPv4, a.IfIndex) : null;
            var lb = B(lan); var wb = B(wifi);
            const int port = 18791;
            var proxy = new Socks5Proxy(r => r == Route.Lan ? lb : r == Route.Wifi ? wb : null) { LanWeight = 50 };
            proxy.Message += m => Line("  proxy: " + m);
            proxy.Start(port);
            long Rx(AdapterInfo? a) => Adapters.Scan().FirstOrDefault(x => x.Id == a?.Id)?.BytesReceived ?? 0;
            long lan0 = Rx(lan), wifi0 = Rx(wifi);
            try
            {
                using var http = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler
                {
                    Proxy = new System.Net.WebProxy($"http://127.0.0.1:{port}"), UseProxy = true,
                    PooledConnectionLifetime = TimeSpan.Zero, MaxConnectionsPerServer = 16,
                }) { Timeout = TimeSpan.FromSeconds(60) };
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var jobs = Enumerable.Range(0, 8).Select(async i =>
                {
                    try
                    {
                        var data = await http.GetByteArrayAsync($"https://speed.cloudflare.com/__down?bytes=8000000&n={i}");
                        return data.Length;
                    }
                    catch (Exception ex) { Line($"  download {i} failed: {ex.GetBaseException().Message}"); return 0; }
                });
                var sizes = await Task.WhenAll(jobs);
                sw.Stop();
                Line($"  8 downloads: {sizes.Sum() / 1e6:F1} MB in {sw.Elapsed.TotalSeconds:F1} s");
            }
            finally { proxy.Stop(); }
            long dl = Rx(lan) - lan0, dw = Rx(wifi) - wifi0;
            Line($"  proxy counted: LAN {proxy.Stats[0].Down / 1e6:F1} MB ({proxy.Stats[0].Total} conns, {proxy.Stats[0].Failed} failed), Wi-Fi {proxy.Stats[1].Down / 1e6:F1} MB ({proxy.Stats[1].Total} conns, {proxy.Stats[1].Failed} failed), Direct {proxy.Stats[2].Down / 1e6:F1} MB");
            Line($"  adapter counters: {lan?.Name} +{dl / 1e6:F1} MB, {wifi?.Name} +{dw / 1e6:F1} MB");
            Check(dl > 10_000_000 && dw > 10_000_000, "both adapters carried real download traffic");
        }

        private static async Task AirTest()
        {
            const string inetKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
            Dictionary<string, (object?, Microsoft.Win32.RegistryValueKind)> InetSnap()
            {
                var d = new Dictionary<string, (object?, Microsoft.Win32.RegistryValueKind)>();
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(inetKey)!;
                foreach (var n in new[] { "AutoConfigURL", "ProxyEnable", "ProxyServer", "ProxyOverride" })
                    if (k.GetValue(n) is { } v) d[n] = (v, k.GetValueKind(n));
                return d;
            }
            bool Same(Dictionary<string, (object?, Microsoft.Win32.RegistryValueKind)> a, Dictionary<string, (object?, Microsoft.Win32.RegistryValueKind)> b) =>
                a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var o) && Equals(o.Item1?.ToString(), kv.Value.Item1?.ToString()) && o.Item2 == kv.Value.Item2);

            Line($"Air Explorer installed: {AirExplorerConfig.Installed}, running: {AirExplorerConfig.IsRunning}");
            var inetBefore = InetSnap();
            Line("Windows proxy before: " + (inetBefore.Count == 0 ? "(none)" : string.Join(", ", inetBefore.Select(kv => $"{kv.Key}={kv.Value.Item1}"))));
            var foreign = AirExplorerConfig.ForeignProxy(1080);
            if (foreign != null) { Line("[SKIP] proxy script test: Windows already uses a " + foreign); }
            else
            {
                int port = 18990;
                var proxy = new Socks5Proxy(_ => null) { PacScript = AirExplorerConfig.PacScript(port) };
                proxy.Start(port);
                var b = new AirBackup();
                try
                {
                    using (var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false }))
                    {
                        var pac = await http.GetStringAsync(AirExplorerConfig.PacUrl(port));
                        Check(pac.Contains("FindProxyForURL") && pac.Contains("googleapis.com") && pac.Contains($"PROXY 127.0.0.1:{port}; DIRECT"),
                              $"Boost serves the proxy script at {AirExplorerConfig.PacUrl(port)} ({pac.Length} bytes)");
                    }
                    AirExplorerConfig.ApplyPac(port, b);
                    Check(AirExplorerConfig.PacActive(port), "Windows proxy set to NetSplit's script");
                    // Air Explorer is a .NET Framework app: ask .NET Framework (Windows PowerShell 5.1) what proxy it would use.
                    var r = await Shell.PowerShellAsync(
                        "$p=[System.Net.WebRequest]::GetSystemWebProxy(); " +
                        "'{0}|{1}|{2}' -f $p.GetProxy('https://www.googleapis.com/upload/drive/v3/files').AbsoluteUri, $p.GetProxy('https://content.dropboxapi.com/2/files/download').AbsoluteUri, $p.GetProxy('https://example.com/').AbsoluteUri");
                    var parts = r.Trim().Split('|');
                    Line("  .NET Framework proxy for googleapis / dropboxapi / example.com: " + r.Trim());
                    Check(parts.Length == 3 && parts[0].StartsWith($"http://127.0.0.1:{port}") && parts[1].StartsWith($"http://127.0.0.1:{port}"),
                          "Google Drive and Dropbox traffic goes through Boost");
                    Check(parts.Length == 3 && parts[2].StartsWith("https://example.com"), "other sites stay direct");
                }
                catch (Exception ex) { Check(false, "proxy script test failed: " + ex.Message); }
                finally
                {
                    try { AirExplorerConfig.RestorePac(b); } catch (Exception ex) { Check(false, "restore failed: " + ex.Message); }
                    proxy.Stop();
                }
                Check(Same(inetBefore, InetSnap()) && !AirExplorerConfig.PacActive(port), "Windows proxy settings are exactly as before");
            }

            // Transfer settings on a copy of the real file.
            var real = Path.Combine(AirExplorerConfig.Dir, "airexplorer.xml");
            if (File.Exists(real))
            {
                var copy = Path.Combine(Path.GetTempPath(), "netsplit-airtest.xml");
                File.Copy(real, copy, true);
                AirExplorerConfig.XmlPathOverride = copy;
                try
                {
                    var before = AirProps(copy);
                    var b = new AirBackup();
                    AirExplorerConfig.ApplyTransfers(8, b);
                    var mid = AirProps(copy);
                    Check(mid["SimultaneousDownloads"] == "8" && mid["SimultaneousUploads"] == "8" && mid["SimultaneousDownloadsLarge"] == "8" &&
                          mid["SimultaneousUploadsLarge"] == "8" && mid["EnableParallelChunks"] == "True",
                          $"Boost on: 8 simultaneous transfers and parallel segments (were {before.GetValueOrDefault("SimultaneousDownloads")} and {before.GetValueOrDefault("EnableParallelChunks")})");
                    Check(before.Where(kv => !b.Xml.ContainsKey(kv.Key)).All(kv => mid.GetValueOrDefault(kv.Key) == kv.Value), $"no other Air Explorer setting touched ({before.Count} compared)");
                    AirExplorerConfig.ApplyTransfers(8, b);
                    Check(b.Xml.GetValueOrDefault("SimultaneousDownloads") == before.GetValueOrDefault("SimultaneousDownloads"), "applying twice keeps the original values in the backup");
                    AirExplorerConfig.RestoreTransfers(b);
                    var after = AirProps(copy);
                    Check(after.Count == before.Count && before.All(kv => after.GetValueOrDefault(kv.Key) == kv.Value), "Boost off: all Air Explorer settings are back as they were");
                    Check(System.Xml.Linq.XDocument.Load(copy).Root?.Name == "AirExplorer", "settings file is still valid for Air Explorer");
                }
                catch (Exception ex) { Check(false, "Air Explorer settings test failed: " + ex.Message); }
                finally { AirExplorerConfig.XmlPathOverride = null; try { File.Delete(copy); } catch { } }
            }
            else Line("[SKIP] airexplorer.xml not found");
        }

        /// <summary>Real Zapret install from GitHub; then, if installed and elevated, each preset starts and stops.</summary>
        private static async Task ZapretTest()
        {
            string? exe = Zapret.FindInstalled();
            if (exe == null)
            {
                try
                {
                    exe = await Zapret.DownloadAsync(m => Line("  " + m));
                    Check(File.Exists(exe), "Zapret downloaded, checksums verified: " + exe);
                }
                catch (DefenderBlockedException ex)
                {
                    Check(true, "Defender block recognised and reported as DefenderBlockedException (" + ex.InnerException?.Message.Trim() + ")");
                    Check(!Directory.EnumerateFiles(ex.Folder, "*.zip").Any(), "no partial download left behind");
                    return;
                }
            }
            else Line("Zapret already installed: " + exe);
            if (!Win32.IsElevated) { Line("[SKIP] presets: not running as admin"); return; }
            foreach (var mode in new[] { "Recommended", "Compatible", "Light" })
            {
                var dpi = new GoodbyeDpi();
                var lines = new List<string>();
                dpi.Output += l => { lock (lines) lines.Add(l); };
                try
                {
                    var pid = await dpi.StartAsync(exe!, Zapret.Args(mode), "Zapret");
                    await Task.Delay(1500);
                    Check(dpi.IsRunning, $"Zapret {mode} runs (PID {pid})");
                    using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) })
                    {
                        var r = await http.GetAsync("https://www.cloudflare.com/cdn-cgi/trace");
                        Check(r.IsSuccessStatusCode, $"HTTPS still works with Zapret {mode}");
                    }
                }
                catch (Exception ex) { Check(false, $"Zapret {mode}: {ex.Message} | {string.Join(" / ", lines.Take(5))}"); }
                finally { dpi.Stop(null); }
                Check(!dpi.IsRunning && System.Diagnostics.Process.GetProcessesByName("winws").Length == 0, $"Zapret {mode} stopped");
            }
        }

        private static Dictionary<string, string?> AirProps(string file) =>
            System.Xml.Linq.XDocument.Load(file).Root!.Element("properties")!.Elements("property")
                .GroupBy(e => (string)e.Attribute("key")!)
                .ToDictionary(g => g.Key, g => (string?)(g.First().Attribute("value")?.Value ?? string.Join("\n", g.First().Elements("entry").Select(x => x.Value))));

        private static Dictionary<string, (object? val, Microsoft.Win32.RegistryValueKind kind)> IdmSnapshot()
        {
            var d = new Dictionary<string, (object?, Microsoft.Win32.RegistryValueKind)>();
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\DownloadManager");
            if (k == null) return d;
            foreach (var n in k.GetValueNames())
            {
                var v = k.GetValue(n, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames);
                d[n] = (v is byte[] b ? Convert.ToBase64String(b) : v is string[] s ? string.Join("\n", s) : v, k.GetValueKind(n));
            }
            return d;
        }

        /// <summary>Puts the four proxy values back exactly (or deletes them if they did not exist).</summary>
        private static void IdmRestore(Dictionary<string, (object? val, Microsoft.Win32.RegistryValueKind kind)> snap)
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\DownloadManager", true);
            if (k == null) return;
            foreach (var n in new[] { "bUseSocks", "SocksType", "SocksHost", "SocksPort", "nProxyMode" })
            {
                if (snap.TryGetValue(n, out var v) && v.val != null) k.SetValue(n, v.val, v.kind);
                else k.DeleteValue(n, false);
            }
        }

        private static string Name(List<AdapterInfo> l, string id) => l.FirstOrDefault(a => a.Id == id)?.Name ?? id;

        private static string Norm(string s) => string.Join(",", DnsService.SplitList(s));

        private static async Task<List<(string ip, bool auto, bool fallback, string template)>> DohTable()
        {
            var list = new List<(string, bool, bool, string)>();
            if (!DnsService.IsWindows11) return list;
            var json = await Shell.PowerShellAsync(
                "$r = @(Get-DnsClientDohServerAddress | ForEach-Object { [pscustomobject]@{ I = \"$($_.ServerAddress)\"; A = [bool]$_.AutoUpgrade; F = [bool]$_.AllowFallbackToUdp; T = \"$($_.DohTemplate)\" } }); ConvertTo-Json -InputObject $r -Compress");
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            foreach (var e in doc.RootElement.EnumerateArray())
                list.Add((e.GetProperty("I").GetString()!, e.GetProperty("A").GetBoolean(), e.GetProperty("F").GetBoolean(), e.GetProperty("T").GetString()!));
            return list;
        }

        private static bool SameDoh(List<(string ip, bool auto, bool fallback, string template)> a, List<(string ip, bool auto, bool fallback, string template)> b) =>
            a.OrderBy(x => x.ip).SequenceEqual(b.OrderBy(x => x.ip));
    }
}
