using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NetSplit.Core;

namespace NetSplit
{
    /// <summary>Per-app access control (firewall) and speed limits (packet shaper).</summary>
    public sealed partial class Controller
    {
        private readonly Shaper _shaper = new();
        private readonly SemaphoreSlim _accessGate = new(1, 1);
        private Timer? _accessTimer;
        // "?" = not synced yet: the first pass also clears rules left from an earlier run.
        private string _firewallKey = "?", _limitKey = "";
        private string? _accessProblem, _limitProblem;
        private bool _firewallOff;

        /// <summary>Applies firewall rules and limits shortly after the last change (several clicks = one update).</summary>
        /// <summary>Snapshot test: show sample apps without saving settings or touching the firewall / driver.</summary>
        public bool PreviewOnly;

        public void SyncAccess()
        {
            if (PreviewOnly) return;
            ApplyIdmAccess();
            _accessTimer ??= new Timer(_ => _ = ApplyAccessAsync(), null, Timeout.Infinite, Timeout.Infinite);
            _accessTimer.Change(350, Timeout.Infinite);
        }

        /// <summary>IDM downloads through NetSplit's pin proxy, so its block / limits are applied there too.</summary>
        private void ApplyIdmAccess()
        {
            var rule = IdmRule;
            PinProxy.Blocked = rule?.Blocked == true;
            PinProxy.DownLimit.Rate = rule == null ? 0 : rule.DownLimit * 1_000_000;
            PinProxy.UpLimit.Rate = rule == null ? 0 : rule.UpLimit * 1_000_000;
        }

        private async Task ApplyAccessAsync()
        {
            if (!await _accessGate.WaitAsync(0)) { _accessTimer?.Change(300, Timeout.Infinite); return; }
            try
            {
                var apps = Apps.ToList();
                // ---- firewall ----
                var wants = new List<AppFirewall.Want>();
                foreach (var a in apps)
                {
                    if (string.IsNullOrEmpty(a.Path)) continue;
                    var key = a.Id.Length >= 8 ? a.Id.Substring(0, 8) : a.Id;
                    if (a.Blocked) wants.Add(new(key, a.Name, a.Path, AppFirewall.Kind.BlockAll));
                    else if (a.Only) wants.Add(new(key, a.Name, a.Path, a.Link == Link.Lan ? AppFirewall.Kind.BlockWifi : AppFirewall.Kind.BlockLan));
                }
                var fwKey = string.Join("|", wants.Select(w => $"{w.Key}:{w.Label}:{w.Path}:{w.Kind}"));
                if (fwKey != _firewallKey)
                {
                    string? problem = null;
                    if (!Win32.IsElevated)
                    {
                        if (wants.Count > 0) problem = "Blocking apps needs NetSplit to run as admin.";
                    }
                    else
                        try
                        {
                            int n = await Task.Run(() => AppFirewall.Sync(wants));
                            if (n > 0) Log.Write($"Firewall: {n} NetSplit rule(s) changed, {wants.Count} app rule(s) active");
                            _firewallKey = fwKey;
                        }
                        catch (Exception ex) { problem = "Could not change the Windows Firewall rules: " + ex.Message; Log.Write(problem); }
                    _accessProblem = problem;
                    if (problem != null) Ui(() => Error(problem));
                }
                _firewallOff = wants.Count > 0 && !await Task.Run(AppFirewall.Enabled);

                // ---- speed limits ----
                var limits = apps.Where(a => a.HasLimit && !a.Blocked && !IsIdm(a))
                                 .Select(a => (a.Path, a.DownLimit * 1_000_000, a.UpLimit * 1_000_000)).ToList();
                var limKey = string.Join("|", limits.Select(l => $"{Path.GetFileName(l.Path)}:{l.Item2}:{l.Item3}"));
                if (limKey != _limitKey)
                {
                    string? problem = null;
                    try
                    {
                        await Task.Run(() => _shaper.Update(limits));
                        _limitKey = limKey;
                    }
                    catch (Exception ex)
                    {
                        problem = (limits.Count > 0 ? "Speed limits are off: " : "") + ex.Message;
                        Log.Write("Speed limits: " + ex.Message);
                        _limitKey = "";
                    }
                    _limitProblem = limits.Count > 0 ? problem : null;
                    if (_limitProblem != null) Ui(() => Error(_limitProblem));
                }
            }
            finally
            {
                _accessGate.Release();
                Ui(UpdateHealth);
            }
        }

        private static bool IsIdm(AppEntry a) => string.Equals(Path.GetFileName(a.Path), "IDMan.exe", StringComparison.OrdinalIgnoreCase);

