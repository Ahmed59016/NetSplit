// NetSplit setup / uninstaller.
// Built with the C# compiler that ships with Windows (.NET Framework 4.x), so it runs on any Windows 10/11 PC
// without installing anything first. The app files are embedded resources. See build-setup.ps1.
//
//   NetSplit-Setup.exe              install (wizard)
//   NetSplit-Setup.exe /S           silent install to the default folder
//   uninstall.exe /uninstall [/S]   remove (Apps & Features calls this)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("NetSplit Setup")]
[assembly: AssemblyProduct("NetSplit")]
[assembly: AssemblyFileVersion("3.2.0.0")]
[assembly: AssemblyVersion("3.2.0.0")]

namespace NetSplitSetup
{
    internal static class Program
    {
        public const string Version = "3.2.0";
        public const string AppName = "NetSplit";
        public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NetSplit";
        public const string RuntimeUrl = "https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe";

        public static readonly Color Bg = Color.FromArgb(5, 7, 11);
        public static readonly Color Card = Color.FromArgb(11, 17, 24);
        public static readonly Color Border = Color.FromArgb(35, 50, 74);
        public static readonly Color Text = Color.FromArgb(234, 240, 246);
        public static readonly Color Muted = Color.FromArgb(127, 140, 156);
        public static readonly Color Accent = Color.FromArgb(77, 179, 255);
        public static readonly Color Violet = Color.FromArgb(160, 140, 255);
        public static readonly Color Danger = Color.FromArgb(255, 180, 168);

        public static bool Silent;

        [STAThread]
        private static int Main(string[] args)
        {
            bool uninstall = false;
            string dir = null;
            foreach (var a in args)
            {
                if (a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)) uninstall = true;
                else if (a.Equals("/S", StringComparison.OrdinalIgnoreCase) || a.Equals("/silent", StringComparison.OrdinalIgnoreCase)) Silent = true;
                else if (a.StartsWith("/dir=", StringComparison.OrdinalIgnoreCase)) dir = a.Substring(5).Trim('"');
            }
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (!Environment.Is64BitOperatingSystem)
            {
                Say("NetSplit needs 64-bit Windows 10 or 11.", true);
                return 1;
            }

            if (uninstall)
            {
                // Windows can't delete a running exe, so the uninstaller runs from a copy in %TEMP%.
                string self = Assembly.GetExecutingAssembly().Location;
                string installDir = dir ?? Path.GetDirectoryName(self);
                if (dir == null)
                {
                    string tmp = Path.Combine(Path.GetTempPath(), "NetSplit-uninstall.exe");
                    File.Copy(self, tmp, true);
                    Process.Start(new ProcessStartInfo(tmp, "/uninstall " + (Silent ? "/S " : "") + "\"/dir=" + installDir + "\"") { UseShellExecute = false });
                    return 0;
                }
                return Uninstaller.Run(installDir);
            }

            if (Silent)
            {
                try
                {
                    Installer.Install(Installer.DefaultDir, true, null);
                    return 0;
                }
                catch (Exception ex) { Installer.Log("Silent install failed: " + ex); return 1; }
            }
            Application.Run(new SetupForm());
            return 0;
        }

        public static void Say(string text, bool error)
        {
            if (Silent) return;
            MessageBox.Show(text, "NetSplit Setup", MessageBoxButtons.OK, error ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }

        /// <summary>The NetSplit mark: two bars meeting in an arrow.</summary>
        public static void DrawLogo(Graphics g, Rectangle r)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Rounded(r, r.Width / 3.2f))
            using (var b = new SolidBrush(Accent)) g.FillPath(b, path);
            float s = r.Width / 24f;
            using (var p = new Pen(Bg, 2.2f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                PointF[] pts = { P(r, s, 4, 6), P(r, s, 10, 6), P(r, s, 14, 12), P(r, s, 10, 18), P(r, s, 4, 18) };
                g.DrawLines(p, pts);
                g.DrawLine(p, P(r, s, 20, 6), P(r, s, 14, 6));
                g.DrawLine(p, P(r, s, 20, 18), P(r, s, 14, 18));
            }
        }

        private static PointF P(Rectangle r, float s, float x, float y) { return new PointF(r.X + x * s, r.Y + y * s); }

