using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using NetSplit.Core;

namespace NetSplit
{
    public partial class App : Application
    {
        // Shared with NetSplit 1.x: only one NetSplit may change the network at a time.
        private const string MutexName = @"Local\NetSplit.Instance";
        private const string V3MutexName = @"Local\NetSplit.v3.Instance";
        private const string ShowEventName = @"Local\NetSplit.Show";

        private Mutex? _mutex, _v3Mutex;
        private EventWaitHandle? _showEvent;
        private TrayIcon? _tray;
        private MainWindow? _main;
        private HwndSource? _hotkeyWindow;

        public static bool Quitting { get; private set; }
        public static new App Current => (App)Application.Current;

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            var args = e.Args;

            DispatcherUnhandledException += (_, ex) =>
            {
                Log.Write("Unhandled: " + ex.Exception);
                MessageBox.Show(ex.Exception.Message, "NetSplit", MessageBoxButton.OK, MessageBoxImage.Warning);
                ex.Handled = true;
            };
            TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Write("Unobserved: " + ex.Exception); ex.SetObserved(); };

            if (args.Length >= 1 && args[0].Equals("--selftest", StringComparison.OrdinalIgnoreCase))
            {
                var report = args.Length > 1 ? args[1] : Path.Combine(Store.Dir, "selftest.txt");
                int code = await SelfTest.RunAsync(report, args.Skip(2).ToArray());
                Shutdown(code);
                return;
            }

            // Used by the uninstaller: puts DNS, metrics, IDM, Air Explorer back and removes firewall rules, then exits.
            if (args.Length >= 1 && args[0].Equals("--undo-all", StringComparison.OrdinalIgnoreCase))
            {
                Log.Write("Undo all from the command line");
                int code = 0;
                try
                {
                    var uc = new Controller();
                    await uc.UndoAllAsync();
                    if (uc.MessageIsError) code = 1;
                    await uc.ShutdownAsync();
                }
                catch (Exception ex) { Log.Write("Undo all (command line): " + ex); code = 2; }
                Shutdown(code);
                return;
            }

            // Used by setup: gets the parts that can't be shipped with NetSplit. Settings aren't touched.
            if (args.Length >= 1 && args[0].Equals("--repair", StringComparison.OrdinalIgnoreCase))
            {
                var problems = await Task.Run(() => Parts.RepairAsync(m => Log.Write("Repair: " + m)));
                Shutdown(problems.Count == 0 ? 0 : 1);
                return;
            }

            if (args.Length >= 2 && args[0].Equals("--snap", StringComparison.OrdinalIgnoreCase))
            {
                await Snapshot(args[1]);
                return;
            }

            bool restarted = args.Any(a => a.Equals("--restarted", StringComparison.OrdinalIgnoreCase));
            _v3Mutex = new Mutex(true, V3MutexName, out bool firstV3);
            if (!firstV3 && restarted) firstV3 = TakeOver(_v3Mutex); // the copy that started us is closing
            if (!firstV3)
            {
                try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
                Shutdown();
                return;
            }
            _mutex = new Mutex(true, MutexName, out bool first);
            if (!first && restarted) first = TakeOver(_mutex);
            if (!first)
            {
                MessageBox.Show("The older NetSplit is still running.\n\nQuit it from its tray icon (right-click → Quit), then start NetSplit 3 again.",
                    "NetSplit", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            new Thread(() =>
            {
                while (_showEvent.WaitOne())
                {
                    if (Quitting) break;
                    Dispatcher.BeginInvoke(new Action(ShowMain));
                }
            }) { IsBackground = true, Name = "show-signal" }.Start();

            Log.Write("NetSplit 3 started " + string.Join(" ", args));
            var c = new Controller();
            c.ApplyAccent();
            _tray = new TrayIcon(c);
            RegisterHotkeys(c);

            bool hidden = args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase)) && c.S.StartMinimized;
            if (!hidden) ShowMain();
            else Win32.TrimMemory();

