using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace ScreenDict.UI.Popup
{
    /// <summary>Shared palette, fonts and paint helpers for the popup windows.</summary>
    internal static class PopupTheme
    {
        // Porcelain light palette. These are the single source for GDI+ paint and WpfTheme.
        public static readonly Color Background = Color.FromArgb(255, 255, 255); // Surface #FFFFFF
        public static readonly Color FooterBackground = Color.FromArgb(247, 248, 250); // SecondarySurface #F7F8FA
        public static readonly Color Border = Color.FromArgb(229, 231, 235); // #E5E7EB
        public static readonly Color Divider = Color.FromArgb(20, 0, 0, 0); // Hairline #14000000
        public static readonly Color TextPrimary = Color.FromArgb(29, 29, 31); // Text #1D1D1F
        public static readonly Color TextSecondary = Color.FromArgb(110, 110, 115); // #6E6E73
        public static readonly Color Hint = Color.FromArgb(142, 142, 147); // #8E8E93
        public static readonly Color Accent = Color.FromArgb(0, 122, 255); // #007AFF
        public static readonly Color AccentHover = Color.FromArgb(0, 102, 214); // Hover #0066D6
        public static readonly Color AccentPressed = Color.FromArgb(0, 85, 179); // Pressed #0055B3
        public static readonly Color AccentSoft = Color.FromArgb(234, 243, 255); // #EAF3FF
        public static readonly Color Star = Color.FromArgb(255, 159, 10); // #FF9F0A
        public static readonly Color Error = Color.FromArgb(255, 59, 48); // #FF3B30
        public static readonly Color ButtonBackground = Color.FromArgb(242, 244, 247); // Control #F2F4F7
        public static readonly Color ButtonHover = Color.FromArgb(233, 236, 241);
        public static readonly Color DisabledBackground = Color.FromArgb(245, 246, 249);

        private static readonly StringFormat Tight = CreateTightFormat();

        public static StringFormat LineFormat
        {
            get { return Tight; }
        }

        private static StringFormat CreateTightFormat()
        {
            var format = new StringFormat(StringFormat.GenericTypographic);
            format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            format.Trimming = StringTrimming.None;
            return format;
        }

        public static void Prepare(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        }

        public static GraphicsPath RoundedPath(Rectangle bounds, int radius)
        {
            var path = new GraphicsPath();
            if (radius <= 1 || bounds.Width <= 2 || bounds.Height <= 2)
            {
                path.AddRectangle(bounds);
                return path;
            }

            int d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
            var arc = new Rectangle(bounds.X, bounds.Y, d, d);
            path.AddArc(arc, 180, 90);
            arc.X = bounds.Right - d;
            path.AddArc(arc, 270, 90);
            arc.Y = bounds.Bottom - d;
            path.AddArc(arc, 0, 90);
            arc.X = bounds.X;
            path.AddArc(arc, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void FillRoundRect(Graphics g, Rectangle rect, int radius, Color color)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            using (GraphicsPath path = RoundedPath(rect, radius))
            using (var brush = new SolidBrush(color))
            {
                g.FillPath(brush, path);
            }
        }

        public static void DrawButton(Graphics g, Rectangle rect, string text, Font font,
            bool primary, bool disabled)
        {
            Color fill = disabled ? DisabledBackground : primary ? Accent : ButtonBackground;
            Color textColor = disabled ? Hint : primary ? Color.White : TextPrimary;
            FillRoundRect(g, rect, Math.Max(6, rect.Height / 4), fill);
            using (var format = new StringFormat())
            using (var brush = new SolidBrush(textColor))
            {
                format.Alignment = StringAlignment.Center;
                format.LineAlignment = StringAlignment.Center;
                g.DrawString(text, font, brush, rect, format);
            }
        }

        public static float Measure(Graphics g, string text, Font font)
        {
            if (string.IsNullOrEmpty(text)) return 0f;
            return g.MeasureString(text, font, PointF.Empty, Tight).Width;
        }

        public static string Ellipsize(Graphics g, string text, Font font, float maxWidth)
        {
            if (string.IsNullOrEmpty(text) || maxWidth <= 1f) return "";
            text = text.Replace("\r", " ").Replace("\n", " ").Trim();
            if (Measure(g, text, font) <= maxWidth) return text;

            const string ellipsis = "…";
            int lo = 0;
            int hi = text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                string candidate = text.Substring(0, mid).TrimEnd() + ellipsis;
                if (Measure(g, candidate, font) <= maxWidth) lo = mid;
                else hi = mid - 1;
            }
            return (lo <= 0 ? "" : text.Substring(0, lo).TrimEnd()) + ellipsis;
        }

        /// <summary>
        /// Word-aware wrapping. maxLines &gt; 0 caps the line count and finishes the last
        /// line with an ellipsis; maxLines &lt;= 0 wraps without limit.
        /// </summary>
        public static List<string> Wrap(Graphics g, string text, Font font, float maxWidth, int maxLines)
        {
            var lines = new List<string>();
            if (text == null || maxWidth <= 2f) return lines;

            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] paragraphs = text.Split('\n');
            foreach (string raw in paragraphs)
            {
                string para = raw.TrimEnd();
                if (para.Length == 0)
                {
                    if (maxLines <= 0 || lines.Count < maxLines) lines.Add("");
                    continue;
                }

                int start = 0;
                while (start < para.Length)
                {
                    if (maxLines > 0 && lines.Count >= maxLines) return lines;
                    while (start < para.Length && para[start] == ' ') start++;
                    if (start >= para.Length) break;

                    if (maxLines > 0 && lines.Count == maxLines - 1)
                    {
                        lines.Add(Ellipsize(g, para.Substring(start), font, maxWidth));
                        return lines;
                    }

                    int fit = FitChars(g, font, para, start, maxWidth);
                    int end = start + fit;
                    if (end < para.Length)
                    {
                        int lastSpace = para.LastIndexOf(' ', end - 1, end - start);
                        if (lastSpace > start && lastSpace - start >= (end - start) / 3) end = lastSpace;
                    }

                    string line = para.Substring(start, end - start).TrimEnd();
                    lines.Add(line.Length == 0 ? para.Substring(start, 1) : line);
                    start = Math.Max(end, start + 1);
                }
            }
            return lines;
        }

        private static int FitChars(Graphics g, Font font, string text, int start, float maxWidth)
        {
            int lo = 1;
            int hi = text.Length - start;
            int best = 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                float width = Measure(g, text.Substring(start, mid), font);
                if (width <= maxWidth)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return best;
        }

        /// <summary>Stroke width in device pixels, rounded so DPI-scaled icons keep an even weight.</summary>
        public static float StrokeFor(float size)
        {
            float stroke = size * 0.10f;
            return stroke < 1.25f ? 1f : (float)Math.Round(stroke);
        }

        private static RectangleF CenteredSquare(RectangleF box, float size)
        {
            return new RectangleF(box.X + (box.Width - size) / 2f, box.Y + (box.Height - size) / 2f, size, size);
        }

        public static void DrawStar(Graphics g, RectangleF box, Color color, bool filled)
        {
            float size = Math.Min(box.Width, box.Height);
            RectangleF square = CenteredSquare(box, size);
            float stroke = StrokeFor(size);
            float cx = square.X + size / 2f;
            float cy = square.Y + size / 2f;
            float outer = size / 2f - stroke / 2f;
            float inner = outer * 0.46f;
            var points = new PointF[10];
            for (int i = 0; i < 10; i++)
            {
                double angle = -Math.PI / 2 + i * Math.PI / 5;
                double radius = (i % 2 == 0) ? outer : inner;
                points[i] = new PointF(cx + (float)(Math.Cos(angle) * radius),
                    cy + (float)(Math.Sin(angle) * radius));
            }

            if (filled)
            {
                using (var brush = new SolidBrush(color)) g.FillPolygon(brush, points);
                return;
            }
            using (var pen = new Pen(color, stroke))
            {
                pen.LineJoin = LineJoin.Round;
                g.DrawPolygon(pen, points);
            }
        }

        public static void DrawSpeaker(Graphics g, RectangleF box, Color color)
        {
            float size = Math.Min(box.Width, box.Height);
            RectangleF square = CenteredSquare(box, size);
            float stroke = StrokeFor(size);
            float x = square.X;
            float y = square.Y;
            var cone = new[]
            {
                new PointF(x + size * 0.10f, y + size * 0.37f),
                new PointF(x + size * 0.31f, y + size * 0.37f),
                new PointF(x + size * 0.53f, y + size * 0.15f),
                new PointF(x + size * 0.53f, y + size * 0.85f),
                new PointF(x + size * 0.31f, y + size * 0.63f),
                new PointF(x + size * 0.10f, y + size * 0.63f)
            };
            using (var brush = new SolidBrush(color)) g.FillPolygon(brush, cone);
            using (var pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawArc(pen, x + size * 0.53f, y + size * 0.31f, size * 0.28f, size * 0.38f, -52f, 104f);
                g.DrawArc(pen, x + size * 0.51f, y + size * 0.13f, size * 0.52f, size * 0.74f, -52f, 104f);
            }
        }

        /// <summary>Chevron used by the expand/collapse button; <paramref name="left"/> points it left.</summary>
        public static void DrawArrow(Graphics g, RectangleF box, Color color, bool left)
        {
            float size = Math.Min(box.Width, box.Height);
            RectangleF square = CenteredSquare(box, size);
            float stroke = StrokeFor(size);
            float cx = square.X + size / 2f;
            float cy = square.Y + size / 2f;
            float half = size * 0.27f;
            float reach = size * 0.20f;
            using (var pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                float tip = left ? cx - reach : cx + reach;
                float tail = left ? cx + reach : cx - reach;
                g.DrawLine(pen, tail, cy - half, tip, cy);
                g.DrawLine(pen, tip, cy, tail, cy + half);
            }
        }

        /// <summary>Static arc used as the loading indicator; no animation keeps paint cheap.</summary>
        public static void DrawSpinner(Graphics g, RectangleF box, Color color)
        {
            float size = Math.Min(box.Width, box.Height);
            RectangleF square = CenteredSquare(box, size);
            float stroke = Math.Max(1.5f, (float)Math.Round(size * 0.17f));
            float inset = stroke / 2f;
            var arc = new RectangleF(square.X + inset, square.Y + inset, size - stroke, size - stroke);
            using (var pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawArc(pen, arc, -90f, 285f);
            }
        }
    }

    /// <summary>Font set rebuilt on DPI change; all sizes are in device pixels.</summary>
    internal sealed class PopupFonts : IDisposable
    {
        private const string UiFamily = "Microsoft YaHei UI";
        private const string LatinFamily = "Segoe UI";

        private float _scale = -1f;

        public Font Word, Phone, Body, BodySmall, Section, Button, Hint, Title, Big, Sentence, Badge;

        public PopupFonts(float scale)
        {
            Rebuild(scale);
        }

        public void Rebuild(float scale)
        {
            if (scale < 0.5f) scale = 1f;
            if (Math.Abs(scale - _scale) < 0.01f) return;
            DisposeFonts();
            _scale = scale;

            Word = new Font(LatinFamily, 17f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            Phone = new Font(LatinFamily, 11.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            Body = new Font(UiFamily, 12.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            BodySmall = new Font(UiFamily, 11.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            Section = new Font(UiFamily, 11f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            Button = new Font(UiFamily, 11.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            Hint = new Font(UiFamily, 10.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            Title = new Font(UiFamily, 15f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            Big = new Font(LatinFamily, 26f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            Sentence = new Font(UiFamily, 13f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            Badge = new Font(LatinFamily, 9.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        private void DisposeFonts()
        {
            Font[] all = { Word, Phone, Body, BodySmall, Section, Button, Hint, Title, Big, Sentence, Badge };
            foreach (Font font in all)
            {
                if (font != null) font.Dispose();
            }
            Word = Phone = Body = BodySmall = Section = Button = Hint = Title = Big = Sentence = Badge = null;
        }

        public void Dispose()
        {
            DisposeFonts();
            _scale = -1f;
        }
    }
}