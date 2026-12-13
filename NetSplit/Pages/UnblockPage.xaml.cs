using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace NetSplit
{
    /// <summary>Text for one GoodbyeDPI mode card.</summary>
    public sealed class ModeInfo
    {
        public string Name { get; set; } = "";
        public string Flag { get; set; } = "";
        public string Note { get; set; } = "";
    }
}

namespace NetSplit.Pages
{
    public partial class UnblockPage : UserControl
    {
        public UnblockPage()
        {
            InitializeComponent();
            Controller.I.Activity.CollectionChanged += (_, _) => LogScroll.ScrollToEnd();
            Loaded += (_, _) => LogScroll.ScrollToEnd();
            Controller.I.ZapretBlocked += AskDefender;
        }

        /// <summary>Defender removed the Zapret download: explain, and let the user decide.</summary>
        private async void AskDefender()
        {
            var r = MessageBox.Show(Window.GetWindow(this)!,
                "Microsoft Defender blocked the Zapret download (it reports it as Trojan:Win32/Suschil). " +
                "Zapret is open source (github.com/bol-van/zapret) and changes network packets with the WinDivert driver, " +
                "which antivirus tools often flag. Defender can't tell your copy is the real one, and neither can NetSplit for certain; " +
                "NetSplit does check every file against the release's published checksums.\n\n" +
                "Allow it by excluding only this folder from Defender scans?\n" + NetSplit.Core.Zapret.Dir + "\n\n" +
                "Anything placed in that folder won't be scanned. Remove on the Unblock page deletes Zapret and this exclusion again.\n\n" +
                "Choose No to keep using GoodbyeDPI.",
                "Allow Zapret in Microsoft Defender?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (r == MessageBoxResult.Yes) await Controller.I.AllowZapretAndRetryAsync();
            else Controller.I.Info("Zapret wasn't installed. GoodbyeDPI still works.");
        }

        private void AddSite_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(SiteBox.Text)) return;
            Controller.I.AddZapretSite(SiteBox.Text);
            SiteBox.Clear();
        }

        private void SiteBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter) AddSite_Click(sender, e);
        }

        private void RemoveSite_Click(object sender, RoutedEventArgs e) => Controller.I.RemoveZapretSite((string)((FrameworkElement)sender).Tag);

        private async void RemoveZapret_Click(object sender, RoutedEventArgs e)
        {
            var r = MessageBox.Show(Window.GetWindow(this)!, "Delete NetSplit's copy of Zapret" +
                (Controller.I.ZapretDefenderExclusion ? " and remove the Defender exclusion for its folder?" : "?"),
                "Remove Zapret", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (r == MessageBoxResult.Yes) await Controller.I.RemoveZapretAsync();
        }

        private async void Toggle_Click(object sender, RoutedEventArgs e) => await Controller.I.SetDpiAsync(!Controller.I.DpiOn);
        private async void SaveFlags_Click(object sender, RoutedEventArgs e) => await Controller.I.SaveDpiFlagsAsync();
        private async void Download_Click(object sender, RoutedEventArgs e)
        {
            var b = (Button)sender;
            b.IsEnabled = false;
            try { await Controller.I.DownloadDpiEngineAsync(); }
            finally { b.IsEnabled = true; }
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            bool z = Controller.I.IsZapret;
            var dlg = new OpenFileDialog
            {
                Title = z ? "Pick Zapret's winws.exe" : "Pick goodbyedpi.exe",
                Filter = (z ? "Zapret|winws.exe" : "GoodbyeDPI|goodbyedpi.exe") + "|Programs (*.exe)|*.exe",
                CheckFileExists = true,
            };
            try
            {
                var dir = Path.GetDirectoryName(Controller.I.DpiEnginePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
            }
            catch { }
            if (dlg.ShowDialog(Window.GetWindow(this)) == true) Controller.I.DpiEnginePath = dlg.FileName;
        }
    }
}
