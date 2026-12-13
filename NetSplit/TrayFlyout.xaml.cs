using System;
using System.Windows;

namespace NetSplit
{
    public partial class TrayFlyout : Window
    {
        public DateTime HiddenAt { get; private set; }

        public TrayFlyout()
        {
            InitializeComponent();
            DataContext = Controller.I;
            Deactivated += (_, _) => HideFlyout();
            IsVisibleChanged += (_, _) =>
            {
                // While hidden, no bindings: the live values change every second and would update an invisible window.
                DataContext = IsVisible ? Controller.I : null;
                Controller.I.SetFlyoutVisible(IsVisible);
            };
        }

        public void ShowNearTray()
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 12;
            Top = wa.Bottom - Height - 12;
            Show();
            Anim.PageIn(Root);
            Activate();
        }

        private void HideFlyout()
        {
            if (!IsVisible) return;
            HiddenAt = DateTime.UtcNow;
            Hide();
        }

        private void Open_Click(object sender, RoutedEventArgs e)
        {
            HideFlyout();
            App.Current.ShowMain();
        }

        private async void Master_Click(object sender, RoutedEventArgs e) => await Controller.I.ToggleMasterAsync();
        private async void Undo_Click(object sender, RoutedEventArgs e) => await Controller.I.UndoAllAsync();

        private void Quit_Click(object sender, RoutedEventArgs e)
        {
            HideFlyout();
            App.Current.Quit();
        }
    }
}
