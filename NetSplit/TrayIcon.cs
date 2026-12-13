using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using NetSplit.Core;

namespace NetSplit
{
    /// <summary>
    /// Tray icon: left-click opens the flyout, right-click opens a menu.
    /// Talks to the shell directly (Shell_NotifyIcon) and uses a WPF menu, so NetSplit doesn't need Windows Forms
    /// (about 20 MB of runtime files and a second UI framework in memory).
    /// </summary>
    public sealed class TrayIcon : IDisposable
    {
        private const int WM_APP_TRAY = 0x8000 + 1;
        private const int WM_LBUTTONUP = 0x0202, WM_CONTEXTMENU = 0x007B, WM_MOUSEMOVE = 0x0200;
        private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
        private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATAW
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uID, uFlags, uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public uint dwState, dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public uint uVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint msg, ref NOTIFYICONDATAW data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessageW(string name);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);

        private static readonly int TaskbarCreated = RegisterWindowMessageW("TaskbarCreated");

        private readonly Controller _c;
        private readonly HwndSource _wnd;
        private readonly IntPtr _icon;
        private string _tip = "NetSplit";
        private TrayFlyout? _flyout;
        private ContextMenu? _menu;
        private bool _added;

        public TrayIcon(Controller c)
        {
            _c = c;
            // Hidden top-level window (not message-only: those don't get the TaskbarCreated broadcast after Explorer restarts).
            _wnd = new HwndSource(new HwndSourceParameters("NetSplitTray")
            {
                Width = 0, Height = 0, WindowStyle = 0, ExtendedWindowStyle = 0x80, // WS_EX_TOOLWINDOW
            });
            _wnd.AddHook(WndProc);
            _icon = IconFactory.TrayHIcon();
            Add();
            _c.PropertyChanged += OnChanged;
        }

