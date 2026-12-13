using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetSplit.Pages;

namespace NetSplit
{
    public partial class MainWindow : Window
    {
        private readonly Dictionary<string, FrameworkElement> _pages = new();
        private bool _toldAboutTray;
        private string _current = "";

        public MainWindow()
        {
            InitializeComponent();
            DataContext = Controller.I;
            Icon = IconFactory.WindowIcon();
            SourceInitialized += (_, _) =>
            {
                DarkTitleBar.Apply(this);
                if (DarkTitleBar.TryMica(this))
                {
                    // Let a little of the Mica backdrop through; cards stay solid.
                    Root.Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x05, 0x07, 0x0B));
                    RailHost.Background = new SolidColorBrush(Color.FromArgb(0xD0, 0x08, 0x0C, 0x12));
                }
            };
            IsVisibleChanged += (_, _) => ReportVisible();
            StateChanged += (_, _) => ReportVisible();
            Navigate("dash");
        }

        private void ReportVisible() => Controller.I.SetWindowVisible(IsVisible && WindowState != WindowState.Minimized);

        public void Navigate(string page)
        {
            RadioButton r = page switch
            {
                "routing" => NavRouting,
                "boost" => NavBoost,
                "dns" => NavDns,
                "unblock" or "dpi" => NavUnblock,
                "settings" => NavSettings,
                _ => NavDash,
            };
            if (r.IsChecked == true) Show((string)r.CommandParameter);
            else r.IsChecked = true;
        }

        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            if (PageHost == null) return; // during InitializeComponent
            Show((string)((RadioButton)sender).CommandParameter);
        }

        private void Show(string tag)
        {
            if (tag == _current) return;
            _current = tag;
            if (!_pages.TryGetValue(tag, out var page))
            {
                page = tag switch
                {
                    "routing" => new RoutingPage(),
                    "boost" => new BoostPage(),
                    "dns" => new DnsPage(),
                    "unblock" => new UnblockPage(),
                    "settings" => new SettingsPage(),
                    _ => new DashboardPage(),
                };
                _pages[tag] = page;
            }
            PageHost.Content = page;
            Anim.PageIn(page);
            Controller.I.OnPageShown(tag);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!App.Quitting)
            {
                // Closing the window keeps NetSplit running in the tray.
                e.Cancel = true;
                Hide();
                if (!_toldAboutTray)
                {
                    _toldAboutTray = true;
                    App.Current.TrayBalloon("NetSplit is still running in the tray. Right-click the icon to quit.");
                }
            }
            base.OnClosing(e);
        }
    }
}
