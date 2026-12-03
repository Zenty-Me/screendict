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
        public static readonly Color Background = Color.FromArgb(253, 253, 254);
        public static readonly Color FooterBackground = Color.FromArgb(247, 248, 250);
        public static readonly Color Border = Color.FromArgb(226, 229, 234);
        public static readonly Color Divider = Color.FromArgb(236, 238, 242);
        public static readonly Color TextPrimary = Color.FromArgb(27, 31, 36);
        public static readonly Color TextSecondary = Color.FromArgb(104, 112, 122);
        public static readonly Color Hint = Color.FromArgb(152, 159, 168);
        public static readonly Color Accent = Color.FromArgb(47, 111, 235);
        public static readonly Color Star = Color.FromArgb(240, 168, 40);
        public static readonly Color Error = Color.FromArgb(214, 69, 69);
        public static readonly Color ButtonBackground = Color.FromArgb(239, 242, 246);
        public static readonly Color ButtonHover = Color.FromArgb(229, 234, 240);
        public static readonly Color DisabledBackground = Color.FromArgb(235, 237, 240);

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

        public static void DrawStar(Graphics g, RectangleF box, Color color, bool filled)
        {
            float cx = box.X + box.Width / 2f;
            float cy = box.Y + box.Height / 2f;
            float outer = Math.Min(box.Width, box.Height) / 2f;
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
            }
            else
            {
                using (var pen = new Pen(color, Math.Max(1f, outer * 0.16f)))
                {
                    pen.LineJoin = LineJoin.Round;
                    g.DrawPolygon(pen, points);
                }
            }
        }

        public static void DrawSpeaker(Graphics g, RectangleF box, Color color)
        {
            float w = box.Width;
            float h = box.Height;
            var cone = new[]
            {
                new PointF(box.X + w * 0.10f, box.Y + h * 0.38f),
                new PointF(box.X + w * 0.32f, box.Y + h * 0.38f),
                new PointF(box.X + w * 0.54f, box.Y + h * 0.16f),
                new PointF(box.X + w * 0.54f, box.Y + h * 0.84f),
                new PointF(box.X + w * 0.32f, box.Y + h * 0.62f),
                new PointF(box.X + w * 0.10f, box.Y + h * 0.62f)
            };
            using (var brush = new SolidBrush(color)) g.FillPolygon(brush, cone);
            using (var pen = new Pen(color, Math.Max(1f, h * 0.09f)))
            {
                g.DrawArc(pen, box.X + w * 0.54f, box.Y + h * 0.30f, w * 0.30f, h * 0.40f, -55f, 110f);
                g.DrawArc(pen, box.X + w * 0.50f, box.Y + h * 0.12f, w * 0.56f, h * 0.76f, -55f, 110f);
            }
        }

        public static void DrawArrow(Graphics g, RectangleF box, Color color, bool left)
        {
            float midY = box.Y + box.Height / 2f;
            float x1 = box.X + box.Width * 0.15f;
            float x2 = box.X + box.Width * 0.85f;
            float head = box.Height * 0.30f;
            using (var pen = new Pen(color, Math.Max(1f, box.Height * 0.10f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                g.DrawLine(pen, x1, midY, x2, midY);
                if (left)
                {
                    g.DrawLine(pen, x2, midY, x2 - head, midY - head);
                    g.DrawLine(pen, x2, midY, x2 - head, midY + head);
                }
                else
                {
                    g.DrawLine(pen, x1, midY, x1 + head, midY - head);
                    g.DrawLine(pen, x1, midY, x1 + head, midY + head);
                }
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