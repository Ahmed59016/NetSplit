using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace NetSplit.Core
{
    /// <summary>
    /// Per-app internet access with Windows Firewall rules: block an app completely, or keep it off one link
    /// ("LAN only" blocks it on Wi‑Fi, "Wi‑Fi only" blocks it on wired networks). The rules are ordinary
    /// firewall rules in the group "NetSplit", so they keep working after a restart and whether or not the app
    /// was started from NetSplit. Undo all and removing the app delete them again.
    /// </summary>
    public static class AppFirewall
    {
        public const string Group = "NetSplit";

        public enum Kind { BlockAll, BlockWifi, BlockLan }

        public sealed record Want(string Key, string Label, string Path, Kind Kind);

        private static dynamic Policy() =>
            Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!)!;

        private static string Iface(Kind k) => k switch { Kind.BlockWifi => "Wireless", Kind.BlockLan => "Lan", _ => "All" };

        private static string What(Kind k) => k switch
        {
            Kind.BlockWifi => "LAN only (blocked on Wi‑Fi)",
            Kind.BlockLan => "Wi‑Fi only (blocked on wired)",
            _ => "blocked",
        };

        private static string RuleName(Want w, bool inbound) => $"NetSplit · {w.Label} · {What(w.Kind)} [{w.Key}{(inbound ? " in" : " out")}]";

        /// <summary>Makes the NetSplit firewall rules match the list exactly. Returns how many rules changed.</summary>
        public static int Sync(IReadOnlyList<Want> wants, string group = Group)
        {
            var pol = Policy();
            var rules = pol.Rules;
            var have = new Dictionary<string, string>(StringComparer.Ordinal); // name -> app path
            foreach (dynamic r in (IEnumerable)rules)
            {
                string? g = null;
                try { g = r.Grouping; } catch { }
                if (g != group) continue;
                string name = r.Name;
                string app = "";
                try { app = r.ApplicationName ?? ""; } catch { }
                have[name] = app;
            }

            var desired = new Dictionary<string, (Want w, bool inbound)>(StringComparer.Ordinal);
            foreach (var w in wants)
            {
                desired[RuleName(w, false)] = (w, false);
                desired[RuleName(w, true)] = (w, true);
            }

            int changed = 0;
            foreach (var (name, app) in have)
            {
                if (desired.TryGetValue(name, out var d) && string.Equals(d.w.Path, app, StringComparison.OrdinalIgnoreCase)) continue;
                rules.Remove(name);
                changed++;
            }
            foreach (var (name, (w, inbound)) in desired)
            {
                if (have.TryGetValue(name, out var app) && string.Equals(w.Path, app, StringComparison.OrdinalIgnoreCase)) continue;
                dynamic r = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", true)!)!;
                r.Name = name;
                r.Description = $"Added by NetSplit for {w.Path}. Change it in NetSplit (App routing); Undo all removes it.";
                r.ApplicationName = w.Path;
                r.Action = 0;                    // NET_FW_ACTION_BLOCK
                r.Direction = inbound ? 1 : 2;   // NET_FW_RULE_DIR_IN / OUT
                r.InterfaceTypes = Iface(w.Kind);
                r.Profiles = 0x7FFFFFFF;         // all profiles
                r.Grouping = group;
                r.Enabled = true;
                rules.Add(r);
                changed++;
            }
            return changed;
        }

        /// <summary>Deletes every NetSplit firewall rule.</summary>
        public static int RemoveAll() => Sync(Array.Empty<Want>());

        /// <summary>False when Windows Firewall is off for the current network, so the rules have no effect.</summary>
        public static bool Enabled()
        {
            try
            {
                var pol = Policy();
                int cur = pol.CurrentProfileTypes;
                foreach (int p in new[] { 1, 2, 4 })
                    if ((cur & p) != 0 && !(bool)pol.FirewallEnabled[p]) return false;
                return true;
            }
            catch { return true; }
        }
    }
}
