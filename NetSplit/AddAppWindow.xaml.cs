using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using NetSplit.Core;

namespace NetSplit
{
    public sealed class PickVm : Observable
    {
        private bool _selected;
        private object? _icon;
        public string Name { get; init; } = "";
        public string Exe { get; init; } = "";
        public string Detail { get; init; } = "";
        public string? Badge { get; init; }
        public Brush BadgeFg { get; init; } = Palette.Good;
        public Brush BadgeBg { get; init; } = Palette.GoodBg;
        public string InListText { get; init; } = "";
        public Action? SelectionChanged;
        public bool Selected { get => _selected; set { if (Set(ref _selected, value)) SelectionChanged?.Invoke(); } }
        public object? Icon { get => _icon; set => Set(ref _icon, value); }
    }

    /// <summary>"+ Add app": pick from running programs or from installed games/apps, then LAN or Wi-Fi.</summary>
    public partial class AddAppWindow : Window
    {
        private List<PickVm> _running = new(), _installed = new();
        private bool _installedLoaded;
        private readonly HashSet<string> _inList;
        private static Controller C => Controller.I;

        public AddAppWindow()
        {
            InitializeComponent();
            _inList = C.Apps.Select(a => a.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Loaded += async (_, _) => { Search.Focus(); await LoadRunningAsync(); };
            PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        }

        private bool OnRunningTab => TabRunning.IsChecked == true;
        private List<PickVm> Current => OnRunningTab ? _running : _installed;

        private PickVm Make(CatalogApp a, string detail, string? badge, bool net)
        {
            bool have = _inList.Contains(a.Exe);
            var vm = new PickVm
            {
                Name = a.Name,
                Exe = a.Exe,
                Detail = detail,
                Badge = badge,
                BadgeFg = net ? Palette.Good : Palette.Text2,
                BadgeBg = net ? Palette.GoodBg : Palette.LanTile,
                InListText = have ? "in your list" : "",
                SelectionChanged = UpdateFooter,
            };
            return vm;
        }

        private async Task LoadRunningAsync()
        {
            Busy("Looking at open apps…");
            var apps = await Task.Run(AppCatalog.Running);
            _running = apps.Select(a => Make(a, ShortPath(a.Exe),
                a.Connections > 0 ? $"● {a.Connections} connection{(a.Connections == 1 ? "" : "s")}" : null, a.Connections > 0)).ToList();
            await FillIconsAsync(_running);
            if (OnRunningTab) Show(_running);
        }

        private async Task LoadInstalledAsync()
        {
            Busy("Finding Steam, Epic and installed apps…");
            var apps = await Task.Run(AppCatalog.Installed);
            _installed = apps.Select(a => Make(a, ShortPath(a.Exe), a.Source, false)).ToList();
            _installedLoaded = true;
            await FillIconsAsync(_installed);
            if (!OnRunningTab) Show(_installed);
        }

        /// <summary>Icons load in small batches so the window stays responsive.</summary>
        private async Task FillIconsAsync(List<PickVm> items)
        {
            int i = 0;
            foreach (var it in items)
            {
                it.Icon = IconFactory.ForFile(it.Exe);
                if (++i % 12 == 0) await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        private void Busy(string text)
        {
            List.ItemsSource = null;
            Empty.Text = text;
            Empty.Visibility = Visibility.Visible;
            Hint.Text = "";
        }

        private void Show(List<PickVm> items)
        {
            var q = Search.Text.Trim();
            var shown = q.Length == 0 ? items
                : items.Where(i => i.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
                                   i.Exe.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
            List.ItemsSource = shown;
            Empty.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Empty.Text = items.Count == 0 ? (OnRunningTab ? "No open apps found." : "Nothing found. Use Browse… to pick a program.") : "No apps match your search.";
            if (OnRunningTab)
            {
                int net = items.Count(i => i.Badge != null);
                Hint.Text = $"{items.Count} open apps · {net} using the network right now (shown first)";
            }
            else
            {
                int games = items.Count(i => i.Badge is "Steam" or "Epic");
                Hint.Text = $"{games} Steam/Epic games · {items.Count - games} apps from the Start menu";
            }
            UpdateFooter();
        }

        private void UpdateFooter()
        {
            var sel = _running.Concat(_installed).Where(i => i.Selected).Select(i => i.Exe).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            AddBtn.IsEnabled = sel > 0;
            AddBtn.Content = sel <= 1 ? "Add app" : $"Add {sel} apps";
            SelText.Text = sel == 0 ? "Select one or more apps" : $"{sel} selected";
        }

        private static string ShortPath(string p)
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (p.StartsWith(pf86, StringComparison.OrdinalIgnoreCase)) return "Program Files (x86)" + p.Substring(pf86.Length);
            if (p.StartsWith(pf, StringComparison.OrdinalIgnoreCase)) return "Program Files" + p.Substring(pf.Length);
            if (p.StartsWith(user, StringComparison.OrdinalIgnoreCase)) return "~" + p.Substring(user.Length);
            return p;
        }

        private async void Tab_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            BrowseBtn.Visibility = OnRunningTab ? Visibility.Collapsed : Visibility.Visible;
            Search.Tag = OnRunningTab ? "Search apps…" : "Search games and apps…";
            if (!OnRunningTab && !_installedLoaded) await LoadInstalledAsync();
            else Show(Current);
        }

        private void Search_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (IsLoaded && List.ItemsSource != null) Show(Current);
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (OnRunningTab) await LoadRunningAsync();
            else await LoadInstalledAsync();
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Pick a game or app",
                Filter = "Programs and shortcuts (*.exe;*.lnk)|*.exe;*.lnk",
                CheckFileExists = true,
                Multiselect = true,
                DereferenceLinks = false,
            };
            if (dlg.ShowDialog(this) != true) return;
            var link = UseWifi.IsChecked == true ? Link.Wifi : Link.Lan;
            int added = dlg.FileNames.Count(f => C.AddApp(f, null, link, quiet: true));
            Done(added, link);
        }

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            var link = UseWifi.IsChecked == true ? Link.Wifi : Link.Lan;
            var picked = _running.Concat(_installed).Where(i => i.Selected)
                .GroupBy(i => i.Exe, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            int added = picked.Count(p => C.AddApp(p.Exe, p.Name, link, quiet: true));
            Done(added, link);
        }

        private void Done(int count, Link link)
        {
            if (count > 0) C.Info($"{count} app{(count == 1 ? "" : "s")} set to use {(link == Link.Lan ? "LAN" : "Wi‑Fi")}. Launch them from App routing.");
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

        private void Header_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }
    }
}