        private NOTIFYICONDATAW Data(uint flags) => new()
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _wnd.Handle,
            uID = 1,
            uFlags = flags,
            szTip = _tip,
            szInfo = "",
            szInfoTitle = "",
        };

        private void Add()
        {
            var d = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
            d.uCallbackMessage = WM_APP_TRAY;
            d.hIcon = _icon;
            _added = Shell_NotifyIconW(NIM_ADD, ref d);
            d.uVersion = 4; // NOTIFYICON_VERSION_4: the event is in LOWORD(lParam)
            Shell_NotifyIconW(NIM_SETVERSION, ref d);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_APP_TRAY)
            {
                switch (lParam.ToInt32() & 0xFFFF)
                {
                    case WM_LBUTTONUP: ToggleFlyout(); break;
                    case WM_CONTEXTMENU: ShowMenu(); break; // version 4 sends this for right-click and keyboard (also a WM_RBUTTONUP, ignored)
                    case WM_MOUSEMOVE: SetTip(_c.TooltipNow()); break;
                }
                handled = true;
            }
            else if (msg == TaskbarCreated) Add(); // Explorer restarted: put the icon back
            return IntPtr.Zero;
        }

        private void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(Controller.TrayText)) return;
            SetTip(_c.TrayText);
        }

        private void SetTip(string t)
        {
            t = t.Length > 127 ? t.Substring(0, 127) : t;
            if (t == _tip) return;
            _tip = t;
            if (!_added) return;
            var d = Data(NIF_TIP | NIF_SHOWTIP);
            Shell_NotifyIconW(NIM_MODIFY, ref d);
        }

        private void ToggleFlyout()
        {
            _flyout ??= new TrayFlyout();
            if (_flyout.IsVisible) { _flyout.Hide(); return; }
            // A click on the icon first deactivates (hides) the flyout; don't reopen it straight away.
            if ((DateTime.UtcNow - _flyout.HiddenAt).TotalMilliseconds < 300) return;
            _flyout.ShowNearTray();
        }

        public void Balloon(string text)
        {
            if (!_added) return;
            var d = Data(NIF_INFO);
            d.szInfo = text.Length > 255 ? text.Substring(0, 255) : text;
            d.szInfoTitle = "NetSplit";
            d.uVersion = 4000; // timeout (ignored on Windows 10+, which uses its own)
            Shell_NotifyIconW(NIM_MODIFY, ref d);
        }

        // ---------------- Menu ----------------

        private static Brush Res(string key, Brush fallback) => Application.Current.TryFindResource(key) as Brush ?? fallback;

        /// <summary>True once Windows accepted the icon (used by the snapshot test).</summary>
        public bool IsShown => _added;

        private void ShowMenu()
        {
            if (_menu != null) _menu.IsOpen = false;
            var m = BuildMenu();
            GetCursorPos(out var pt);
            OpenMenu(m, pt.X, pt.Y);
        }

        /// <summary>Opens the menu at a screen point in physical pixels.</summary>
        public void OpenMenu(ContextMenu m, int x, int y)
        {
            var dev = _wnd.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var at = dev.Transform(new Point(x, y));
            m.HorizontalOffset = at.X;
            m.VerticalOffset = at.Y;
            m.Closed += (_, _) => { if (_menu == m) _menu = null; };
            _menu = m;
            // The menu must belong to the foreground app, or a click elsewhere won't close it.
            SetForegroundWindow(_wnd.Handle);
            m.IsOpen = true;
        }

        public ContextMenu BuildMenu()
        {
            var m = new ContextMenu { Placement = PlacementMode.AbsolutePoint, MinWidth = 260, Style = Application.Current.TryFindResource("TrayMenu") as Style };
            var muted = Res("MutedBrush", Palette.Muted);

            m.Items.Add(Item(_c.TooltipNow().Replace("NetSplit\n", "").Replace("\n", "   ·   "), null, enabled: false));
            m.Items.Add(Sep());
            m.Items.Add(Item(_c.MasterTextLong + "   (Ctrl+Alt+N)", async () => await _c.ToggleMasterAsync()));
            m.Items.Add(Sep());
            m.Items.Add(new TextBlock { Text = "PROFILE", Foreground = muted, FontSize = 11, Margin = new Thickness(12, 6, 12, 2) });
            foreach (var p in new[] { "Gaming", "Download", "Normal" })
            {
                var name = p;
                m.Items.Add(Item(p, async () => await _c.ApplyProfileAsync(name), check: _c.Profile == p));
            }
            m.Items.Add(Sep());
            m.Items.Add(Item("IDM Boost   (Ctrl+Alt+B)", async () => await _c.SetBoostAsync(!_c.BoostOn), check: _c.BoostOn));
            m.Items.Add(Item("Encrypted DNS", async () => { if (_c.DnsOn) await _c.RestoreDnsAsync(); else await _c.ApplyDnsAsync(); }, check: _c.DnsOn));
            m.Items.Add(Item($"Unblock ({_c.DpiEngineName})", async () => await _c.SetDpiAsync(!_c.DpiOn), check: _c.DpiOn));
            m.Items.Add(Sep());
            m.Items.Add(Item("Open NetSplit", () => App.Current.ShowMain()));
            m.Items.Add(Item("Undo all changes", async () => await _c.UndoAllAsync(), danger: true));
            m.Items.Add(Sep());
            m.Items.Add(Item("Quit", () => App.Current.Quit()));
            return m;
        }

        private static MenuItem Item(string text, Action? onClick, bool enabled = true, bool? check = null, bool danger = false)
        {
            var row = new DockPanel();
            var mark = new TextBlock { Text = check == true ? "✓" : "", Width = 18, Foreground = Palette.Good, FontWeight = FontWeights.SemiBold };
            DockPanel.SetDock(mark, Dock.Left);
            row.Children.Add(mark);
            row.Children.Add(new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis });
            var it = new MenuItem { Header = row, IsEnabled = enabled };
            if (danger) it.Foreground = Res("DangerBrush", Palette.Danger);
            if (onClick != null) it.Click += (_, _) => onClick();
            return it;
        }

        private static Border Sep() => new() { Height = 1, Margin = new Thickness(8, 4, 8, 4), Background = Res("BorderBrush", Palette.Muted), IsHitTestVisible = false };

        public void Dispose()
        {
            _c.PropertyChanged -= OnChanged;
            if (_menu != null) _menu.IsOpen = false;
            if (_added)
            {
                var d = Data(0);
                Shell_NotifyIconW(NIM_DELETE, ref d);
                _added = false;
            }
            if (_icon != IntPtr.Zero) DestroyIcon(_icon);
            _wnd.Dispose();
            _flyout?.Close();
        }
    }
}
