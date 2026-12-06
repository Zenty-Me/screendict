using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace ScreenDict.UI.Popup
{
    /// <summary>Shared palette and GDI+ text helpers for the popup windows.</summary>
    internal static class PopupTheme
    {
        // Porcelain light palette. These are the single source for WpfTheme.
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
    }
}