        /// <summary>Health rows for blocking and limits.</summary>
        private void AccessHealth(List<HealthItem> items)
        {
            if (_accessProblem != null)
                items.Add(new HealthItem { Text = _accessProblem });
            else if (_firewallOff)
                items.Add(new HealthItem { Text = "Windows Firewall is off, so app blocking has no effect" });
            else if (Apps.Any(a => a.Blocked || a.Only))
                items.Add(new HealthItem { Ok = true, Text = $"App rules active ({Apps.Count(a => a.Blocked || a.Only)})" });

            bool wantLimits = Apps.Any(a => a.HasLimit && !a.Blocked && !IsIdm(a));
            if (wantLimits && Shaper.Find() == null) { } // listed under "Missing" (PartsHealth)
            else if (_limitProblem != null)
                items.Add(new HealthItem { Text = _limitProblem, FixText = "Retry", Fix = async () => { _limitKey = "?"; SyncAccess(); await Task.CompletedTask; } });
            else if (wantLimits && _shaper.Running)
                items.Add(new HealthItem { Ok = true, Text = "Speed limits on" });
        }

        // ---------- missing parts ----------

        private bool ForceBindOk => Parts.ForceBindReady(S.ForceBindIpPath);
        private bool DpiEngineOk => IsZapret ? File.Exists(S.ZapretPath) : Parts.GoodbyeReady(S.GoodbyeDpiPath);

        /// <summary>Points NetSplit at parts that are already on this PC (shipped with it, or installed before).</summary>
        private void FindParts()
        {
            if (!Parts.GoodbyeReady(S.GoodbyeDpiPath) && Parts.FindGoodbye() is { } g) S.GoodbyeDpiPath = g;
            if (!ForceBindOk && Win32.FindForceBindIp() is { } f && Parts.ForceBindReady(f)) S.ForceBindIpPath = f;
            if (!File.Exists(S.ZapretPath) && Zapret.FindInstalled() is { } z) S.ZapretPath = z;
        }

        /// <summary>One Health row for everything that is missing, with one button that gets it all.</summary>
        private void PartsHealth(List<HealthItem> items)
        {
            var missing = new List<string>();
            if (Shaper.Find() == null) missing.Add("speed limit driver");
            if (Apps.Count > 0 && !ForceBindOk) missing.Add("ForceBindIP");
            if (Apps.Count > 0 && !Parts.HasVcRuntime) missing.Add("Visual C++ runtime");
            if (!DpiEngineOk && (!IsZapret || S.DpiEnabled || S.MasterMemory[2])) missing.Add(DpiEngineName);
            if (missing.Count > 0)
                items.Add(new HealthItem { Text = "Missing: " + string.Join(", ", missing), FixText = "Fix all", Fix = RepairAsync });
        }

        /// <summary>"Fix all" / "Repair": gets every missing part, then puts it to use.</summary>
        public async Task RepairAsync()
        {
            var errors = new List<string>();
            await RunGated(async () =>
            {
                Info("Checking NetSplit's parts…");
                errors = await Task.Run(() => Parts.RepairAsync(m => Ui(() => Info(m))));
                FindParts();
                SaveSettings();
            });
            if (IsZapret && !DpiEngineOk && (S.DpiEnabled || S.MasterMemory[2]))
            {
                await DownloadZapretAsync(); // asks about Defender when that blocks it
                if (!DpiEngineOk) errors.Add("Zapret: not installed, see the Unblock page");
            }
            _limitKey = "?";
            SyncAccess();
            Raise(nameof(Tools), nameof(ForceBindIpPath));
            RaiseDpi();
            if (errors.Count == 0) Info("All parts are in place. Nothing is missing.");
            else Error("Some parts are still missing. " + string.Join("; ", errors) + ".");
        }
        /// <summary>Undo all: removes every NetSplit firewall rule and all limits.</summary>
        private async Task UndoAccessAsync(List<string> errors)
        {
            foreach (var a in Apps) { a.Blocked = false; a.Only = false; a.DownLimit = 0; a.UpLimit = 0; }
            ApplyIdmAccess();
            await _accessGate.WaitAsync();
            try
            {
                await Task.Run(() =>
                {
                    try { _shaper.Stop(); } catch (Exception ex) { lock (errors) errors.Add("speed limits: " + ex.Message); }
                    if (!Win32.IsElevated) return;
                    try { AppFirewall.RemoveAll(); } catch (Exception ex) { lock (errors) errors.Add("firewall rules: " + ex.Message); }
                });
                _limitKey = "";
                _firewallKey = "";
                _limitProblem = _accessProblem = null;
            }
            finally { _accessGate.Release(); }
        }
    }
}
