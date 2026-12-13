using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NetSplit
{
    /// <summary>IsChecked="{Binding Prop, Converter={StaticResource Eq}, ConverterParameter=Value}" for radio groups.</summary>
    public sealed class EqConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is true && parameter != null)
                return targetType.IsEnum ? Enum.Parse(targetType, parameter.ToString()!, true) : parameter.ToString()!;
            return Binding.DoNothing;
        }
    }

    /// <summary>NetSplit's logo and program icons, drawn with WPF (no System.Drawing / Windows Forms).</summary>
    public static class IconFactory
    {
        private static readonly Color Accent = Color.FromRgb(0x4D, 0xB3, 0xFF);
        private static readonly Color Tile = Color.FromRgb(0x08, 0x0C, 0x12);

        /// <summary>Draws the NetSplit logo (split-arrow glyph from the mockup) at size × size pixels, as straight BGRA.</summary>
        public static BitmapSource Draw(int size, bool tile)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                double glyph = size;
                if (tile)
                {
                    var b = new SolidColorBrush(Tile); b.Freeze();
                    dc.DrawRoundedRectangle(b, null, new Rect(0, 0, size, size), size * 0.22, size * 0.22);
                    glyph = size * 0.78;
                }
                double s = glyph / 24, off = (size - glyph) / 2;
                dc.PushTransform(new MatrixTransform(s, 0, 0, s, off, off));
                var brush = new SolidColorBrush(Accent); brush.Freeze();
                var pen = new Pen(brush, tile ? 2.2 : 2.6) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                pen.Freeze();
                dc.DrawGeometry(null, pen, Geometry.Parse("M4,6 L10,6 L14,12 L10,18 L4,18 M20,6 L14,6 M20,18 L14,18"));
                dc.Pop();
            }
            var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var straight = new FormatConvertedBitmap(rtb, PixelFormats.Bgra32, null, 0); // icons want un-premultiplied alpha
            straight.Freeze();
            return straight;
        }

        private static readonly System.Collections.Generic.Dictionary<string, ImageSource?> FileIcons = new(StringComparer.OrdinalIgnoreCase);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFOW
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfoW(string path, uint attr, ref SHFILEINFOW info, uint size, uint flags);

        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);

        /// <summary>The program's own icon (cached), or null.</summary>
        public static ImageSource? ForFile(string path)
        {
            if (FileIcons.TryGetValue(path, out var cached)) return cached;
            ImageSource? src = null;
            try
            {
                if (System.IO.File.Exists(path))
                {
                    var info = new SHFILEINFOW();
                    SHGetFileInfoW(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFOW>(), 0x100 /* SHGFI_ICON | SHGFI_LARGEICON */);
                    if (info.hIcon != IntPtr.Zero)
                    {
                        try
                        {
                            var bs = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                            bs.Freeze();
                            src = bs;
                        }
                        finally { DestroyIcon(info.hIcon); }
                    }
                }
            }
            catch { }
            FileIcons[path] = src;
            return src;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bpp, byte[] bits);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr CreateIconIndirect(ref ICONINFO info);

        /// <summary>The tray icon as a Windows HICON (the caller destroys it).</summary>
        public static IntPtr TrayHIcon()
        {
            const int size = 32;
            var bmp = Draw(size, false);
            var px = new byte[size * size * 4];
            bmp.CopyPixels(px, size * 4, 0);
            var bmi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = size, biHeight = -size, biPlanes = 1, biBitCount = 32 };
            var color = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (color == IntPtr.Zero) return IntPtr.Zero;
            Marshal.Copy(px, 0, bits, px.Length);
            var mask = CreateBitmap(size, size, 1, 1, new byte[size * size / 8]);
            try
            {
                var ii = new ICONINFO { fIcon = true, hbmMask = mask, hbmColor = color };
                return CreateIconIndirect(ref ii);
            }
            finally { DeleteObject(color); DeleteObject(mask); }
        }

        public static BitmapSource WindowIcon() => Draw(64, true);
    }

    public static class DarkTitleBar
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins m);

        [StructLayout(LayoutKind.Sequential)]
        private struct Margins { public int L, R, T, B; }

        public static void Apply(Window w)
        {
            try
            {
                var h = new WindowInteropHelper(w).Handle;
                int on = 1;
                DwmSetWindowAttribute(h, 20, ref on, 4);           // immersive dark mode
                int caption = 0x000B0705;                           // #05070B as COLORREF (BGR)
                DwmSetWindowAttribute(h, 35, ref caption, 4);       // caption color (Windows 11)
                int text = 0x00F6F0EA;                              // #EAF0F6
                DwmSetWindowAttribute(h, 36, ref text, 4);
            }
            catch { }
        }

        /// <summary>
        /// Windows 11 (22H2+): Mica backdrop behind the window. Returns false on Windows 10, where the flat
        /// background colour is used instead.
        /// </summary>
        public static bool TryMica(Window w)
        {
            if (Environment.OSVersion.Version.Build < 22621) return false;
            try
            {
                var h = new WindowInteropHelper(w).Handle;
                var src = HwndSource.FromHwnd(h);
                if (src?.CompositionTarget == null) return false;
                int backdrop = 2; // DWMSBT_MAINWINDOW (Mica)
                if (DwmSetWindowAttribute(h, 38, ref backdrop, 4) != 0) return false;
                var m = new Margins { L = -1, R = -1, T = -1, B = -1 };
                DwmExtendFrameIntoClientArea(h, ref m);
                src.CompositionTarget.BackgroundColor = System.Windows.Media.Colors.Transparent;
                w.Background = System.Windows.Media.Brushes.Transparent;
                return true;
            }
            catch { return false; }
        }
    }

    /// <summary>Small attached properties used by the theme and pages.</summary>
    public static class Ui
    {
        public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached("Radius", typeof(CornerRadius), typeof(Ui),
            new FrameworkPropertyMetadata(new CornerRadius(10)));
        public static CornerRadius GetRadius(DependencyObject d) => (CornerRadius)d.GetValue(RadiusProperty);
        public static void SetRadius(DependencyObject d, CornerRadius v) => d.SetValue(RadiusProperty, v);

        /// <summary>Background of a checked segmented pill.</summary>
        public static readonly DependencyProperty OnProperty = DependencyProperty.RegisterAttached("On", typeof(System.Windows.Media.Brush), typeof(Ui),
            new FrameworkPropertyMetadata(null));
        public static System.Windows.Media.Brush GetOn(DependencyObject d) => (System.Windows.Media.Brush)d.GetValue(OnProperty);
        public static void SetOn(DependencyObject d, System.Windows.Media.Brush v) => d.SetValue(OnProperty, v);

        /// <summary>
        /// Letter-spaced caps text (the design's 0.1–0.12em tracking): WPF has no letter-spacing, so hair spaces
        /// are put between the characters.
        /// </summary>
        public static readonly DependencyProperty SpacedProperty = DependencyProperty.RegisterAttached("Spaced", typeof(string), typeof(Ui),
            new PropertyMetadata(null, (d, e) =>
            {
                if (d is System.Windows.Controls.TextBlock tb)
                    tb.Text = e.NewValue is string s ? string.Join(" ", s.ToCharArray()) : "";
            }));
        public static string GetSpaced(DependencyObject d) => (string)d.GetValue(SpacedProperty);
        public static void SetSpaced(DependencyObject d, string v) => d.SetValue(SpacedProperty, v);
    }

    public sealed class InverseBoolConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    }

    /// <summary>true → Visible; with ConverterParameter=Invert, true → Collapsed.</summary>
    public sealed class VisConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            bool v = value switch { bool b => b, int i => i > 0, string s => !string.IsNullOrEmpty(s), null => false, _ => true };
            if (parameter as string == "Invert") v = !v;
            return v ? Visibility.Visible : Visibility.Collapsed;
        }
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