            await c.StartupAsync();
        }

        private static bool TakeOver(Mutex m)
        {
            try { return m.WaitOne(15000); }
            catch (AbandonedMutexException) { return true; }
        }

        // ---- Global hotkeys: Ctrl+Alt+B (Boost), Ctrl+Alt+N (everything on/off) ----

        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private void RegisterHotkeys(Controller c)
        {
            const uint Alt = 1, Ctrl = 2, NoRepeat = 0x4000;
            _hotkeyWindow = new HwndSource(new HwndSourceParameters("NetSplitHotkeys") { ParentWindow = new IntPtr(-3) }); // message-only
            _hotkeyWindow.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg == 0x0312) // WM_HOTKEY
                {
                    handled = true;
                    if (w.ToInt32() == 1) _ = c.SetBoostAsync(!c.BoostOn).ContinueWith(_ => Dispatcher.BeginInvoke(() => TrayBalloon(c.BoostOn ? "IDM Boost on" : "IDM Boost off")));
                    else if (w.ToInt32() == 2) _ = Dispatcher.InvokeAsync(async () => { await c.ToggleMasterAsync(); TrayBalloon(c.AnyOn ? "NetSplit: turned on" : "NetSplit: everything off"); });
                }
                return IntPtr.Zero;
            });
            var hwnd = _hotkeyWindow.Handle;
            if (!RegisterHotKey(hwnd, 1, Ctrl | Alt | NoRepeat, 0x42)) Log.Write("Ctrl+Alt+B is already used by another app");
            if (!RegisterHotKey(hwnd, 2, Ctrl | Alt | NoRepeat, 0x4E)) Log.Write("Ctrl+Alt+N is already used by another app");
        }

        public void ShowMain()
        {
            _main ??= new MainWindow();
            _main.Show();
            if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
            _main.Activate();
        }

        public void ShowPage(string page)
        {
            ShowMain();
            _main!.Navigate(page);
        }

        public async void Quit()
        {
            if (Quitting) return;
            Quitting = true;
            try { await Controller.I.ShutdownAsync(); } catch (Exception ex) { Log.Write("Shutdown: " + ex.Message); }
            try
            {
                if (_hotkeyWindow != null) { UnregisterHotKey(_hotkeyWindow.Handle, 1); UnregisterHotKey(_hotkeyWindow.Handle, 2); _hotkeyWindow.Dispose(); }
            }
            catch { }
            _tray?.Dispose();
            try { _showEvent?.Set(); } catch { }
            Log.Write("NetSplit quit");
            Shutdown();
        }

        public void TrayBalloon(string text) => _tray?.Balloon(text);

        /// <summary>--snap &lt;dir&gt; [accent]: renders every page and the tray popup to PNG files (for testing the UI).</summary>
        private async Task Snapshot(string dir)
        {
            Directory.CreateDirectory(dir);
            var c = new Controller();
            var accent = Environment.GetCommandLineArgs().Skip(3).FirstOrDefault();
            if (accent != null) c.S.Accent = accent;
            c.ApplyAccent();
            // Sample rows for App routing (in memory only: nothing is saved, no firewall rules or limits are applied).
            c.PreviewOnly = true;
            if (c.Apps.Count == 0)
            {
                var sys = Environment.SystemDirectory;
                c.Apps.Add(new AppEntry { Name = "Game (LAN only)", Path = Path.Combine(sys, "notepad.exe"), Link = Link.Lan, Only = true });
                c.Apps.Add(new AppEntry { Name = "Downloader", Path = Path.Combine(sys, "curl.exe"), Link = Link.Wifi, DownLimit = 2, UpLimit = 0.5 });
                c.Apps.Add(new AppEntry { Name = "Updater (blocked)", Path = Path.Combine(sys, "mspaint.exe"), Blocked = true });
                c.LoadAppIcons();
            }
            _main = new MainWindow();
            _main.Show();
            await Task.Delay(3500); // let the live timer tick a few times
            foreach (var page in new[] { "dash", "routing", "boost", "dns", "unblock", "settings" })
            {
                _main.Navigate(page);
                await Task.Delay(1200);
                Save(_main, Path.Combine(dir, $"page-{page}.png"));
                if (page == "routing" && FindChild<Pages.RoutingPage>(_main) is { } rp && c.Apps.FirstOrDefault(a => a.HasLimit) is { } limited)
                {
                    rp.OpenLimit(limited, rp);
                    await Task.Delay(800);
                    if (rp.LimitPopup.Child is FrameworkElement pc) SaveElement(pc, Path.Combine(dir, "limit-popup.png"));
                    rp.LimitPopup.IsOpen = false;
                }
            }
            var engine = Controller.I.DpiEngine;
            Controller.I.PreviewEngine("Zapret");
            _main.Navigate("unblock");
            await Task.Delay(1200);
            Save(_main, Path.Combine(dir, "page-unblock-zapret.png"));
            Controller.I.PreviewEngine(engine);
            var fly = new TrayFlyout();
            fly.ShowNearTray();
            await Task.Delay(1200);
            Save(fly, Path.Combine(dir, "tray.png"));
            fly.Close();
            // Tray icon (native Shell_NotifyIcon) and its right-click menu.
            using (var tray = new TrayIcon(c))
            {
                File.WriteAllText(Path.Combine(dir, "tray-icon.txt"), tray.IsShown ? "tray icon added" : "tray icon NOT added");
                var menu = tray.BuildMenu();
                tray.OpenMenu(menu, 900, 300);
                await Task.Delay(800);
                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(menu);
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(menu.ActualWidth * dpi.DpiScaleX), (int)(menu.ActualHeight * dpi.DpiScaleY),
                    dpi.PixelsPerInchX, dpi.PixelsPerInchY, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(menu);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using (var fs = File.Create(Path.Combine(dir, "tray-menu.png"))) enc.Save(fs);
                menu.IsOpen = false;
            }
            var add = new AddAppWindow { Owner = _main };
            add.Show();
            await Task.Delay(5000);
            Save(add, Path.Combine(dir, "add-running.png"));
            add.TabBrowse.IsChecked = true;
            await Task.Delay(12000);
            Save(add, Path.Combine(dir, "add-browse.png"));
            add.Close();
            Quitting = true;
            Proxy_Stop(c);
            Shutdown();
        }

        private static void Proxy_Stop(Controller c) { try { c.Proxy.Stop(); } catch { } }

        private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var ch = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                if (ch is T t) return t;
                if (FindChild<T>(ch) is { } found) return found;
            }
            return null;
        }

        private static void SaveElement(FrameworkElement el, string file)
        {
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(el);
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(el.ActualWidth * dpi.DpiScaleX), (int)(el.ActualHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(el);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var fs = File.Create(file);
            enc.Save(fs);
        }

        private static void Save(Window w, string file)
        {
            var root = (FrameworkElement)w.Content;
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(root);
            double width = root.ActualWidth + root.Margin.Left + root.Margin.Right;
            double height = root.ActualHeight + root.Margin.Top + root.Margin.Bottom;
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)(width * dpi.DpiScaleX), (int)(height * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, System.Windows.Media.PixelFormats.Pbgra32);
            var bg = new System.Windows.Media.DrawingVisual();
            using (var ctx = bg.RenderOpen())
                ctx.DrawRectangle(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(5, 7, 11)), null, new Rect(0, 0, width, height));
            rtb.Render(bg);
            rtb.Render(root);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var fs = File.Create(file);
            enc.Save(fs);
        }
    }
}