        public static GraphicsPath Rounded(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // =====================================================================================================
    // Install
    // =====================================================================================================

    internal static class Installer
    {
        public static string DefaultDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NetSplit"); }
        }

        private static string StartMenuDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "NetSplit"); }
        }

        private static string DesktopLink
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "NetSplit.lnk"); }
        }

        public static readonly string LogPath = Path.Combine(Path.GetTempPath(), "NetSplit-setup.log");

        public static void Log(string s)
        {
            try { File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + s + Environment.NewLine); } catch { }
        }

        /// <summary>Files carried inside the setup exe: resource name = file name in the install folder.</summary>
        public static readonly string[] Payload = ReadPayload();
        private const string RuntimeResource = "dotnet-runtime.exe";

        /// <summary>The list is in setup and in the small uninstall.exe, so both know every installed file.</summary>
        private static string[] ReadPayload()
        {
            using (var r = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.txt")))
                return r.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>True when a .NET Desktop Runtime 8 or newer (x64) is installed.</summary>
        public static bool HasRuntime()
        {
            try
            {
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string d = Path.Combine(pf, @"dotnet\shared\Microsoft.WindowsDesktop.App");
                if (Directory.Exists(d))
                    foreach (var v in Directory.GetDirectories(d))
                    {
                        string name = Path.GetFileName(v);
                        int dot = name.IndexOf('.');
                        int major;
                        if (dot > 0 && int.TryParse(name.Substring(0, dot), out major) && major >= 8) return true;
                    }
            }
            catch { }
            return false;
        }

        /// <summary>Installs everything. progress(percent, text) may be null (silent).</summary>
        public static void Install(string dir, bool desktopIcon, Action<int, string> progress)
        {
            Action<int, string> report = progress ?? delegate (int p, string t) { Log(t); };
            Log("Install " + Program.Version + " to " + dir);

            if (!HasRuntime())
            {
                InstallRuntime(report);
                if (!HasRuntime()) throw new Exception("The .NET 8 Desktop Runtime did not install. Install it from https://dotnet.microsoft.com/download/dotnet/8.0 and run setup again.");
            }

            report(55, "Closing NetSplit if it is running…");
            StopApp(dir);

            report(65, "Copying files…");
            Directory.CreateDirectory(dir);
            var asm = Assembly.GetExecutingAssembly();
            foreach (var name in Payload)
            {
                using (var s = asm.GetManifestResourceStream(name))
                {
                    if (s == null) throw new Exception("Setup is damaged (" + name + " is missing in it). Download it again.");
                    WriteFile(s, Path.Combine(dir, name)); // name can include a folder: tools\windivert\...
                }
            }
            string exe = Path.Combine(dir, "NetSplit.exe");

            report(85, "Creating shortcuts…");
            Directory.CreateDirectory(StartMenuDir);
            Shortcut(Path.Combine(StartMenuDir, "NetSplit.lnk"), exe, "", dir, "Use LAN and Wi‑Fi together", exe);
            string chm = Path.Combine(dir, "NetSplit Help.chm");
            if (File.Exists(chm)) Shortcut(Path.Combine(StartMenuDir, "NetSplit Help.lnk"), chm, "", dir, "How NetSplit works", null);
            string pdf = Path.Combine(dir, "NetSplit Guide.pdf");
            if (File.Exists(pdf)) Shortcut(Path.Combine(StartMenuDir, "NetSplit Guide (PDF).lnk"), pdf, "", dir, "How NetSplit works (PDF)", null);
            Shortcut(Path.Combine(StartMenuDir, "Uninstall NetSplit.lnk"), Path.Combine(dir, "uninstall.exe"), "/uninstall", dir, "Remove NetSplit", exe);
            if (desktopIcon) Shortcut(DesktopLink, exe, "", dir, "Use LAN and Wi‑Fi together", exe);
            else if (File.Exists(DesktopLink)) File.Delete(DesktopLink);

            report(95, "Registering with Windows…");
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var k = hklm.CreateSubKey(Program.UninstallKey))
            {
                long kb = 0;
                foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) kb += new FileInfo(f).Length / 1024;
                k.SetValue("DisplayName", "NetSplit");
                k.SetValue("DisplayVersion", Program.Version);
                k.SetValue("Publisher", "NetSplit");
                k.SetValue("DisplayIcon", exe + ",0");
                k.SetValue("InstallLocation", dir);
                k.SetValue("UninstallString", "\"" + Path.Combine(dir, "uninstall.exe") + "\" /uninstall");
                k.SetValue("QuietUninstallString", "\"" + Path.Combine(dir, "uninstall.exe") + "\" /uninstall /S");
                k.SetValue("EstimatedSize", (int)kb, RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            }
            // ForceBindIP and the Visual C++ runtime aren't inside setup, so NetSplit fetches them now if needed.
            // No internet? Setup still succeeds: NetSplit shows "Missing" with a Fix all button.
            report(97, "Getting the last parts (ForceBindIP, Visual C++ runtime)…");
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(exe, "--repair") { UseShellExecute = false, WorkingDirectory = dir }))
                {
                    if (!p.WaitForExit(240000)) { try { p.Kill(); } catch { } Log("--repair: timeout"); }
                    else Log("--repair exit code " + p.ExitCode);
                }
            }
            catch (Exception ex) { Log("--repair: " + ex.Message); }
            report(100, "Done");
            Log("Install finished");
        }

        /// <summary>Writes a file unless the same one is there already (Windows may be using the driver file).</summary>
        private static void WriteFile(Stream s, string target)
        {
            var ms = new MemoryStream();
            s.CopyTo(ms);
            byte[] data = ms.ToArray();
            if (File.Exists(target) && new FileInfo(target).Length == data.Length)
            {
                byte[] old = null;
                try { old = File.ReadAllBytes(target); } catch { }
                int i = 0;
                while (old != null && i < data.Length && old[i] == data[i]) i++;
                if (i == data.Length) return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.WriteAllBytes(target, data);
        }

        private static void InstallRuntime(Action<int, string> report)
        {
            string file = Path.Combine(Path.GetTempPath(), "windowsdesktop-runtime-8-win-x64.exe");
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(RuntimeResource))
            {
                if (s != null) using (var f = File.Create(file)) s.CopyTo(f);
                else DownloadRuntime(file, report);
            }
            RunRuntimeSetup(file, report);
        }

        private static void DownloadRuntime(string file, Action<int, string> report)
        {
            report(5, "Downloading the .NET 8 Desktop Runtime from Microsoft…");
            var req = (HttpWebRequest)WebRequest.Create(Program.RuntimeUrl);
            req.UserAgent = "NetSplit-Setup/" + Program.Version;
            req.Timeout = 60000;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var f = File.Create(file))
            {
                long total = resp.ContentLength, done = 0;
                var buf = new byte[81920];
                int n, lastPct = -1;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    f.Write(buf, 0, n);
                    done += n;
                    if (total > 0)
                    {
                        int pct = (int)(done * 100 / total);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            report(5 + pct * 35 / 100, string.Format("Downloading the .NET 8 Desktop Runtime… {0:0.0} of {1:0.0} MB", done / 1048576.0, total / 1048576.0));
                        }
                    }
                }
            }
        }

        private static void RunRuntimeSetup(string file, Action<int, string> report)
        {
            // Only run it if Windows confirms it is signed by Microsoft.
            if (!Trust.IsSignedByMicrosoft(file))
            {
                try { File.Delete(file); } catch { }
                throw new Exception("The .NET installer is not signed by Microsoft, so it was not run.");
            }
            report(42, "Installing the .NET 8 Desktop Runtime (this can take a minute)…");
            using (var p = Process.Start(new ProcessStartInfo(file, "/install /quiet /norestart") { UseShellExecute = false, CreateNoWindow = true }))
            {
                p.WaitForExit();
                Log(".NET runtime installer exit code " + p.ExitCode);
                if (p.ExitCode != 0 && p.ExitCode != 3010 && p.ExitCode != 1641)
                    throw new Exception(".NET runtime setup failed (code " + p.ExitCode + ").");
            }
            try { File.Delete(file); } catch { }
        }

        /// <summary>Ends NetSplit if it runs from this folder (it would lock its files).</summary>
        public static void StopApp(string dir)
        {
            var all = new List<Process>(Process.GetProcessesByName("NetSplit"));
            all.AddRange(Process.GetProcessesByName("goodbyedpi")); // started by NetSplit from tools\goodbyedpi
            foreach (var p in all)
            {
                try
                {
                    string path = null;
                    try { path = p.MainModule.FileName; } catch { }
                    if (path != null && path.StartsWith(dir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill();
                        p.WaitForExit(5000);
                        Log("Closed " + Path.GetFileName(path) + " (pid " + p.Id + ")");
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }

        public static void Shortcut(string lnk, string target, string args, string workDir, string description, string icon)
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(t);
            try
            {
                object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                var st = sc.GetType();
                st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
                st.InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { args });
                st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
                st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { description });
                if (icon != null) st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { icon + ",0" });
                st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                Marshal.FinalReleaseComObject(sc);
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }

        public static string StartMenu { get { return StartMenuDir; } }
        public static string Desktop { get { return DesktopLink; } }
    }

    // =====================================================================================================
    // Uninstall
    // =====================================================================================================

    internal static class Uninstaller
    {
        public static int Run(string dir)
        {
            string exe = Path.Combine(dir, "NetSplit.exe");
            if (!Program.Silent &&
                MessageBox.Show("Remove NetSplit from this PC?\n\nNetSplit first puts everything it changed back: DNS, connection priority, IDM and Air Explorer settings, and its app blocks (firewall rules).",
                    "Uninstall NetSplit", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return 1;

            Installer.Log("Uninstall from " + dir);
            Installer.StopApp(dir);

            // Let NetSplit undo its own changes while its files are still here.
            if (File.Exists(exe) && Installer.HasRuntime())
            {
                try
                {
                    using (var p = Process.Start(new ProcessStartInfo(exe, "--undo-all") { UseShellExecute = false }))
                    {
                        if (!p.WaitForExit(90000)) { try { p.Kill(); } catch { } }
                        Installer.Log("NetSplit --undo-all exit code " + (p.HasExited ? p.ExitCode.ToString() : "timeout"));
                    }
                }
                catch (Exception ex) { Installer.Log("undo-all: " + ex.Message); }
            }

            // "Start with Windows" task.
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), "/Delete /TN NetSplit /F")
                { UseShellExecute = false, CreateNoWindow = true }))
                    p.WaitForExit(15000);
            }
            catch { }

            foreach (var name in Installer.Payload) TryDelete(Path.Combine(dir, name));
            foreach (var sub in new[] { @"tools\windivert", @"tools\goodbyedpi", "tools" })
                try { Directory.Delete(Path.Combine(dir, sub)); } catch { } // only if empty
            try { if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0) Directory.Delete(dir); } catch { }
            try { if (Directory.Exists(Installer.StartMenu)) Directory.Delete(Installer.StartMenu, true); } catch { }
            TryDelete(Installer.Desktop);
            try
            {
                using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                    hklm.DeleteSubKeyTree(Program.UninstallKey, false);
            }
            catch { }

            string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetSplit");
            if (!Program.Silent && Directory.Exists(data) &&
                MessageBox.Show("Also delete your NetSplit settings, backups and log?\n\n" + data + "\n\nKeep them if you plan to install NetSplit again (NetSplit 1 uses the same folder).",
                    "Uninstall NetSplit", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
            {
                try { Directory.Delete(data, true); } catch (Exception ex) { Installer.Log("Settings folder: " + ex.Message); }
            }

            bool left = Directory.Exists(dir);
            Installer.Log("Uninstall finished" + (left ? " (some files were in use)" : ""));
            Program.Say(left ? "NetSplit was removed. A few files were in use; they go away after a restart." : "NetSplit was removed from this PC.", false);
            if (left) DeleteAtReboot(dir);

            // This copy lives in %TEMP%: delete it once it has exited.
            string self = Assembly.GetExecutingAssembly().Location;
            try
            {
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    "/c ping 127.0.0.1 -n 3 > nul & del /f /q \"" + self + "\"") { UseShellExecute = false, CreateNoWindow = true });
            }
            catch { }
            return 0;
        }

        private static void TryDelete(string f)
        {
            try { if (File.Exists(f)) File.Delete(f); }
            catch { DeleteAtReboot(f); }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool MoveFileEx(string from, string to, int flags);

        private static void DeleteAtReboot(string path)
        {
            if (Directory.Exists(path))
            {
                foreach (var f in Installer.Payload) MoveFileEx(Path.Combine(path, f), null, 4);
                foreach (var sub in new[] { @"tools\windivert", @"tools\goodbyedpi", "tools" }) MoveFileEx(Path.Combine(path, sub), null, 4);
            }
            MoveFileEx(path, null, 4); // MOVEFILE_DELAY_UNTIL_REBOOT
        }
    }

    // =====================================================================================================
    // Authenticode check for the downloaded .NET installer
    // =====================================================================================================

    internal static class Trust
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FileInfoW { public int cbStruct; public string pcwszFilePath; public IntPtr hFile; public IntPtr pgKnownSubject; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TrustData
        {
            public int cbStruct; public IntPtr pPolicyCallbackData; public IntPtr pSIPClientData; public int dwUIChoice;
            public int fdwRevocationChecks; public int dwUnionChoice; public IntPtr pFile; public int dwStateAction;
            public IntPtr hWVTStateData; public IntPtr pwszURLReference; public int dwProvFlags; public int dwUIContext; public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref TrustData data);

        public static bool IsSignedByMicrosoft(string file)
        {
            var fi = new FileInfoW { cbStruct = Marshal.SizeOf(typeof(FileInfoW)), pcwszFilePath = file };
            IntPtr pFile = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(FileInfoW)));
            try
            {
                Marshal.StructureToPtr(fi, pFile, false);
                var data = new TrustData
                {
                    cbStruct = Marshal.SizeOf(typeof(TrustData)),
                    dwUIChoice = 2,        // WTD_UI_NONE
                    fdwRevocationChecks = 0,
                    dwUnionChoice = 1,     // WTD_CHOICE_FILE
                    pFile = pFile,
                    dwStateAction = 0,
                    dwProvFlags = 0x10,    // WTD_REVOCATION_CHECK_NONE (works offline; the signature chain is still checked)
                };
                var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
                if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0) return false;
            }
            finally { Marshal.FreeHGlobal(pFile); }
            try
            {
                var cert = X509Certificate.CreateFromSignedFile(file);
                return cert.Subject.Contains("O=Microsoft Corporation");
            }
            catch { return false; }
        }
    }

    // =====================================================================================================
    // Wizard window
    // =====================================================================================================

    internal sealed class SetupForm : Form
    {
        private readonly Panel _options = new Panel(), _progress = new Panel(), _done = new Panel();
        private readonly TextBox _dir = new TextBox();
        private readonly CheckBox _desktop = new CheckBox(), _launch = new CheckBox();
        private readonly Label _status = new Label(), _doneText = new Label(), _runtimeNote = new Label();
        private readonly Bar _bar = new Bar();
        private readonly Btn _install, _cancel, _finish;
        private bool _busy;

        public SetupForm()
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "NetSplit " + Program.Version + " Setup";
            ClientSize = new Size(600, 420);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Program.Bg;
            ForeColor = Program.Text;
            Font = new Font("Segoe UI", 10F);
            try { Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }

            var header = new Header { Dock = DockStyle.Top, Height = 104 };
            Controls.Add(header);

            foreach (var p in new[] { _options, _progress, _done })
            {
                p.SetBounds(32, 120, 536, 220);
                p.BackColor = Program.Bg;
                Controls.Add(p);
            }

            // ---- options ----
            var intro = Lbl("NetSplit uses your LAN and Wi‑Fi together: faster downloads, games kept on the cable, per-app blocking and speed limits.", 0, 0, 536, 44, Program.Muted, 10F);
            _options.Controls.Add(intro);
            _options.Controls.Add(Lbl("INSTALL FOLDER", 0, 58, 300, 20, Program.Muted, 8.5F, FontStyle.Bold));
            _dir.SetBounds(0, 82, 430, 30);
            _dir.Text = Installer.DefaultDir;
            _dir.BackColor = Program.Card;
            _dir.ForeColor = Program.Text;
            _dir.BorderStyle = BorderStyle.FixedSingle;
            _options.Controls.Add(_dir);
            var browse = new Btn("Browse…", false);
            browse.SetBounds(440, 79, 96, 32);
            browse.Click += delegate
            {
                using (var d = new FolderBrowserDialog { Description = "Where should NetSplit go?", SelectedPath = _dir.Text })
                    if (d.ShowDialog(this) == DialogResult.OK) _dir.Text = Path.Combine(d.SelectedPath, d.SelectedPath.EndsWith("NetSplit", StringComparison.OrdinalIgnoreCase) ? "" : "NetSplit").TrimEnd('\\');
            };
            _options.Controls.Add(browse);
            _desktop.Text = "Put a NetSplit shortcut on the desktop";
            _desktop.Checked = true;
            Style(_desktop, 0, 128);
            _options.Controls.Add(_desktop);
            bool hasRuntime = Installer.HasRuntime();
            _runtimeNote.Text = hasRuntime
                ? "✓  .NET 8 Desktop Runtime found."
                : "Microsoft's .NET 8 Desktop Runtime is included and gets installed first.";
            _runtimeNote.ForeColor = hasRuntime ? Color.FromArgb(91, 228, 155) : Program.Muted;
            _runtimeNote.SetBounds(0, 166, 536, 40);
            _options.Controls.Add(_runtimeNote);

            // ---- progress ----
            _progress.Controls.Add(Lbl("Installing NetSplit…", 0, 10, 536, 30, Program.Text, 13F, FontStyle.Bold));
            _bar.SetBounds(0, 62, 536, 10);
            _progress.Controls.Add(_bar);
            _status.SetBounds(0, 84, 536, 60);
            _status.ForeColor = Program.Muted;
            _progress.Controls.Add(_status);
            _progress.Visible = false;

            // ---- done ----
            _done.Controls.Add(Lbl("NetSplit is installed", 0, 10, 536, 30, Program.Text, 13F, FontStyle.Bold));
            _doneText.SetBounds(0, 48, 536, 90);
            _doneText.ForeColor = Program.Muted;
            _done.Controls.Add(_doneText);
            _launch.Text = "Start NetSplit now";
            _launch.Checked = true;
            Style(_launch, 0, 150);
            _done.Controls.Add(_launch);
            _done.Visible = false;

            // ---- buttons ----
            _install = new Btn("Install", true);
            _install.SetBounds(456, 364, 112, 38);
            _install.Click += delegate { StartInstall(); };
            _cancel = new Btn("Cancel", false);
            _cancel.SetBounds(336, 364, 112, 38);
            _cancel.Click += delegate { Close(); };
            _finish = new Btn("Finish", true);
            _finish.SetBounds(456, 364, 112, 38);
            _finish.Visible = false;
            _finish.Click += delegate { Finish(); };
            Controls.Add(_install);
            Controls.Add(_cancel);
            Controls.Add(_finish);
            AcceptButton = _install;
            ResumeLayout(false);
        }

        private static Label Lbl(string text, int x, int y, int w, int h, Color c, float size, FontStyle style = FontStyle.Regular)
        {
            var l = new Label { Text = text, ForeColor = c, Font = new Font("Segoe UI", size, style), AutoSize = false };
            l.SetBounds(x, y, w, h);
            return l;
        }

        private static void Style(CheckBox c, int x, int y)
        {
            // System style ignores ForeColor (black text on the dark window); Flat draws it in our colours.
            c.ForeColor = Program.Text;
            c.BackColor = Program.Bg;
            c.FlatStyle = FlatStyle.Flat;
            c.FlatAppearance.BorderColor = Program.Border;
            c.FlatAppearance.CheckedBackColor = Program.Card;
            c.Cursor = Cursors.Hand;
            c.SetBounds(x, y, 520, 28);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy) { e.Cancel = true; return; }
            base.OnFormClosing(e);
        }

        private string _target;

        private void StartInstall()
        {
            string dir = _dir.Text.Trim().TrimEnd('\\');
            if (dir.Length < 4 || !Path.IsPathRooted(dir))
            {
                MessageBox.Show(this, "Pick a full folder path, like C:\\Program Files\\NetSplit.", "NetSplit Setup");
                return;
            }
            _target = dir;
            _options.Visible = false;
            _progress.Visible = true;
            _install.Visible = false;
            _cancel.Enabled = false;
            _busy = true;
            bool desktop = _desktop.Checked;
            var t = new Thread(delegate ()
            {
                string error = null;
                try
                {
                    Installer.Install(dir, desktop, delegate (int pct, string text)
                    {
                        BeginInvoke(new Action(delegate { _bar.Value = pct; _status.Text = text; }));
                    });
                }
                catch (Exception ex) { error = ex.Message; Installer.Log("Install failed: " + ex); }
                BeginInvoke(new Action(delegate { Installed(error); }));
            });
            t.IsBackground = true;
            t.Start();
        }

        private void Installed(string error)
        {
            _busy = false;
            _cancel.Enabled = true;
            if (error != null)
            {
                _status.Text = "Setup could not finish: " + error + "\n\nDetails: " + Installer.LogPath;
                _status.ForeColor = Program.Danger;
                _cancel.Text = "Close";
                return;
            }
            _progress.Visible = false;
            _done.Visible = true;
            _cancel.Visible = false;
            _finish.Visible = true;
            AcceptButton = _finish;
            _doneText.Text = "Find it in the Start menu" + (_desktop.Checked ? " and on the desktop" : "") +
                             ". New here? Open \"NetSplit Help\" in the Start menu for a short guide with pictures.\n\nTo remove it later: Settings → Apps → NetSplit → Uninstall.";
        }

        private void Finish()
        {
            if (_launch.Checked)
            {
                try { Process.Start(new ProcessStartInfo(Path.Combine(_target, "NetSplit.exe")) { UseShellExecute = true, WorkingDirectory = _target }); }
                catch (Exception ex) { MessageBox.Show(this, "Could not start NetSplit: " + ex.Message, "NetSplit Setup"); }
            }
            Close();
        }
    }

    internal sealed class Header : Control
    {
        public Header() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Program.Card);
            float k = DeviceDpi / 96f;
            int s = (int)(52 * k);
            Program.DrawLogo(g, new Rectangle((int)(32 * k), (Height - s) / 2, s, s));
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (var f = new Font("Segoe UI Semibold", 17F))
            using (var b = new SolidBrush(Program.Text))
                g.DrawString("NetSplit " + Program.Version, f, b, 100 * k, Height / 2f - 30 * k);
            using (var f = new Font("Segoe UI", 9.5F))
            using (var b = new SolidBrush(Program.Muted))
                g.DrawString("LAN + Wi‑Fi together · Setup", f, b, 102 * k, Height / 2f + 6 * k);
            // LAN / Wi-Fi split line along the bottom
            using (var b = new SolidBrush(Program.Accent)) g.FillRectangle(b, 0, Height - 3, Width / 2, 3);
            using (var b = new SolidBrush(Program.Violet)) g.FillRectangle(b, Width / 2, Height - 3, Width - Width / 2, 3);
        }
    }

    internal sealed class Bar : Control
    {
        private int _value;
        public int Value { get { return _value; } set { _value = Math.Max(0, Math.Min(100, value)); Invalidate(); } }
        public Bar() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Program.Bg);
            var r = new RectangleF(0, 0, Width - 1, Height - 1);
            using (var p = Program.Rounded(r, r.Height / 2))
            using (var b = new SolidBrush(Program.Card)) g.FillPath(b, p);
            float w = r.Width * _value / 100f;
            if (w >= r.Height)
                using (var p = Program.Rounded(new RectangleF(0, 0, w, r.Height), r.Height / 2))
                using (var b = new LinearGradientBrush(new RectangleF(0, 0, Math.Max(1, w), r.Height), Program.Accent, Program.Violet, 0f))
                    g.FillPath(b, p);
        }
    }

    internal sealed class Btn : Button
    {
        private readonly bool _primary;

        public Btn(string text, bool primary)
        {
            _primary = primary;
            Text = text;
            FlatStyle = FlatStyle.Flat;
            Cursor = Cursors.Hand;
            Font = new Font("Segoe UI Semibold", 10F);
            BackColor = primary ? Program.Accent : Program.Bg;
            ForeColor = primary ? Program.Bg : Program.Text;
            FlatAppearance.BorderColor = primary ? Program.Accent : Program.Border;
            FlatAppearance.BorderSize = 1;
            FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(110, 195, 255) : Program.Card;
            FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(60, 150, 220) : Program.Card;
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            ForeColor = Enabled ? (_primary ? Program.Bg : Program.Text) : Program.Muted;
        }
    }
}
