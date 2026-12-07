using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ScreenDict.UI.Popup
{
    internal enum UiTone
    {
        Surface,
        SecondarySurface,
        Control,
        Hairline,
        Border,
        Text,
        SecondaryText,
        Hint,
        Accent,
        Hover,
        Pressed,
        AccentSoft,
        Error,
        Star
    }

    internal enum UiIcon
    {
        Star,
        Speaker,
        Chevron,
        Copy,
        Close
    }

    internal enum UiText
    {
        Heading,
        Body,
        Phonetic,
        Caption
    }

    /// <summary>
    /// Frozen WPF resources derived from the shared GDI palette (PopupTheme).
    /// Brushes and geometries are created once and frozen; per-control animation
    /// uses MutableBrush so a frozen brush is never animated.
    /// </summary>
    internal static class WpfTheme
    {
        private const string UiFontFamily = "Microsoft YaHei UI, Segoe UI";
        private const string LatinFontFamily = "Segoe UI, Microsoft YaHei UI";
        private static readonly FontFamily UiFont = new FontFamily(UiFontFamily);
        private static readonly FontFamily LatinFont = new FontFamily(LatinFontFamily);
        private static readonly SolidColorBrush[] ToneBrushes = CreateBrushes();
        private static readonly Geometry[] IconGeometries =
        {
            CreateStar(),
            CreateSpeaker(),
            CreateChevron(),
            CreateCopy(),
            CreateClose()
        };

        /// <summary>Shared palette color for a tone, in the GDI+ form the existing painters use.</summary>
        internal static System.Drawing.Color ColorOf(UiTone tone)
        {
            switch (tone)
            {
                case UiTone.Surface: return PopupTheme.Background;
                case UiTone.SecondarySurface: return PopupTheme.FooterBackground;
                case UiTone.Control: return PopupTheme.ButtonBackground;
                case UiTone.Hairline: return PopupTheme.Divider;
                case UiTone.Border: return PopupTheme.Border;
                case UiTone.Text: return PopupTheme.TextPrimary;
                case UiTone.SecondaryText: return PopupTheme.TextSecondary;
                case UiTone.Hint: return PopupTheme.Hint;
                case UiTone.Accent: return PopupTheme.Accent;
                case UiTone.Hover: return PopupTheme.AccentHover;
                case UiTone.Pressed: return PopupTheme.AccentPressed;
                case UiTone.AccentSoft: return PopupTheme.AccentSoft;
                case UiTone.Error: return PopupTheme.Error;
                case UiTone.Star: return PopupTheme.Star;
                default: return PopupTheme.TextPrimary;
            }
        }

        /// <summary>Frozen shared brush; safe to use in many elements, never animate it.</summary>
        internal static SolidColorBrush Brush(UiTone tone)
        {
            int index = (int)tone;
            if (index < 0 || index >= ToneBrushes.Length) index = (int)UiTone.Text;
            return ToneBrushes[index];
        }

        /// <summary>Palette color in WPF form.</summary>
        internal static Color WpfColor(UiTone tone)
        {
            System.Drawing.Color color = ColorOf(tone);
            return Color.FromArgb(color.A, color.R, color.G, color.B);
        }

        /// <summary>Private brush instance for a control that tints or fades its own fill.</summary>
        internal static SolidColorBrush MutableBrush(UiTone tone)
        {
            return new SolidColorBrush(WpfColor(tone));
        }

        internal static TextBlock Text(string value, UiText role, bool latin = false)
        {
            var block = new TextBlock();
            block.Text = value ?? string.Empty;
            block.FontFamily = latin ? LatinFont : UiFont;
            block.TextWrapping = TextWrapping.Wrap;
            block.TextTrimming = TextTrimming.None;
            TextOptions.SetTextFormattingMode(block, TextFormattingMode.Display);

            switch (role)
            {
                case UiText.Heading:
                    block.FontSize = 22d;
                    block.FontWeight = FontWeights.SemiBold;
                    break;
                case UiText.Body:
                    block.FontSize = 15d;
                    block.FontWeight = FontWeights.Normal;
                    break;
                case UiText.Phonetic:
                    block.FontSize = 14d;
                    block.FontWeight = FontWeights.Normal;
                    break;
                default:
                    block.FontSize = 12d;
                    block.FontWeight = FontWeights.Normal;
                    break;
            }
            return block;
        }

        /// <summary>
        /// Scaled vector icon. Star, Chevron, Copy and Close are stroked; Speaker is
        /// filled plus stroked waves. The star geometry is a closed figure, so setting
        /// Fill on the returned Path yields the filled (saved) variant.
        /// </summary>
        internal static Path Icon(UiIcon icon, UiTone tone, double sizeDip)
        {
            int index = (int)icon;
            if (index < 0 || index >= IconGeometries.Length) index = 0;

            double size = sizeDip;
            if (double.IsNaN(size) || size < 1d) size = 1d;
            if (size > 512d) size = 512d;

            // The design box is 24 units: scale the geometry itself into the requested box
            // instead of leaving 24-unit coordinates inside a size-sized box (that clipped
            // the glyph and let a RenderTransform shrink the clipped remains).
            SolidColorBrush brush = Brush(tone);
            var path = new Path();
            path.Data = IconGeometries[index];
            path.Width = size;
            path.Height = size;
            path.Stretch = Stretch.Uniform;
            path.HorizontalAlignment = HorizontalAlignment.Center;
            path.VerticalAlignment = VerticalAlignment.Center;
            path.StrokeLineJoin = PenLineJoin.Round;
            path.StrokeStartLineCap = PenLineCap.Round;
            path.StrokeEndLineCap = PenLineCap.Round;
            path.StrokeDashCap = PenLineCap.Round;
            path.Focusable = false;

            // Stretch does not scale the stroke, so the weight is set in DIP for the
            // rendered box: 1.0 DIP at 14, 1.25 at 15-17, 1.5 at 18 keeps every glyph crisp.
            double stroke = IconStroke(size);
            switch (icon)
            {
                case UiIcon.Speaker:
                    path.Fill = brush;
                    path.Stroke = brush;
                    path.StrokeThickness = stroke;
                    break;
                case UiIcon.Chevron:
                    path.Stroke = brush;
                    path.StrokeThickness = stroke + 0.25d;
                    break;
                case UiIcon.Copy:
                    path.Stroke = brush;
                    path.StrokeThickness = stroke;
                    break;
                case UiIcon.Close:
                    path.Stroke = brush;
                    path.StrokeThickness = stroke + 0.25d;
                    break;
                case UiIcon.Star:
                default:
                    path.Stroke = brush;
                    path.StrokeThickness = stroke;
                    break;
            }
            return path;
        }

        /// <summary>Stroke weight in DIP, quarter-step rounded so hairlines stay sharp.</summary>
        private static double IconStroke(double size)
        {
            double stroke = Math.Round(size * 0.08d * 4d) / 4d;
            if (stroke < 1d) stroke = 1d;
            if (stroke > 2.5d) stroke = 2.5d;
            return stroke;
        }

        private static SolidColorBrush[] CreateBrushes()
        {
            var brushes = new SolidColorBrush[Enum.GetValues(typeof(UiTone)).Length];
            for (int i = 0; i < brushes.Length; i++)
            {
                var brush = new SolidColorBrush(WpfColor((UiTone)i));
                brush.Freeze();
                brushes[i] = brush;
            }
            return brushes;
        }

        private static Point StarPoint(double cx, double cy, double radius, double degrees)
        {
            double angle = degrees * Math.PI / 180d;
            return new Point(cx + Math.Cos(angle) * radius, cy + Math.Sin(angle) * radius);
        }

        private static Geometry CreateStar()
        {
            var geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                const double cx = 12d;
                const double cy = 12.3d;
                const double outer = 9.3d;
                const double inner = 4.1d;
                context.BeginFigure(StarPoint(cx, cy, outer, -90d), true, true);
                for (int i = 1; i < 10; i++)
                {
                    context.LineTo(StarPoint(cx, cy, i % 2 == 0 ? outer : inner, -90d + i * 36d), true, false);
                }
            }
            geometry.Freeze();
            return geometry;
        }

        private static Geometry CreateSpeaker()
        {
            var geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                context.BeginFigure(new Point(7.2d, 9.4d), true, true);
                context.LineTo(new Point(10.6d, 9.4d), true, false);
                context.LineTo(new Point(15.2d, 5.2d), true, false);
                context.LineTo(new Point(15.2d, 18.8d), true, false);
                context.LineTo(new Point(10.6d, 14.6d), true, false);
                context.LineTo(new Point(7.2d, 14.6d), true, false);
                AddWave(context, 15.0d, 12d, 3.6d);
                AddWave(context, 14.6d, 12d, 6.9d);
            }
            geometry.Freeze();
            return geometry;
        }

        private static void AddWave(StreamGeometryContext context, double cx, double cy, double radius)
        {
            const double spread = 50d * Math.PI / 180d;
            var start = new Point(cx + radius * Math.Cos(spread), cy - radius * Math.Sin(spread));
            var end = new Point(cx + radius * Math.Cos(spread), cy + radius * Math.Sin(spread));
            context.BeginFigure(start, false, false);
            context.ArcTo(end, new Size(radius, radius), 0d, false, SweepDirection.Clockwise, true, false);
        }

        private static Geometry CreateChevron()
        {
            var geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                context.BeginFigure(new Point(6.5d, 9.5d), false, false);
                context.LineTo(new Point(12d, 15.5d), true, false);
                context.LineTo(new Point(17.5d, 9.5d), true, false);
            }
            geometry.Freeze();
            return geometry;
        }

        private static Geometry CreateCopy()
        {
            var back = new StreamGeometry();
            using (StreamGeometryContext context = back.Open())
            {
                context.BeginFigure(new Point(5d, 16.5d), false, false);
                context.LineTo(new Point(5d, 5d), true, false);
                context.LineTo(new Point(16.5d, 5d), true, false);
            }
            back.Freeze();

            var group = new GeometryGroup();
            group.Children.Add(back);
            group.Children.Add(new RectangleGeometry(new Rect(8.5d, 8.5d, 12.5d, 12.5d), 2.4d, 2.4d));
            group.Freeze();
            return group;
        }

        private static Geometry CreateClose()
        {
            var geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                context.BeginFigure(new Point(6.4d, 6.4d), false, false);
                context.LineTo(new Point(17.6d, 17.6d), true, false);
                context.BeginFigure(new Point(17.6d, 6.4d), false, false);
                context.LineTo(new Point(6.4d, 17.6d), true, false);
            }
            geometry.Freeze();
            return geometry;
        }
    }
}