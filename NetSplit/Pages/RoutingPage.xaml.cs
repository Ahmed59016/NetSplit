using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NetSplit.Core;

namespace NetSplit.Pages
{
    public partial class RoutingPage : UserControl
    {
        public RoutingPage() => InitializeComponent();

        private static Controller C => Controller.I;

        private void AddApp_Click(object sender, RoutedEventArgs e)
        {
            new AddAppWindow { Owner = Window.GetWindow(this) }.ShowDialog();
        }

        private void Drop_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Drop_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
            foreach (var f in files)
            {
                if (f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                    C.AddApp(f);
                else C.Error($"{Path.GetFileName(f)} is not a program or shortcut.");
            }
        }

        private async void FindGames_Click(object sender, RoutedEventArgs e)
        {
            FindGames.IsEnabled = false;
            try
            {
                var games = await Task.Run(Games.Find);
                var menu = new ContextMenu { PlacementTarget = FindGames, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
                var have = C.Apps.Select(a => a.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var fresh = games.Where(g => !have.Contains(g.Exe)).ToList();
                if (games.Count == 0)
                    menu.Items.Add(new MenuItem { Header = "No Steam or Epic games found on this PC", IsEnabled = false });
                else if (fresh.Count == 0)
                    menu.Items.Add(new MenuItem { Header = "All your Steam and Epic games are already in the list", IsEnabled = false });
                else
                {
                    if (fresh.Count > 1)
                    {
                        var all = new MenuItem { Header = $"Add all {fresh.Count} games", FontWeight = FontWeights.Bold };
                        all.Click += (_, _) => { foreach (var g in fresh) C.AddApp(g.Exe, g.Name); };
                        menu.Items.Add(all);
                    }
                    foreach (var g in fresh)
                    {
                        var it = new MenuItem { Header = $"{g.Name}   ·   {g.Source}", ToolTip = g.Exe };
                        it.Click += (_, _) => C.AddApp(g.Exe, g.Name);
                        menu.Items.Add(it);
                    }
                }
                menu.IsOpen = true;
            }
            catch (Exception ex) { C.Error("Could not look for games: " + ex.Message); }
            finally { FindGames.IsEnabled = true; }
        }

        private void Launch_Click(object sender, RoutedEventArgs e)
        {
            if (((FrameworkElement)sender).DataContext is AppEntry a) C.LaunchApp(a);
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            if (((FrameworkElement)sender).DataContext is AppEntry a) C.RemoveApp(a);
        }

        // ---- speed limit editor ----

        private static string Fmt(double v) => v > 0 ? v.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture) : "";

        public void OpenLimit(AppEntry a, UIElement anchor)
        {
            LimitPopup.DataContext = a;
            DownBox.Text = Fmt(a.DownLimit);
            UpBox.Text = Fmt(a.UpLimit);
            LimitError.Visibility = Visibility.Collapsed;
            LimitPopup.PlacementTarget = anchor;
            LimitPopup.IsOpen = true;
            DownBox.Focus();
            DownBox.SelectAll();
        }

        private void Limit_Click(object sender, RoutedEventArgs e)
        {
            if (((FrameworkElement)sender).DataContext is AppEntry a) OpenLimit(a, (UIElement)sender);
        }

        private void Preset_Click(object sender, RoutedEventArgs e)
        {
            DownBox.Text = (string)((Button)sender).Content;
        }

        private static bool TryRate(string s, out double v)
        {
            s = s.Trim().Replace(',', '.');
            if (s.Length == 0) { v = 0; return true; }
            return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v)
                   && v >= 0 && v <= 10_000;
        }

        private void LimitApply_Click(object sender, RoutedEventArgs e)
        {
            if (LimitPopup.DataContext is not AppEntry a) return;
            if (!TryRate(DownBox.Text, out var down) || !TryRate(UpBox.Text, out var up))
            {
                LimitError.Text = "Type a number of MB/s, like 2 or 0.5 (empty = no limit).";
                LimitError.Visibility = Visibility.Visible;
                return;
            }
            if ((down > 0 && down < 0.01) || (up > 0 && up < 0.01))
            {
                LimitError.Text = "The smallest limit is 0.01 MB/s (10 KB/s).";
                LimitError.Visibility = Visibility.Visible;
                return;
            }
            a.DownLimit = down;
            a.UpLimit = up;
            LimitPopup.IsOpen = false;
            C.Info(!a.HasLimit ? $"{a.Name} has no speed limit."
                   : $"{a.Name} is limited to " + string.Join(" and ", new[]
                     {
                         a.DownLimit > 0 ? AppEntry.Mb(a.DownLimit) + " download" : null,
                         a.UpLimit > 0 ? AppEntry.Mb(a.UpLimit) + " upload" : null,
                     }.Where(s => s != null)) + ".");
        }

        private void LimitClear_Click(object sender, RoutedEventArgs e)
        {
            if (LimitPopup.DataContext is AppEntry a) { a.DownLimit = 0; a.UpLimit = 0; C.Info($"{a.Name} has no speed limit."); }
            LimitPopup.IsOpen = false;
        }
    }
}
