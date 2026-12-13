using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NetSplit.Core;

namespace NetSplit.Pages
{
    public partial class SettingsPage : UserControl
    {
        public SettingsPage() => InitializeComponent();

        private static Controller C => Controller.I;

        private async void Tool_Click(object sender, RoutedEventArgs e)
        {
            var name = (string)((FrameworkElement)sender).Tag;
            bool ok = ((FrameworkElement)sender).DataContext is ToolVm { Ok: true };
            if (name == "GoodbyeDPI")
            {
                if (ok)
                {
                    var p = PickExe("Pick goodbyedpi.exe", "GoodbyeDPI|goodbyedpi.exe|Programs (*.exe)|*.exe", C.GoodbyeDpiPath);
                    if (p != null) C.GoodbyeDpiPath = p;
                }
                else await C.DownloadGoodbyeDpiAsync();
            }
            else if (name == "Zapret")
            {
                if (ok)
                {
                    var p = PickExe("Pick Zapret's winws.exe", "Zapret|winws.exe|Programs (*.exe)|*.exe", C.ZapretPathForSettings);
                    if (p != null) C.ZapretPathForSettings = p;
                }
                else await C.DownloadZapretAsync();
            }
            else
            {
                if (!ok)
                {
                    var found = Win32.FindForceBindIp();
                    if (found != null) { C.ForceBindIpPath = found; C.Info("Found ForceBindIP at " + found); return; }
                    C.OpenForceBindIpPage();
                }
                var p = PickExe("Pick ForceBindIP.exe", "ForceBindIP|ForceBindIP*.exe|Programs (*.exe)|*.exe", C.ForceBindIpPath);
                if (p != null) C.ForceBindIpPath = p;
            }
        }

        private string? PickExe(string title, string filter, string current)
        {
            var dlg = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
            try
            {
                var dir = Path.GetDirectoryName(current);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
            }
            catch { }
            return dlg.ShowDialog(Window.GetWindow(this)) == true ? dlg.FileName : null;
        }

        private void Swatch_Click(object sender, RoutedEventArgs e) => C.Accent = (string)((FrameworkElement)sender).Tag;

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(Store.Dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Store.Dir}\"") { UseShellExecute = true });
        }

        private async void Undo_Click(object sender, RoutedEventArgs e) => await C.UndoAllAsync();
    }
}
