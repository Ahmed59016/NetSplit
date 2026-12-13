using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace NetSplit
{
    public abstract class Observable : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void Raise([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
        protected bool Set<T>(ref T field, T value, [CallerMemberName] string? n = null)
        {
            if (Equals(field, value)) return false;
            field = value;
            Raise(n);
            return true;
        }
    }

    public static class Palette
    {
        public static readonly Color LanC = Color.FromRgb(0x4D, 0xB3, 0xFF);
        public static readonly Color WifiC = Color.FromRgb(0xA0, 0x8C, 0xFF);
        public static readonly Brush Lan = F(LanC);
        public static readonly Brush Wifi = F(WifiC);
        public static readonly Brush Good = F(Color.FromRgb(0x5B, 0xE4, 0x9B));
        public static readonly Brush GoodBg = F(Color.FromRgb(0x0F, 0x2A, 0x1E));
        public static readonly Brush Warn = F(Color.FromRgb(0xFF, 0x9F, 0x7A));
        public static readonly Brush WarnBg = F(Color.FromRgb(0x2E, 0x1A, 0x12));
        public static readonly Brush Muted = F(Color.FromRgb(0x7F, 0x8C, 0x9C));
        public static readonly Brush Text = F(Color.FromRgb(0xEA, 0xF0, 0xF6));
        public static readonly Brush Text2 = F(Color.FromRgb(0xB8, 0xC3, 0xCF));
        public static readonly Brush Danger = F(Color.FromRgb(0xFF, 0xB4, 0xA8));
        public static readonly Brush LanTile = F(Color.FromRgb(0x12, 0x22, 0x38));
        public static readonly Brush WifiTile = F(Color.FromRgb(0x1E, 0x18, 0x38));

        public static Brush F(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    }

    /// <summary>One block in "Now downloading" / one tile in the connection map.</summary>
    /// <summary>Updated in place every second, so the blocks on screen are reused instead of rebuilt.</summary>
    public sealed class ChunkVm : Observable
    {
        private int _number;
        private string _linkText = "";
        private Brush _color = Palette.Lan;
        private double _fill;
        private string _tip = "";

        public int Number { get => _number; set => Set(ref _number, value); }
        public string LinkText { get => _linkText; set => Set(ref _linkText, value); }
        public Brush Color { get => _color; set => Set(ref _color, value); }
        public double Fill { get => _fill; set => Set(ref _fill, value); }   // 0..1
        public string Tip { get => _tip; set => Set(ref _tip, value); }
    }

    public sealed class HealthItem
    {
        public bool Ok { get; init; }
        public string Text { get; init; } = "";
        public string? FixText { get; init; }
        public Func<System.Threading.Tasks.Task>? Fix { get; init; }
        public bool HasFix => Fix != null;
        public string Mark => Ok ? "✓" : "!";
        public Brush MarkBrush => Ok ? Palette.Good : Palette.Warn;
        public Brush MarkBg => Ok ? Palette.GoodBg : Palette.WarnBg;
        public string Key => (Ok ? "1" : "0") + Text + FixText;
    }

    public sealed class ActivityLine
    {
        public string Time { get; init; } = "";
        public string Text { get; init; } = "";
        public Brush TimeBrush { get; init; } = Palette.Good;
    }

    public sealed class ProviderVm : Observable
    {
        private bool _selected;
        private string _ms = "…";
        private double _bar;

        public string Name { get; init; } = "";
        public string Ips { get; init; } = "";
        public string Note { get; init; } = "";
        public bool Selected { get => _selected; set => Set(ref _selected, value); }
        public string Ms { get => _ms; set => Set(ref _ms, value); }
        /// <summary>0..1, longer is faster.</summary>
        public double Bar { get => _bar; set => Set(ref _bar, value); }
    }

    public sealed class SwatchVm
    {
        public string Name { get; init; } = "";
        public Brush Brush { get; init; } = Palette.Lan;
        public bool Selected { get; init; }
    }

    public sealed class ToolVm
    {
        public string Name { get; init; } = "";
        public string Path { get; init; } = "";
        public bool Ok { get; init; }
        public string Button { get; init; } = "";
        public string Mark => Ok ? "✓" : "!";
        public Brush MarkBrush => Ok ? Palette.Good : Palette.Warn;
        public Brush MarkBg => Ok ? Palette.GoodBg : Palette.WarnBg;
    }
}
