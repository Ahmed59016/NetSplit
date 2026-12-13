using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace NetSplit
{
    /// <summary>Global animation switch (Settings → Animations, paused while a full-screen game runs).</summary>
    public static class Anim
    {
        public static bool Enabled { get; set; } = true;

        public static readonly IEasingFunction Ease = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });

        private static IEasingFunction Freeze(CubicEase e) { e.Freeze(); return e; }

        /// <summary>Animates a double property, or sets it straight away when animations are off.</summary>
        public static void To(IAnimatable target, DependencyProperty dp, double to, int ms)
        {
            // A change too small to see isn't worth ~20 frames of rendering.
            var d = (DependencyObject)target;
            if (!Enabled || ms <= 0 || Math.Abs((double)d.GetValue(dp) - to) < 0.004)
            {
                target.BeginAnimation(dp, null);
                d.SetValue(dp, to);
                return;
            }
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Ease };
            a.Freeze();
            target.BeginAnimation(dp, a, HandoffBehavior.SnapshotAndReplace);
        }

        /// <summary>Page switch: fade in plus an 8 px upward slide over 180 ms.</summary>
        public static void PageIn(FrameworkElement page)
        {
            if (!Enabled) { page.Opacity = 1; page.RenderTransform = Transform.Identity; return; }
            var tt = new TranslateTransform(0, 8);
            page.RenderTransform = tt;
            page.Opacity = 0;
            var d = TimeSpan.FromMilliseconds(180);
            page.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, d) { EasingFunction = Ease });
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, d) { EasingFunction = Ease });
        }
    }

    /// <summary>Two-colour ring: LAN share clockwise from the top, Wi‑Fi for the rest.</summary>
    public sealed class Gauge : FrameworkElement
    {
        public static readonly DependencyProperty ShareProperty = DependencyProperty.Register(nameof(Share), typeof(double), typeof(Gauge),
            new PropertyMetadata(0.5, (d, e) => ((Gauge)d).OnShare((double)e.NewValue)));
        private static readonly DependencyProperty ShownProperty = DependencyProperty.Register("Shown", typeof(double), typeof(Gauge),
            new FrameworkPropertyMetadata(0.5, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(nameof(Thickness), typeof(double), typeof(Gauge),
            new FrameworkPropertyMetadata(18.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty LanBrushProperty = DependencyProperty.Register(nameof(LanBrush), typeof(Brush), typeof(Gauge),
            new FrameworkPropertyMetadata(Palette.Lan, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty WifiBrushProperty = DependencyProperty.Register(nameof(WifiBrush), typeof(Brush), typeof(Gauge),
            new FrameworkPropertyMetadata(Palette.Wifi, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(nameof(TrackBrush), typeof(Brush), typeof(Gauge),
            new FrameworkPropertyMetadata(Palette.F(Color.FromRgb(0x14, 0x1C, 0x27)), FrameworkPropertyMetadataOptions.AffectsRender));

        public double Share { get => (double)GetValue(ShareProperty); set => SetValue(ShareProperty, value); }
        public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }
        public Brush LanBrush { get => (Brush)GetValue(LanBrushProperty); set => SetValue(LanBrushProperty, value); }
        public Brush WifiBrush { get => (Brush)GetValue(WifiBrushProperty); set => SetValue(WifiBrushProperty, value); }
        public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }

        private void OnShare(double v) => Anim.To(this, ShownProperty, Math.Clamp(v, 0, 1), 400);

        protected override void OnRender(DrawingContext dc)
        {
            double size = Math.Min(ActualWidth, ActualHeight);
            if (size <= 0) return;
            double t = Thickness;
            double r = (size - t) / 2;
            var c = new Point(ActualWidth / 2, ActualHeight / 2);
            dc.DrawEllipse(null, new Pen(TrackBrush, t), c, r, r);
            double share = Math.Clamp((double)GetValue(ShownProperty), 0, 1);
            double gapDeg = 360 * (3.0 / (2 * Math.PI * r)) * 2; // ~6 px gap at each join
            if (share >= 0.995) { dc.DrawEllipse(null, new Pen(LanBrush, t), c, r, r); return; }
            if (share <= 0.005) { dc.DrawEllipse(null, new Pen(WifiBrush, t), c, r, r); return; }
            double lanDeg = 360 * share;
            Arc(dc, c, r, t, LanBrush, gapDeg / 2, lanDeg - gapDeg / 2);
            Arc(dc, c, r, t, WifiBrush, lanDeg + gapDeg / 2, 360 - gapDeg / 2);
        }

        private static void Arc(DrawingContext dc, Point c, double r, double t, Brush b, double fromDeg, double toDeg)
        {
            if (toDeg - fromDeg <= 0.5) return;
            Point P(double deg)
            {
                double rad = (deg - 90) * Math.PI / 180;
                return new Point(c.X + r * Math.Cos(rad), c.Y + r * Math.Sin(rad));
            }
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(P(fromDeg), false, false);
                ctx.ArcTo(P(toDeg), new Size(r, r), 0, toDeg - fromDeg > 180, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            dc.DrawGeometry(null, new Pen(b, t), g);
        }
    }

    /// <summary>Line chart of recent values with an optional light fill underneath.</summary>
    public sealed class Sparkline : FrameworkElement
    {
        public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(nameof(Values), typeof(object), typeof(Sparkline),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(Sparkline),
            new FrameworkPropertyMetadata(Palette.Lan, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty FilledProperty = DependencyProperty.Register(nameof(Filled), typeof(bool), typeof(Sparkline),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty MinScaleProperty = DependencyProperty.Register(nameof(MinScale), typeof(double), typeof(Sparkline),
            new FrameworkPropertyMetadata(0.5, FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>double[] of recent values (typed object so it can be bound inside templates).</summary>
        public object? Values { get => GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
        public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
        public bool Filled { get => (bool)GetValue(FilledProperty); set => SetValue(FilledProperty, value); }
        /// <summary>Smallest top of the scale, so tiny traffic doesn't look like a full chart.</summary>
        public double MinScale { get => (double)GetValue(MinScaleProperty); set => SetValue(MinScaleProperty, value); }

        protected override void OnRender(DrawingContext dc)
        {
            var v = Values as double[];
            double w = ActualWidth, h = ActualHeight;
            if (v == null || v.Length < 2 || w <= 0 || h <= 0) return;
            double max = MinScale;
            foreach (var x in v) if (x > max) max = x;
            double step = w / (v.Length - 1);
            double top = 3, bottom = h - 2;
            Point P(int i) => new(i * step, bottom - (bottom - top) * Math.Clamp(v[i] / max, 0, 1));

            var line = new StreamGeometry();
            using (var ctx = line.Open())
            {
                ctx.BeginFigure(P(0), false, false);
                for (int i = 1; i < v.Length; i++) ctx.LineTo(P(i), true, true);
            }
            line.Freeze();
            if (Filled)
            {
                var area = new StreamGeometry();
                using (var ctx = area.Open())
                {
                    ctx.BeginFigure(new Point(0, h), true, true);
                    for (int i = 0; i < v.Length; i++) ctx.LineTo(P(i), false, false);
                    ctx.LineTo(new Point(w, h), false, false);
                }
                area.Freeze();
                var fill = Stroke.CloneCurrentValue();
                fill.Opacity = 0.14;
                fill.Freeze();
                dc.DrawGeometry(fill, null, area);
            }
            var pen = new Pen(Stroke, Filled ? 2.5 : 2) { LineJoin = PenLineJoin.Round };
            pen.Freeze();
            dc.DrawGeometry(null, pen, line);
        }
    }

    /// <summary>Rounded progress bar (0..1) with an animated fill.</summary>
    public sealed class FillBar : FrameworkElement
    {
        public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(FillBar),
            new PropertyMetadata(0.0, (d, e) => Anim.To((FillBar)d, ShownProperty!, Math.Clamp((double)e.NewValue, 0, 1), 300)));
        private static readonly DependencyProperty ShownProperty = DependencyProperty.Register("Shown", typeof(double), typeof(FillBar),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty BarBrushProperty = DependencyProperty.Register(nameof(BarBrush), typeof(Brush), typeof(FillBar),
            new FrameworkPropertyMetadata(Palette.Lan, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(nameof(Track), typeof(Brush), typeof(FillBar),
            new FrameworkPropertyMetadata(Palette.F(Color.FromRgb(0x14, 0x1C, 0x27)), FrameworkPropertyMetadataOptions.AffectsRender));

        public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
        public Brush BarBrush { get => (Brush)GetValue(BarBrushProperty); set => SetValue(BarBrushProperty, value); }
        public Brush Track { get => (Brush)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight, r = Math.Min(h / 2, 4);
            if (w <= 0 || h <= 0) return;
            dc.DrawRoundedRectangle(Track, null, new Rect(0, 0, w, h), r, r);
            double f = (double)GetValue(ShownProperty);
            if (f <= 0) return;
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), r, r));
            dc.DrawRectangle(BarBrush, null, new Rect(0, 0, w * f, h));
            dc.Pop();
        }
    }

    /// <summary>LAN | Wi‑Fi two-colour bar with a small gap, animated.</summary>
    public sealed class SplitBar : FrameworkElement
    {
        public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(nameof(Fraction), typeof(double), typeof(SplitBar),
            new PropertyMetadata(0.5, (d, e) => Anim.To((SplitBar)d, ShownProperty!, Math.Clamp((double)e.NewValue, 0, 1), 300)));
        private static readonly DependencyProperty ShownProperty = DependencyProperty.Register("Shown", typeof(double), typeof(SplitBar),
            new FrameworkPropertyMetadata(0.5, FrameworkPropertyMetadataOptions.AffectsRender));

        public double Fraction { get => (double)GetValue(FractionProperty); set => SetValue(FractionProperty, value); }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight, r = h / 2, gap = 3;
            if (w <= 0 || h <= 0) return;
            double f = (double)GetValue(ShownProperty);
            double lw = f <= 0 ? 0 : f >= 1 ? w : Math.Max(h, (w - gap) * f);
            if (lw > 0) dc.DrawRoundedRectangle(Palette.Lan, null, new Rect(0, 0, lw, h), r, r);
            double rx = lw > 0 && lw < w ? lw + gap : lw >= w ? w : 0;
            if (rx < w) dc.DrawRoundedRectangle(Palette.Wifi, null, new Rect(rx, 0, Math.Max(0, w - rx), h), r, r);
        }
    }

    /// <summary>On/off switch whose thumb slides (180 ms).</summary>
    public sealed class Switch : ToggleButton
    {
        private TranslateTransform? _tt;
        private FrameworkElement? _thumb;

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            _thumb = GetTemplateChild("PART_Thumb") as FrameworkElement;
            if (_thumb != null)
            {
                _tt = new TranslateTransform();
                _thumb.RenderTransform = _tt;
                _tt.X = IsChecked == true ? Travel : 0;
            }
        }

        private double Travel
        {
            get
            {
                double t = ActualWidth - (_thumb?.ActualWidth ?? 22) - 6;
                return t > 0 ? t : 20;
            }
        }

        protected override void OnChecked(RoutedEventArgs e) { base.OnChecked(e); Slide(); }
        protected override void OnUnchecked(RoutedEventArgs e) { base.OnUnchecked(e); Slide(); }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            if (_tt != null) { _tt.BeginAnimation(TranslateTransform.XProperty, null); _tt.X = IsChecked == true ? Travel : 0; }
        }

        private void Slide()
        {
            if (_tt == null) return;
            Anim.To(_tt, TranslateTransform.XProperty, IsChecked == true ? Travel : 0, IsLoaded ? 180 : 0);
        }
    }

    /// <summary>
    /// Num.Value="{Binding X}" Num.Format="0.0" on a TextBlock: the number counts to each new value over ~300 ms.
    /// </summary>
    public static class Num
    {
        public static readonly DependencyProperty ValueProperty = DependencyProperty.RegisterAttached("Value", typeof(double), typeof(Num),
            new PropertyMetadata(double.NaN, OnValue));
        public static readonly DependencyProperty FormatProperty = DependencyProperty.RegisterAttached("Format", typeof(string), typeof(Num),
            new PropertyMetadata("0.0", (d, _) => Render(d)));
        private static readonly DependencyProperty ShownProperty = DependencyProperty.RegisterAttached("Shown", typeof(double), typeof(Num),
            new PropertyMetadata(0.0, (d, _) => Render(d)));

        public static double GetValue(DependencyObject d) => (double)d.GetValue(ValueProperty);
        public static void SetValue(DependencyObject d, double v) => d.SetValue(ValueProperty, v);
        public static string GetFormat(DependencyObject d) => (string)d.GetValue(FormatProperty);
        public static void SetFormat(DependencyObject d, string v) => d.SetValue(FormatProperty, v);

        private static void OnValue(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not TextBlock tb) return;
            double to = (double)e.NewValue;
            if (double.IsNaN(to)) return;
            bool firstTime = double.IsNaN((double)e.OldValue);
            // Same text either way (e.g. 0.01 → 0.03 shows "0.0" both times): no count-up animation.
            var fmt = GetFormat(d);
            bool sameText = !firstTime && ((double)d.GetValue(ShownProperty)).ToString(fmt, CultureInfo.CurrentCulture) == to.ToString(fmt, CultureInfo.CurrentCulture);
            Anim.To(tb, ShownProperty, to, firstTime || sameText || !tb.IsLoaded ? 0 : 300);
            if (firstTime || !Anim.Enabled) Render(d);
        }

        private static void Render(DependencyObject d)
        {
            if (d is TextBlock tb && !double.IsNaN((double)d.GetValue(ValueProperty)))
                tb.Text = ((double)d.GetValue(ShownProperty)).ToString(GetFormat(d), CultureInfo.CurrentCulture);
        }
    }
}
