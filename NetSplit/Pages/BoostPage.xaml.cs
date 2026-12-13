using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NetSplit.Pages
{
    public partial class BoostPage : UserControl
    {
        public BoostPage()
        {
            InitializeComponent();
            Controller.I.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(Controller.IdmStatusOk) or nameof(Controller.AirStatusOk) or nameof(Controller.AirStatus)) UpdateBadges();
            };
            Loaded += (_, _) => UpdateBadges();
        }

        private void UpdateBadges()
        {
            Set(idmBadge, idmMark, Controller.I.IdmStatusOk);
            Set(airBadge, airMark, Controller.I.AirStatusOk);
        }

        private static void Set(Border badge, TextBlock mark, bool ok)
        {
            badge.Background = ok ? Palette.GoodBg : Palette.WarnBg;
            mark.Foreground = ok ? Palette.Good : Palette.Warn;
            mark.Text = ok ? "✓" : "!";
        }

        private async void Toggle_Click(object sender, RoutedEventArgs e) => await Controller.I.SetBoostAsync(!Controller.I.BoostOn);

        private async void Test_Click(object sender, RoutedEventArgs e)
        {
            var b = (Button)sender;
            b.IsEnabled = false;
            try { await Controller.I.TestDownloadAsync(); }
            finally { b.IsEnabled = true; }
        }

        private async void RestartAir_Click(object sender, RoutedEventArgs e)
        {
            var b = (Button)sender;
            b.IsEnabled = false;
            try { await Controller.I.RestartAirExplorerAsync(); }
            finally { b.IsEnabled = true; }
        }

        private async void RestartIdm_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(Window.GetWindow(this), "IDM will close and open again so it uses Boost.\n\nDownloads that are running now pause; resume them in IDM afterwards.",
                    "Restart IDM", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            var b = (Button)sender;
            b.IsEnabled = false;
            try { await Controller.I.RestartIdmAsync(); }
            finally { b.IsEnabled = true; }
        }

        private void Port_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) ((TextBox)sender).GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        }
    }
}
