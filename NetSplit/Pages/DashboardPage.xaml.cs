using System.Windows;
using System.Windows.Controls;

namespace NetSplit.Pages
{
    public partial class DashboardPage : UserControl
    {
        public DashboardPage() => InitializeComponent();

        private async void Master_Click(object sender, RoutedEventArgs e) => await Controller.I.ToggleMasterAsync();
        private async void Undo_Click(object sender, RoutedEventArgs e) => await Controller.I.UndoAllAsync();
        private void GoRouting_Click(object sender, RoutedEventArgs e) => App.Current.ShowPage("routing");

        private async void Fix_Click(object sender, RoutedEventArgs e)
        {
            if (((FrameworkElement)sender).DataContext is HealthItem { Fix: { } fix })
            {
                try { await fix(); }
                catch (System.Exception ex) { Controller.I.Error(ex.Message); }
                Controller.I.UpdateHealth();
            }
        }
    }
}
