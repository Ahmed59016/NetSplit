using System.Windows;
using System.Windows.Controls;

namespace NetSplit.Pages
{
    public partial class DnsPage : UserControl
    {
        public DnsPage() => InitializeComponent();

        private async void Provider_Click(object sender, RoutedEventArgs e)
        {
            if (((FrameworkElement)sender).DataContext is ProviderVm p) await Controller.I.PickProviderAsync(p.Name);
        }

        private async void Restore_Click(object sender, RoutedEventArgs e) => await Controller.I.RestoreDnsAsync();
        private async void SaveCustom_Click(object sender, RoutedEventArgs e) => await Controller.I.SaveCustomDnsAsync();
        private async void UseCustom_Click(object sender, RoutedEventArgs e) => await Controller.I.PickProviderAsync("Custom");
        private void DeleteCustom_Click(object sender, RoutedEventArgs e) => Controller.I.DeleteCustomDns();
    }
}
