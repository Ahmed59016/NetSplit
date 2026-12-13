using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace NetSplit.Core
{
    /// <summary>
    /// "Default connection for everything else": gives the preferred adapter a low interface metric and the
    /// other one a high metric. Original metrics are saved first and restored by Undo / Automatic.
    /// </summary>
    public static class MetricService
    {
        public const int PreferredMetric = 5;
        public const int OtherMetric = 100;

        public static async Task PreferAsync(AdapterInfo preferred, AdapterInfo? other, AppState st)
        {
            await BackupAsync(preferred, st);
            if (other != null) await BackupAsync(other, st);
            st.Save();

            var sb = new StringBuilder(Shell.Prelude);
            sb.AppendLine(SetLine(preferred.Id, PreferredMetric));
            if (other != null) sb.AppendLine(SetLine(other.Id, OtherMetric));
            await Shell.PowerShellAsync(sb.ToString());
            Log.Write($"Metrics: {preferred.Name}={PreferredMetric}" + (other != null ? $", {other.Name}={OtherMetric}" : ""));
        }

        private static string SetLine(string guid, int metric) =>
            $"$i = Get-Idx {Shell.Q(guid)}; if ($null -eq $i) {{ throw 'Adapter {guid} not found' }}\n" +
            $"Set-NetIPInterface -InterfaceIndex $i -AddressFamily IPv4 -InterfaceMetric {metric}\n" +
            $"try {{ Set-NetIPInterface -InterfaceIndex $i -AddressFamily IPv6 -InterfaceMetric {metric} }} catch {{ }}";

        /// <summary>Reads and saves the adapter's current metrics, only the first time NetSplit touches it.</summary>
        public static async Task BackupAsync(AdapterInfo a, AppState st)
        {
            if (st.Metrics.Any(m => m.Guid.Equals(a.Id, StringComparison.OrdinalIgnoreCase))) return;
            foreach (var m in await ReadAsync(a.Id)) st.Metrics.Add(m);
        }

        public static async Task<List<MetricBackup>> ReadAsync(string guid)
        {
            var script = Shell.Prelude +
                $"$i = Get-Idx {Shell.Q(guid)}; if ($null -eq $i) {{ '[]'; return }}\n" +
                "$r = @(Get-NetIPInterface -InterfaceIndex $i -ErrorAction SilentlyContinue | ForEach-Object { " +
                "[pscustomobject]@{ F = \"$($_.AddressFamily)\"; M = [int]$_.InterfaceMetric; A = \"$($_.AutomaticMetric)\" } })\n" +
                "ConvertTo-Json -InputObject $r -Compress";
            var json = await Shell.PowerShellAsync(script);
            var list = new List<MetricBackup>();
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                list.Add(new MetricBackup
                {
                    Guid = guid,
                    Family = e.GetProperty("F").GetString() ?? "IPv4",
                    Metric = e.GetProperty("M").GetInt32(),
                    Automatic = string.Equals(e.GetProperty("A").GetString(), "Enabled", StringComparison.OrdinalIgnoreCase),
                });
            }
            return list;
        }

        /// <summary>Puts every saved metric back. Never throws; returns problems as text.</summary>
        public static async Task<List<string>> RestoreAsync(AppState st)
        {
            var errors = new List<string>();
            foreach (var group in st.Metrics.GroupBy(m => m.Guid, StringComparer.OrdinalIgnoreCase).ToList())
            {
                var sb = new StringBuilder(Shell.Prelude);
                sb.AppendLine($"$i = Get-Idx {Shell.Q(group.Key)}; if ($null -eq $i) {{ throw 'adapter is not on this PC right now' }}");
                foreach (var m in group)
                {
                    var fam = m.Family == "IPv6" ? "IPv6" : "IPv4";
                    var set = m.Automatic
                        ? $"Set-NetIPInterface -InterfaceIndex $i -AddressFamily {fam} -AutomaticMetric Enabled"
                        : $"Set-NetIPInterface -InterfaceIndex $i -AddressFamily {fam} -InterfaceMetric {m.Metric}";
                    sb.AppendLine(fam == "IPv6" ? $"try {{ {set} }} catch {{ }}" : set);
                }
                try
                {
                    await Shell.PowerShellAsync(sb.ToString());
                    st.Metrics.RemoveAll(m => m.Guid.Equals(group.Key, StringComparison.OrdinalIgnoreCase));
                    st.Save();
                    Log.Write($"Metrics restored for {group.Key}");
                }
                catch (Exception ex)
                {
                    errors.Add($"metrics for adapter {group.Key}: {ex.Message}");
                    Log.Write($"Metric restore failed for {group.Key}: {ex.Message}");
                }
            }
            return errors;
        }
    }
}
