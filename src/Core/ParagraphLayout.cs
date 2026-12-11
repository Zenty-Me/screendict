using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenDict.Core
{
    /// <summary>
    /// Groups OCR lines into reading-order paragraph blocks using their physical boxes.
    /// Pure geometry and text rules: no OCR, network or UI dependency.
    /// </summary>
    public static class ParagraphLayout
    {
        private const double MinOverlapFraction = 0.5;
        private const double MinHeightRatio = 0.6;
        private const double MaxHeightRatio = 1.7;
        private const double MinGapFactor = -0.25;
        private const double MaxGapFactor = 1.0;
        private const double MinSameRowVerticalOverlap = 0.5;
        private const double MinSameRowHeightRatio = 0.45;
        private const double MaxSameRowHeightRatio = 2.2;
        private const double MinHorizontalGapFactor = -0.5;
        private const double MaxHorizontalGapFactor = 2.5;

        public static OcrTextRegion[] Group(OcrLayout layout, Size cropSize)
        {
            return Group(layout, cropSize, null);
        }

        public static OcrTextRegion[] Group(OcrLayout layout, Size cropSize, Bitmap crop)
        {
            if (layout == null || string.IsNullOrWhiteSpace(layout.Text))
                return new OcrTextRegion[0];

            List<OcrTextRegion> lines = CollectValidLines(layout, cropSize);
            if (lines == null || lines.Count == 0)
            {
                if (cropSize.Width <= 0 || cropSize.Height <= 0)
                    return new OcrTextRegion[0];
                return new[]
                {
                    new OcrTextRegion(TextRules.CleanOcrText(layout.Text),
                        new Rectangle(0, 0, cropSize.Width, cropSize.Height))
                };
            }

            lines = MergeSameRowLines(lines, cropSize);
            bool[] visualMarkers = DetectVisualMarkers(lines, crop);

            List<List<OcrTextRegion>> blocks = new List<List<OcrTextRegion>>();
            List<Rectangle> blockBounds = new List<Rectangle>();
            for (int i = 0; i < lines.Count; i++)
            {
                OcrTextRegion line = lines[i];
                int best = FindBestBlock(blocks, blockBounds, lines, visualMarkers, i);
                if (best < 0)
                {
                    List<OcrTextRegion> block = new List<OcrTextRegion>();
                    block.Add(line);
                    blocks.Add(block);
                    blockBounds.Add(line.Bounds);
                }
                else
                {
                    blocks[best].Add(line);
                    blockBounds[best] = Rectangle.Union(blockBounds[best], line.Bounds);
                }
            }

            List<OcrTextRegion> result = new List<OcrTextRegion>(blocks.Count);
            for (int i = 0; i < blocks.Count; i++)
            {
                result.Add(BuildRegion(blocks[i], cropSize));
            }

            result.Sort(CompareRegionReadingOrder);
            return result.ToArray();
        }

        /// <summary>
        /// Lines that can be grouped, or null when any non-empty line falls outside the crop:
        /// dropping such a line would silently lose its text, so the caller keeps the whole crop.
        /// </summary>
        private static List<OcrTextRegion> CollectValidLines(OcrLayout layout, Size cropSize)
        {
            List<OcrTextRegion> lines = new List<OcrTextRegion>();
            OcrTextRegion[] source = layout.Lines;
            if (source == null) return lines;

            Rectangle crop = new Rectangle(0, 0, cropSize.Width, cropSize.Height);
            for (int i = 0; i < source.Length; i++)
            {
                OcrTextRegion line = source[i];
                if (line == null) continue;
                if (string.IsNullOrWhiteSpace(line.Text)) continue;
                Rectangle overlap = Rectangle.Intersect(crop, line.Bounds);
                if (overlap.Width <= 0 || overlap.Height <= 0) return null;
                lines.Add(line);
            }

            lines.Sort(CompareRegionReadingOrder);
            return lines;
        }

        /// <summary>
        /// Rejoins OCR fragments that belong to the same visual row (for example inline code or
        /// color spans split by WinRT OCR) before vertical paragraph grouping runs.
        /// </summary>
        private static List<OcrTextRegion> MergeSameRowLines(List<OcrTextRegion> lines, Size cropSize)
        {
            if (lines.Count <= 1) return lines;

            List<OcrTextRegion> byLeft = new List<OcrTextRegion>(lines);
            byLeft.Sort(CompareRegionLeftToRight);

            List<List<OcrTextRegion>> chains = new List<List<OcrTextRegion>>();
            for (int i = 0; i < byLeft.Count; i++)
            {
                OcrTextRegion segment = byLeft[i];
                int best = -1;
                double bestGap = 0;
                double bestOverlapY = 0;

                for (int c = 0; c < chains.Count; c++)
                {
                    List<OcrTextRegion> chain = chains[c];
                    OcrTextRegion prev = chain[chain.Count - 1];

                    double gapX;
                    double overlapY;
                    if (!CanMergeHorizontally(prev, segment, out gapX, out overlapY)) continue;

                    if (best < 0 ||
                        gapX < bestGap - 1e-9 ||
                        (Math.Abs(gapX - bestGap) <= 1e-9 && overlapY > bestOverlapY))
                    {
                        best = c;
                        bestGap = gapX;
                        bestOverlapY = overlapY;
                    }
                }

                if (best < 0)
                {
                    List<OcrTextRegion> chain = new List<OcrTextRegion>();
                    chain.Add(segment);
                    chains.Add(chain);
                }
                else
                {
                    chains[best].Add(segment);
                }
            }

            List<OcrTextRegion> merged = new List<OcrTextRegion>(chains.Count);
            for (int i = 0; i < chains.Count; i++)
            {
                List<OcrTextRegion> chain = chains[i];
                if (chain.Count == 1)
                {
                    merged.Add(chain[0]);
                    continue;
                }

                StringBuilder text = new StringBuilder();
                Rectangle bounds = Rectangle.Empty;
                for (int k = 0; k < chain.Count; k++)
                {
                    if (text.Length > 0) text.Append(' ');
                    text.Append(chain[k].Text.Trim());
                    bounds = k == 0 ? chain[k].Bounds : Rectangle.Union(bounds, chain[k].Bounds);
                }
                Rectangle clamped = ClampBounds(bounds, cropSize);
                merged.Add(new OcrTextRegion(text.ToString(), clamped, clamped.Height));
            }

            merged.Sort(CompareRegionReadingOrder);
            return merged;
        }

        private static bool CanMergeHorizontally(OcrTextRegion left, OcrTextRegion right, out double gapX, out double overlapY)
        {
            gapX = 0;
            overlapY = 0;

            Rectangle a = left.Bounds;
            Rectangle b = right.Bounds;

            int overlapPixels = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
            if (overlapPixels <= 0) return false;

            int shorterHeight = Math.Min(a.Height, b.Height);
            if (shorterHeight <= 0) return false;
            overlapY = (double)overlapPixels / shorterHeight;
            if (overlapY < MinSameRowVerticalOverlap) return false;

            double heightRatio = (double)b.Height / a.Height;
            if (heightRatio < MinSameRowHeightRatio || heightRatio > MaxSameRowHeightRatio) return false;

            double maxHeight = Math.Max(a.Height, b.Height);
            gapX = b.Left - a.Right;
            return gapX >= MinHorizontalGapFactor * maxHeight && gapX <= MaxHorizontalGapFactor * maxHeight;
        }

        /// <summary>
        /// Scans the narrow left margin of each OCR line on the captured bitmap for compact,
        /// high-contrast visual list markers (such as graphical bullets or checkboxes) that
        /// WinRT OCR drops from its text output. Continuous vertical borders are ignored.
        /// </summary>
        private static bool[] DetectVisualMarkers(List<OcrTextRegion> lines, Bitmap crop)
        {
            bool[] markers = new bool[lines.Count];
            if (crop == null || crop.Width <= 0 || crop.Height <= 0 || lines.Count <= 1)
                return markers;

            int width = crop.Width;
            int height = crop.Height;
            int rowBytes = width * 4;
            byte[] pixels = new byte[rowBytes * height];
            BitmapData data = null;
            try
            {
                data = crop.LockBits(new Rectangle(0, 0, width, height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                int stride = data.Stride;
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), pixels, y * rowBytes, rowBytes);
                }
            }
            catch (Exception)
            {
                return markers;
            }
            finally
            {
                if (data != null) crop.UnlockBits(data);
            }

            for (int i = 0; i < lines.Count; i++)
            {
                if (StartsWithListMarker(lines[i].Text)) continue;
                markers[i] = HasLeftMarginMarker(lines, i, pixels, width, height);
            }
            return markers;
        }

        private static bool HasLeftMarginMarker(List<OcrTextRegion> lines, int index, byte[] pixels, int width, int height)
        {
            Rectangle r = lines[index].Bounds;
            int h = r.Height;
            if (h < 6 || r.Left < 4) return false;

            int maxSearchW = Math.Max(14, (int)Math.Ceiling(h * 2.2));
            int minGap = Math.Max(2, h / 10);
            int leftLimit = Math.Max(0, r.Left - maxSearchW);
            int rightLimit = Math.Min(width - 1, r.Left - minGap);

            for (int j = 0; j < lines.Count; j++)
            {
                if (j == index) continue;
                Rectangle other = lines[j].Bounds;
                if (other.Bottom <= r.Top || other.Top >= r.Bottom) continue;
                if (other.Right <= r.Left && other.Right + 2 > leftLimit)
                    leftLimit = other.Right + 2;
            }

            int top = Math.Max(0, r.Top);
            int bottom = Math.Min(height, r.Bottom);
            if (rightLimit - leftLimit < 3 || bottom - top < 4) return false;

            byte bgB, bgG, bgR;
            SampleStripBackground(pixels, width, height, leftLimit, rightLimit, top, bottom, out bgB, out bgG, out bgR);

            int inkCount = 0;
            int minX = width, maxX = -1, minY = height, maxY = -1;
            for (int y = top; y < bottom; y++)
            {
                int rowOffset = y * width * 4;
                for (int x = leftLimit; x < rightLimit; x++)
                {
                    int p = rowOffset + x * 4;
                    if (!IsInk(pixels[p], pixels[p + 1], pixels[p + 2], bgB, bgG, bgR)) continue;
                    inkCount++;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }

            if (inkCount < 4) return false;
            int inkW = maxX - minX + 1;
            int inkH = maxY - minY + 1;
            if (inkW < 2 || inkH < 2) return false;
            if (inkW > Math.Max(24.0, h * 1.4)) return false;
            if (inkH > h * 0.92) return false;

            // Reject overhang connected directly to the text box.
            if (maxX >= rightLimit - 1 && HasInkInColumn(pixels, width, rightLimit, minY, maxY, bgB, bgG, bgR))
                return false;

            // Reject continuous vertical borders that extend past both edges of the line.
            if (minY <= top + 1 && maxY >= bottom - 2 &&
                HasInkInRow(pixels, width, height, minX, maxX, top - 2, bgB, bgG, bgR) &&
                HasInkInRow(pixels, width, height, minX, maxX, bottom + 1, bgB, bgG, bgR))
                return false;

            return true;
        }

        private static void SampleStripBackground(byte[] pixels, int width, int height,
            int left, int right, int top, int bottom, out byte bgB, out byte bgG, out byte bgR)
        {
            List<byte> bs = new List<byte>();
            List<byte> gs = new List<byte>();
            List<byte> rs = new List<byte>();
            int rowTop = top > 0 ? top - 1 : top;
            int rowBottom = bottom < height ? bottom : bottom - 1;
            int colRight = right < width ? right : width - 1;

            for (int x = left; x < right; x++)
            {
                int p1 = (rowTop * width + x) * 4;
                bs.Add(pixels[p1]); gs.Add(pixels[p1 + 1]); rs.Add(pixels[p1 + 2]);
                int p2 = (rowBottom * width + x) * 4;
                bs.Add(pixels[p2]); gs.Add(pixels[p2 + 1]); rs.Add(pixels[p2 + 2]);
            }
            for (int y = top; y < bottom; y++)
            {
                int p = (y * width + colRight) * 4;
                bs.Add(pixels[p]); gs.Add(pixels[p + 1]); rs.Add(pixels[p + 2]);
            }

            bs.Sort(); gs.Sort(); rs.Sort();
            int mid = bs.Count / 2;
            bgB = bs[mid];
            bgG = gs[mid];
            bgR = rs[mid];
        }

        private static bool IsInk(byte b, byte g, byte r, byte bgB, byte bgG, byte bgR)
        {
            int db = b - bgB;
            int dg = g - bgG;
            int dr = r - bgR;
            return db * db + dg * dg + dr * dr > 2500;
        }

        private static bool HasInkInColumn(byte[] pixels, int width, int x, int minY, int maxY, byte bgB, byte bgG, byte bgR)
        {
            if (x < 0 || x >= width) return false;
            for (int y = minY; y <= maxY; y++)
            {
                int p = (y * width + x) * 4;
                if (IsInk(pixels[p], pixels[p + 1], pixels[p + 2], bgB, bgG, bgR)) return true;
            }
            return false;
        }

        private static bool HasInkInRow(byte[] pixels, int width, int height, int minX, int maxX, int y, byte bgB, byte bgG, byte bgR)
        {
            if (y < 0 || y >= height) return false;
            int rowOffset = y * width * 4;
            for (int x = minX; x <= maxX; x++)
            {
                int p = rowOffset + x * 4;
                if (IsInk(pixels[p], pixels[p + 1], pixels[p + 2], bgB, bgG, bgR)) return true;
            }
            return false;
        }

        /// <summary>
        /// Picks the closest preceding block whose last line reads as the same column
        /// directly above without swallowing any unrelated peer block; returns -1 otherwise.
        /// </summary>
        private static int FindBestBlock(List<List<OcrTextRegion>> blocks, List<Rectangle> blockBounds,
            List<OcrTextRegion> lines, bool[] visualMarkers, int lineIndex)
        {
            OcrTextRegion line = lines[lineIndex];
            if (visualMarkers[lineIndex]) return -1;

            int best = -1;
            double bestGap = 0;
            double bestOverlap = 0;

            for (int i = 0; i < blocks.Count; i++)
            {
                List<OcrTextRegion> block = blocks[i];
                OcrTextRegion previous = block[block.Count - 1];

                double gap;
                double overlap;
                if (!CanJoin(previous, line, lines, out gap, out overlap)) continue;

                Rectangle candidateBounds = Rectangle.Union(blockBounds[i], line.Bounds);
                if (SwallowsPeer(candidateBounds, i, blockBounds, lines, lineIndex)) continue;

                if (best < 0 ||
                    gap < bestGap - 1e-9 ||
                    (Math.Abs(gap - bestGap) <= 1e-9 && overlap > bestOverlap))
                {
                    best = i;
                    bestGap = gap;
                    bestOverlap = overlap;
                }
            }

            return best;
        }

        private static bool SwallowsPeer(Rectangle candidateBounds, int selfIndex, List<Rectangle> blockBounds,
            List<OcrTextRegion> lines, int lineIndex)
        {
            for (int j = 0; j < blockBounds.Count; j++)
            {
                if (j == selfIndex) continue;
                if (OverlapsSubstantially(candidateBounds, blockBounds[j])) return true;
            }

            for (int k = lineIndex + 1; k < lines.Count; k++)
            {
                if (lines[k].Bounds.Top >= candidateBounds.Bottom) break;
                if (OverlapsSubstantially(candidateBounds, lines[k].Bounds)) return true;
            }

            return false;
        }

        private static bool OverlapsSubstantially(Rectangle a, Rectangle b)
        {
            Rectangle inter = Rectangle.Intersect(a, b);
            if (inter.Width <= 0 || inter.Height <= 0) return false;
            int minH = Math.Min(a.Height, b.Height);
            return inter.Height > minH * 0.25;
        }

        private static bool CanJoin(OcrTextRegion previous, OcrTextRegion current, List<OcrTextRegion> lines, out double gap, out double overlap)
        {
            gap = 0;
            overlap = 0;

            if (StartsWithListMarker(current.Text) || EndsWithHeadingColon(previous.Text))
                return false;

            Rectangle prev = previous.Bounds;
            Rectangle cur = current.Bounds;

            int overlapPixels = Math.Min(prev.Right, cur.Right) - Math.Max(prev.Left, cur.Left);
            if (overlapPixels <= 0) return false;

            int shorterWidth = Math.Min(prev.Width, cur.Width);
            overlap = (double)overlapPixels / shorterWidth;
            if (overlap < MinOverlapFraction) return false;

            double heightRatio = (double)cur.Height / prev.Height;
            if (heightRatio < MinHeightRatio || heightRatio > MaxHeightRatio) return false;
            if (Math.Abs(prev.Height - cur.Height) >= 6 && (heightRatio <= 0.74 || heightRatio >= 1.35))
                return false;

            double maxHeight = Math.Max(cur.Height, prev.Height);
            gap = cur.Top - prev.Bottom;
            if (gap < MinGapFactor * maxHeight || gap > MaxGapFactor * maxHeight) return false;

            double prevCenterY = prev.Top + prev.Height / 2.0;
            double curCenterY = cur.Top + cur.Height / 2.0;
            if (curCenterY <= prevCenterY) return false;

            if (IsShortSentenceEnd(previous, current, lines, maxHeight))
                return false;

            return true;
        }

        /// <summary>
        /// Splits paragraphs when a line ends with sentence-ending punctuation well before
        /// the column's right edge, leaving enough space that the next line's first token would
        /// have fit if it were a soft wrap.
        /// </summary>
        private static bool IsShortSentenceEnd(OcrTextRegion previous, OcrTextRegion current, List<OcrTextRegion> lines, double maxHeight)
        {
            if (!EndsWithSentencePunctuation(previous.Text)) return false;

            int colRight = EstimateColumnRight(lines, previous, current);
            int trailingSpace = colRight - previous.Bounds.Right;
            if (trailingSpace <= 0) return false;

            double minMargin = Math.Max(EstimateFirstTokenWidth(current), maxHeight * 1.5);
            return trailingSpace >= minMargin;
        }

        private static bool EndsWithSentencePunctuation(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            int i = text.Length - 1;
            while (i >= 0 && char.IsWhiteSpace(text[i])) i--;
            while (i >= 0 && IsClosingQuoteOrBracket(text[i])) i--;
            if (i < 0) return false;
            char c = text[i];
            return c == '.' || c == '!' || c == '?' || c == '。' || c == '！' || c == '？';
        }

        private static bool IsClosingQuoteOrBracket(char c)
        {
            return c == '"' || c == '\'' || c == '”' || c == '’' ||
                   c == ')' || c == ']' || c == '）' || c == '」' || c == '》';
        }

        private static int EstimateColumnRight(List<OcrTextRegion> lines, OcrTextRegion previous, OcrTextRegion current)
        {
            int colLeft = Math.Min(previous.Bounds.Left, current.Bounds.Left);
            int maxH = Math.Max(previous.Bounds.Height, current.Bounds.Height);
            int leftTolerance = Math.Max(20, maxH * 2);
            int colRight = Math.Max(previous.Bounds.Right, current.Bounds.Right);

            for (int i = 0; i < lines.Count; i++)
            {
                Rectangle b = lines[i].Bounds;
                if (Math.Abs(b.Left - colLeft) <= leftTolerance && b.Right > colRight)
                    colRight = b.Right;
            }
            return colRight;
        }

        private static double EstimateFirstTokenWidth(OcrTextRegion line)
        {
            string s = (line.Text ?? "").TrimStart();
            if (s.Length == 0) return 0;

            double avgCharWidth = line.Bounds.Width / (double)Math.Max(1, s.Length);
            if (s[0] > 0x7F)
                return Math.Max(line.Bounds.Height * 1.5, avgCharWidth * 2.0);

            int len = 0;
            while (len < s.Length && !char.IsWhiteSpace(s[len])) len++;
            return (len + 1) * avgCharWidth * 1.25;
        }

        private static bool StartsWithListMarker(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string s = text.TrimStart();
            if (s.Length == 0) return false;

            char first = s[0];
            if (IsBulletSymbol(first)) return true;

            if ((first == '-' || first == '*' || first == '+' || first == '–' || first == '—') &&
                s.Length >= 2 && char.IsWhiteSpace(s[1]))
                return true;

            // Checkbox markers: [ ] / [x] / [X]
            if (first == '[' && s.Length >= 4 && s[2] == ']' &&
                (s[1] == ' ' || s[1] == 'x' || s[1] == 'X') && char.IsWhiteSpace(s[3]))
                return true;

            // Bracketed numeric markers: (1), [1], （1）
            if (first == '(' || first == '[' || first == '（')
            {
                char close = first == '(' ? ')' : (first == '[' ? ']' : '）');
                int i = 1;
                while (i < s.Length && i <= 3 && s[i] >= '0' && s[i] <= '9') i++;
                if (i > 1 && i < s.Length && s[i] == close) return true;
            }

            // Numbered list markers: 1. / 1) / 1、 / 1） (avoid decimals like 3.14)
            if (first >= '0' && first <= '9')
            {
                int i = 0;
                while (i < s.Length && i < 3 && s[i] >= '0' && s[i] <= '9') i++;
                if (i < s.Length)
                {
                    char sep = s[i];
                    if (sep == '、' || sep == '）') return true;
                    if ((sep == '.' || sep == ')') && i + 1 < s.Length &&
                        (char.IsWhiteSpace(s[i + 1]) || s[i + 1] > 0x7F))
                        return true;
                }
            }

            return false;
        }

        private static bool IsBulletSymbol(char c)
        {
            if (c >= '①' && c <= '⑳') return true; // ①-⑳
            switch (c)
            {
                case '•': // •
                case '·': // ·
                case '▪': // ▪
                case '▫': // ▫
                case '◦': // ◦
                case '●': // ●
                case '○': // ○
                case '‣': // ‣
                case '⁃': // ⁃
                case '■': // ■
                case '□': // □
                case '▸': // ▸
                case '▹': // ▹
                case '►': // ►
                case '➢': // ➢
                case '➤': // ➤
                case '✓': // ✓
                case '✔': // ✔
                case '✕': // ✕
                case '✗': // ✗
                case '▍': // ▍
                case '▎': // ▎
                case '▏': // ▏
                    return true;
                default:
                    return false;
            }
        }

        private static bool EndsWithHeadingColon(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string s = text.Trim();
            if (s.Length == 0 || s.Length > 80) return false;
            char last = s[s.Length - 1];
            return last == ':' || last == '：';
        }

        private static OcrTextRegion BuildRegion(List<OcrTextRegion> members, Size cropSize)
        {
            StringBuilder text = new StringBuilder();
            Rectangle bounds = Rectangle.Empty;
            bool hasBounds = false;
            int[] heights = new int[members.Count];

            for (int i = 0; i < members.Count; i++)
            {
                if (text.Length > 0) text.Append('\n');
                text.Append(members[i].Text);
                bounds = hasBounds ? Rectangle.Union(bounds, members[i].Bounds) : members[i].Bounds;
                heights[i] = members[i].LineHeight > 0 ? members[i].LineHeight : members[i].Bounds.Height;
                hasBounds = true;
            }

            Array.Sort(heights);
            int lineHeight = heights.Length > 0 ? heights[heights.Length / 2] : 0;
            return new OcrTextRegion(TextRules.CleanOcrText(text.ToString()), ClampBounds(bounds, cropSize), lineHeight);
        }

        private static Rectangle ClampBounds(Rectangle bounds, Size cropSize)
        {
            if (cropSize.Width <= 0 || cropSize.Height <= 0) return bounds;

            int left = Math.Max(0, Math.Min(bounds.Left, cropSize.Width));
            int top = Math.Max(0, Math.Min(bounds.Top, cropSize.Height));
            int right = Math.Max(0, Math.Min(bounds.Right, cropSize.Width));
            int bottom = Math.Max(0, Math.Min(bounds.Bottom, cropSize.Height));
            if (right <= left || bottom <= top) return Rectangle.Empty;
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private static int CompareRegionLeftToRight(OcrTextRegion left, OcrTextRegion right)
        {
            int cmp = left.Bounds.Left.CompareTo(right.Bounds.Left);
            if (cmp != 0) return cmp;
            cmp = left.Bounds.Top.CompareTo(right.Bounds.Top);
            if (cmp != 0) return cmp;
            cmp = left.Bounds.Right.CompareTo(right.Bounds.Right);
            if (cmp != 0) return cmp;
            cmp = left.Bounds.Bottom.CompareTo(right.Bounds.Bottom);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(left.Text, right.Text);
        }

        private static int CompareRegionReadingOrder(OcrTextRegion left, OcrTextRegion right)
        {
            int cmp = left.Bounds.Top.CompareTo(right.Bounds.Top);
            if (cmp != 0) return cmp;
            cmp = left.Bounds.Left.CompareTo(right.Bounds.Left);
            if (cmp != 0) return cmp;
            cmp = left.Bounds.Right.CompareTo(right.Bounds.Right);
            if (cmp != 0) return cmp;
            cmp = left.Bounds.Bottom.CompareTo(right.Bounds.Bottom);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(left.Text, right.Text);
        }
    }
}