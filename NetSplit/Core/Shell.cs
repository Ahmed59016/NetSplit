using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NetSplit.Core
{
    public sealed class ShellResult
    {
        public int ExitCode;
        public string Out = "";
        public string Err = "";
    }

    /// <summary>Runs hidden processes and PowerShell scripts.</summary>
    public static class Shell
    {
        public static async Task<ShellResult> RunAsync(string file, string args, int timeoutMs = 60000)
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}");
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await p.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                throw new TimeoutException($"{Path.GetFileName(file)} did not finish in time.");
            }
            return new ShellResult { ExitCode = p.ExitCode, Out = await o, Err = await e };
        }

        /// <summary>Runs a script in Windows PowerShell. Throws with the script's error text if it fails.</summary>
        public static async Task<string> PowerShellAsync(string script, int timeoutMs = 90000)
        {
            // Errors are written as plain text with a marker, so the real message always reaches the user.
            var full = "$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';" +
                       "[Console]::OutputEncoding=[Text.Encoding]::UTF8;\n" +
                       // 'exit 0': powershell -EncodedCommand reports exit 1 if the last statement hit an error,
                       // even one the script caught on purpose (e.g. IPv6 not enabled on an adapter).
                       "try {\n" + script + "\nexit 0\n} catch { [Console]::Error.WriteLine('NSERR:' + ($_.Exception.Message -replace '\\s+', ' ')); exit 1 }";
            var b64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
            var ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var r = await RunAsync(ps, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + b64, timeoutMs);
            if (r.ExitCode != 0)
                throw new InvalidOperationException(CleanError(r.Err, r.Out));
            return r.Out.Trim();
        }

        public static string Q(string s) => "'" + s.Replace("'", "''") + "'";

        /// <summary>PowerShell helper: Get-Idx '{guid}' returns the adapter's ifIndex or $null.</summary>
        public const string Prelude =
            "function Get-Idx($g) { $a = Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue | " +
            "Where-Object { $_.InterfaceGuid -eq $g } | Select-Object -First 1; if ($a) { return [int]$a.ifIndex }; return $null }\n";

        private static string CleanError(string err, string output)
        {
            var text = err ?? "";
            var marked = Regex.Match(text, "NSERR:(.*)");
            if (marked.Success) return marked.Groups[1].Value.Trim();
            if (text.Contains("#< CLIXML"))
            {
                var sb = new StringBuilder();
                foreach (Match m in Regex.Matches(text, "<S S=\"Error\">(.*?)</S>"))
                    sb.Append(m.Groups[1].Value);
                text = sb.ToString().Replace("_x000D_", "").Replace("_x000A_", " ");
            }
            text = text.Trim();
            if (text.Length == 0) text = output.Trim();
            if (text.Length == 0) text = "PowerShell command failed.";
            // First meaningful line is usually the useful message.
            var line = text.Split('\n')[0].Trim();
            return line.Length > 300 ? line.Substring(0, 300) : line;
        }
    }
}
