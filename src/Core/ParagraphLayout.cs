using System;
using System.Collections.Generic;
using System.Drawing;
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

            List<List<OcrTextRegion>> blocks = new List<List<OcrTextRegion>>();
            List<Rectangle> blockBounds = new List<Rectangle>();
            for (int i = 0; i < lines.Count; i++)
            {
                OcrTextRegion line = lines[i];
                int best = FindBestBlock(blocks, blockBounds, lines, i);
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
        /// Picks the closest preceding block whose last line reads as the same column
        /// directly above without swallowing any unrelated peer block; returns -1 otherwise.
        /// </summary>
        private static int FindBestBlock(List<List<OcrTextRegion>> blocks, List<Rectangle> blockBounds,
            List<OcrTextRegion> lines, int lineIndex)
        {
            OcrTextRegion line = lines[lineIndex];
            int best = -1;
            double bestGap = 0;
            double bestOverlap = 0;

            for (int i = 0; i < blocks.Count; i++)
            {
                List<OcrTextRegion> block = blocks[i];
                OcrTextRegion previous = block[block.Count - 1];

                double gap;
                double overlap;
                if (!CanJoin(previous, line, out gap, out overlap)) continue;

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

        private static bool CanJoin(OcrTextRegion previous, OcrTextRegion current, out double gap, out double overlap)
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
            return curCenterY > prevCenterY;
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