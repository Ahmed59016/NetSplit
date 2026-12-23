using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Principal;
using System.Threading.Tasks;

namespace NetSplit.Core
{
    /// <summary>Starts / stops the Unblock engine: goodbyedpi.exe or Zapret's winws.exe.</summary>
    public sealed class GoodbyeDpi
    {
        private Process? _p;
        private string _name = "GoodbyeDPI";

        /// <summary>Each line GoodbyeDPI prints (raised on a background thread).</summary>
        public event Action<string>? Output;

        /// <summary>GoodbyeDPI exited without NetSplit stopping it (raised on a background thread).</summary>
        public event Action? Exited;

        public bool IsRunning
        {
            get
            {
                try { return _p != null && !_p.HasExited; }
                catch { return false; }
            }
        }

        public int? Pid => IsRunning ? _p!.Id : null;

        public int? ExitCode
        {
            get
            {
                try { return _p != null && _p.HasExited ? _p.ExitCode : null; }
                catch { return null; }
            }
        }

        public async Task<int> StartAsync(string path, string args, string name = "GoodbyeDPI")
        {
            if (IsRunning) return _p!.Id;
            _name = name;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException($"{name} isn't installed yet. Press Download on the Unblock page, or Browse to pick it.");

            var psi = new ProcessStartInfo(path, args)
            {
                WorkingDirectory = Path.GetDirectoryName(path)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {name}.");
            void Line(string? d)
            {
                if (string.IsNullOrWhiteSpace(d)) return;
                Log.Write($"[{_name}] " + d);
                Output?.Invoke(d.Trim());
            }
            p.OutputDataReceived += (_, e) => Line(e.Data);
            p.ErrorDataReceived += (_, e) => Line(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _p = p;
            p.EnableRaisingEvents = true;
            p.Exited += (s, _) => { if (ReferenceEquals(s, _p)) Exited?.Invoke(); };

            // It exits straight away if WinDivert is missing or the arguments are wrong.
            await Task.Delay(1500);
            if (p.HasExited)
            {
                _p = null;
                throw new InvalidOperationException(
                    $"{name} stopped right away (exit code {p.ExitCode}). Check its options, and that WinDivert.dll and WinDivert64.sys{(name == "Zapret" ? " and cygwin1.dll" : "")} are next to {Path.GetFileName(path)}. Its own message is in the activity list.");
            }
            Log.Write($"{name} started (PID {p.Id}) with '{args}'");
            return p.Id;
        }

        /// <summary>Stops the process NetSplit started (this session, or the PID saved from a previous one).</summary>
        public void Stop(int? savedPid)
        {
            var cur = _p;
            _p = null; // first, so the Exited event knows this stop was on purpose
            if (cur != null)
            {
                try { if (!cur.HasExited) { cur.Kill(true); cur.WaitForExit(3000); } } catch { }
            }
            if (savedPid is int pid)
            {
                try
                {
                    using var old = Process.GetProcessById(pid);
                    if (old.ProcessName.StartsWith("goodbyedpi", StringComparison.OrdinalIgnoreCase) || old.ProcessName.Equals("winws", StringComparison.OrdinalIgnoreCase))
                    {
                        old.Kill(true);
                        old.WaitForExit(3000);
                    }
                }
                catch { }
            }
            Log.Write($"{_name} stopped");
        }
    }

    /// <summary>Launches an app through ForceBindIP, bound to one adapter's IPv4 address.</summary>
    public static class AppLauncher
    {
        public static string? ResolveForceBindIp(string configured, string targetExe)
        {
            if (string.IsNullOrWhiteSpace(configured)) return null;
            string dir = Directory.Exists(configured) ? configured : Path.GetDirectoryName(configured) ?? "";
            string? fallback = File.Exists(configured) ? configured : null;
            bool is64 = Is64Bit(targetExe);
            var preferred = Path.Combine(dir, is64 ? "ForceBindIP64.exe" : "ForceBindIP.exe");
            if (File.Exists(preferred)) return preferred;
            return fallback;
        }

        public static void Launch(string forceBindIp, IPAddress ip, string appPath, string args)
        {
            if (!File.Exists(appPath)) throw new FileNotFoundException($"App not found: {appPath}");
            var fb = ResolveForceBindIp(forceBindIp, appPath)
                     ?? throw new FileNotFoundException("ForceBindIP is missing. Press Fix all in Health (Command Center) to get it.");
            if (!Parts.HasVcRuntime) throw new InvalidOperationException("The Visual C++ runtime is missing, so ForceBindIP can't start. Press Fix all in Health (Command Center) to get it.");
            var a = $"{ip} \"{appPath}\"" + (string.IsNullOrWhiteSpace(args) ? "" : " " + args);
            var psi = new ProcessStartInfo(fb, a)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(appPath)!,
            };
            Process.Start(psi);
            Log.Write($"Launched \"{fb}\" {a}");
        }

        /// <summary>Reads the PE header: true for x64 / ARM64 executables.</summary>
        public static bool Is64Bit(string exe)
        {
            try
            {
                using var fs = File.OpenRead(exe);
                using var br = new BinaryReader(fs);
                fs.Seek(0x3C, SeekOrigin.Begin);
                int pe = br.ReadInt32();
                fs.Seek(pe + 4, SeekOrigin.Begin);
                ushort machine = br.ReadUInt16();
                return machine == 0x8664 || machine == 0xAA64;
            }
            catch { return true; }
        }
    }

    /// <summary>"Start with Windows" via a Task Scheduler logon task with highest privileges (no UAC prompt).</summary>
    public static class Autostart
    {
        public const string TaskName = "NetSplit";

        public static async Task<bool> IsEnabledAsync()
        {
            var r = await Shell.RunAsync(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), $"/Query /TN \"{TaskName}\"");
            return r.ExitCode == 0;
        }

        public static async Task EnableAsync(string exePath)
        {
            var user = WindowsIdentity.GetCurrent().Name;
            var script =
                $"$a = New-ScheduledTaskAction -Execute {Shell.Q(exePath)} -Argument '--tray'\n" +
                $"$t = New-ScheduledTaskTrigger -AtLogOn -User {Shell.Q(user)}\n" +
                $"$p = New-ScheduledTaskPrincipal -UserId {Shell.Q(user)} -LogonType Interactive -RunLevel Highest\n" +
                "$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew\n" +
                $"Register-ScheduledTask -TaskName {Shell.Q(TaskName)} -Action $a -Trigger $t -Principal $p -Settings $s -Description 'Starts NetSplit in the tray at logon' -Force | Out-Null";
            await Shell.PowerShellAsync(script);
            Log.Write("Autostart task registered");
        }

        public static async Task DisableAsync()
        {
            await Shell.PowerShellAsync(
                $"try {{ Unregister-ScheduledTask -TaskName {Shell.Q(TaskName)} -Confirm:$false -ErrorAction Stop }} catch {{ }}");
            Log.Write("Autostart task removed");
        }
    }
}
