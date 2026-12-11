using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;
using ScreenDict.Ocr;

namespace ScreenDict.Bench
{
    /// <summary>
    /// Overlay-layer checks: OCR box mapping, paragraph grouping, capture routing and
    /// block translation. Geometry and fakes only; no screen, network or OCR language needed.
    /// </summary>
    public static class OverlayChecks
    {
        public static void Run(BenchResult result, string prefix)
        {
            OcrMapping(result, prefix);
            ParagraphGrouping(result, prefix);
            CaptureRouting(result, prefix);
            BlockTranslation(result, prefix);
        }

        // ---- 1. OCR box mapping ----------------------------------------------------------------

        private static void OcrMapping(BenchResult result, string prefix)
        {
            Case(result, prefix + "/ocr_map_non_uniform", delegate
            {
                // 200x100 scaled -> 400x300 crop: x and y scale differ.
                var mapped = WindowsOcrService.MapToCrop(
                    new RectangleF(10, 10, 20, 10), new Size(200, 100), new Size(400, 300));
                if (mapped != new Rectangle(20, 30, 40, 30)) return "mapped=" + mapped;
                return null;
            });

            Case(result, prefix + "/ocr_map_cap_rounding", delegate
            {
                // A 8000x4000 crop at 2x is capped to 10000x5000 (0.625 factor): the cap must not drift.
                var full = WindowsOcrService.MapToCrop(
                    new RectangleF(0, 0, 10000, 5000), new Size(10000, 5000), new Size(8000, 4000));
                if (full != new Rectangle(0, 0, 8000, 4000)) return "capped full=" + full;

                var word = WindowsOcrService.MapToCrop(
                    new RectangleF(2500, 1250, 1250, 625), new Size(10000, 5000), new Size(8000, 4000));
                if (word != new Rectangle(2000, 1000, 1000, 500)) return "capped word=" + word;

                // Outward rounding keeps a glyph that ends on the very last scaled pixel.
                var sliver = WindowsOcrService.MapToCrop(
                    new RectangleF(9999.5f, 4999.5f, 0.5f, 0.5f), new Size(10000, 5000), new Size(8000, 4000));
                if (sliver.Right != 8000 || sliver.Bottom != 4000 || sliver.Width < 1 || sliver.Height < 1)
                    return "capped sliver=" + sliver;
                return null;
            });

            Case(result, prefix + "/ocr_map_clamp", delegate
            {
                // Negative origin clamps to the crop origin.
                var negative = WindowsOcrService.MapToCrop(
                    new RectangleF(-10, -10, 30, 30), new Size(100, 50), new Size(100, 50));
                if (negative != new Rectangle(0, 0, 20, 20)) return "negative=" + negative;

                // Overflow past the far edge clamps to the crop size.
                var overflow = WindowsOcrService.MapToCrop(
                    new RectangleF(90, 40, 50, 50), new Size(100, 50), new Size(100, 50));
                if (overflow != new Rectangle(90, 40, 10, 10)) return "overflow=" + overflow;

                // A box entirely outside the crop collapses to empty.
                var outside = WindowsOcrService.MapToCrop(
                    new RectangleF(200, 200, 10, 10), new Size(100, 50), new Size(100, 50));
                if (outside != Rectangle.Empty) return "outside=" + outside;
                return null;
            });

            Case(result, prefix + "/ocr_map_one_pixel", delegate
            {
                var first = WindowsOcrService.MapToCrop(
                    new RectangleF(0, 0, 1, 1), new Size(5, 5), new Size(5, 5));
                if (first != new Rectangle(0, 0, 1, 1)) return "first=" + first;

                var last = WindowsOcrService.MapToCrop(
                    new RectangleF(4, 4, 1, 1), new Size(5, 5), new Size(5, 5));
                if (last != new Rectangle(4, 4, 1, 1)) return "last=" + last;

                // A sub-pixel box still occupies one pixel: floor(left/top), ceil(right/bottom).
                var sub = WindowsOcrService.MapToCrop(
                    new RectangleF(0.25f, 0.25f, 0.25f, 0.25f), new Size(10, 10), new Size(10, 10));
                if (sub != new Rectangle(0, 0, 1, 1)) return "subpixel=" + sub;
                return null;
            });

            Case(result, prefix + "/ocr_map_invalid", delegate
            {
                var zeroWidth = WindowsOcrService.MapToCrop(
                    new RectangleF(10, 10, 0, 5), new Size(100, 100), new Size(100, 100));
                if (zeroWidth != Rectangle.Empty) return "zero width=" + zeroWidth;

                var negativeSize = WindowsOcrService.MapToCrop(
                    new RectangleF(10, 10, -5, 5), new Size(100, 100), new Size(100, 100));
                if (negativeSize != Rectangle.Empty) return "negative size=" + negativeSize;

                var nan = WindowsOcrService.MapToCrop(
                    new RectangleF(float.NaN, 0, 10, 10), new Size(100, 100), new Size(100, 100));
                if (nan != Rectangle.Empty) return "nan=" + nan;

                var infinite = WindowsOcrService.MapToCrop(
                    new RectangleF(0, 0, float.PositiveInfinity, 10), new Size(100, 100), new Size(100, 100));
                if (infinite != Rectangle.Empty) return "infinity=" + infinite;

                var zeroScaled = WindowsOcrService.MapToCrop(
                    new RectangleF(0, 0, 10, 10), new Size(0, 0), new Size(100, 100));
                if (zeroScaled != Rectangle.Empty) return "zero scaled=" + zeroScaled;

                var zeroCrop = WindowsOcrService.MapToCrop(
                    new RectangleF(0, 0, 10, 10), new Size(100, 100), new Size(0, 0));
                if (zeroCrop != Rectangle.Empty) return "zero crop=" + zeroCrop;
                return null;
            });

            Case(result, prefix + "/ocr_recognize_parity", delegate
            {
                var service = new WindowsOcrService();

                // Invalid input must fail identically on both paths, language pack or not.
                var nullLayout = FixtureSuite.Sync(service.RecognizeLayoutAsync(null, CancellationToken.None));
                var nullText = FixtureSuite.Sync(service.RecognizeAsync(null, CancellationToken.None));
                if (nullLayout.Error != ErrorCode.OcrEmpty) return "layout null error=" + nullLayout.Error;
                if (nullText.Error != nullLayout.Error) return "text null error=" + nullText.Error;
                if ((nullText.Value ?? "") != "") return "text null value=" + nullText.Value;

                if (string.IsNullOrEmpty(service.CurrentLanguage))
                    return null; // parity on real pixels needs an installed OCR language

                using (var image = SyntheticSamples.Render("The quick brown fox"))
                {
                    var layout = FixtureSuite.Sync(service.RecognizeLayoutAsync(image, CancellationToken.None));
                    var text = FixtureSuite.Sync(service.RecognizeAsync(image, CancellationToken.None));
                    if (layout.Error != text.Error)
                        return "error parity: layout=" + layout.Error + " text=" + text.Error;
                    var layoutText = layout.Value == null ? "" : layout.Value.Text;
                    if ((text.Value ?? "") != layoutText)
                        return "text parity: layout='" + layoutText + "' text='" + text.Value + "'";
                    if (layout.Error == ErrorCode.None && layout.Value.Lines.Length == 0)
                        return "successful layout carried no line regions";
                }
                return null;
            });
        }

        // ---- 2. paragraph grouping --------------------------------------------------------------

        private static void ParagraphGrouping(BenchResult result, string prefix)
        {
            Case(result, prefix + "/layout_two_columns", delegate
            {
                // Left and right columns interleaved by y; overlap must keep them apart.
                var layout = new OcrLayout("Left one\nRight one", new[]
                {
                    Line("Left one", 0, 0, 200, 20),
                    Line("Right one", 350, 10, 200, 20),
                    Line("Left two", 0, 40, 200, 20),
                    Line("Right two", 350, 50, 200, 20),
                    Line("Left three", 0, 80, 200, 20)
                });
                var regions = ParagraphLayout.Group(layout, new Size(600, 400));
                if (regions.Length != 2) return "regions=" + regions.Length;
                if (regions[0].Text != "Left one Left two Left three") return "left='" + regions[0].Text + "'";
                if (regions[1].Text != "Right one Right two") return "right='" + regions[1].Text + "'";
                if (regions[0].Bounds != new Rectangle(0, 0, 200, 100)) return "left bounds=" + regions[0].Bounds;
                if (regions[1].Bounds != new Rectangle(350, 10, 200, 60)) return "right bounds=" + regions[1].Bounds;
                if (regions[0].LineHeight != 20 || regions[1].LineHeight != 20)
                    return "lineHeight=" + regions[0].LineHeight + "," + regions[1].LineHeight;
                return null;
            });

            Case(result, prefix + "/layout_indent_short_line", delegate
            {
                // Indented middle line and a very short last line still belong to the block.
                var layout = new OcrLayout("First line", new[]
                {
                    Line("First line", 0, 0, 220, 20),
                    Line("indented line", 20, 30, 200, 20),
                    Line("short", 0, 60, 40, 20)
                });
                var regions = ParagraphLayout.Group(layout, new Size(400, 300));
                if (regions.Length != 1) return "regions=" + regions.Length;
                if (regions[0].Text != "First line indented line short") return "text='" + regions[0].Text + "'";
                if (regions[0].Bounds != new Rectangle(0, 0, 220, 80)) return "bounds=" + regions[0].Bounds;
                return null;
            });

            Case(result, prefix + "/layout_gap_split", delegate
            {
                var layout = new OcrLayout("Top\nBottom", new[]
                {
                    Line("Top", 0, 0, 200, 20),
                    Line("Bottom", 0, 120, 200, 20)
                });
                var regions = ParagraphLayout.Group(layout, new Size(400, 300));
                if (regions.Length != 2) return "regions=" + regions.Length;
                if (regions[0].Text != "Top" || regions[1].Text != "Bottom")
                    return "text='" + regions[0].Text + "|" + regions[1].Text + "'";
                return null;
            });

            Case(result, prefix + "/layout_hyphen_join", delegate
            {
                var layout = new OcrLayout("inter-\nnational cooperation", new[]
                {
                    Line("inter-", 0, 0, 120, 20),
                    Line("national cooperation", 0, 25, 220, 20)
                });
                var regions = ParagraphLayout.Group(layout, new Size(400, 300));
                if (regions.Length != 1) return "regions=" + regions.Length;
                if (regions[0].Text != "international cooperation") return "text='" + regions[0].Text + "'";
                return null;
            });

            Case(result, prefix + "/layout_deterministic_order", delegate
            {
                var lines = new[]
                {
                    Line("Third", 0, 80, 200, 20),
                    Line("Second", 0, 40, 200, 20),
                    Line("First", 0, 0, 200, 20)
                };
                var first = ParagraphLayout.Group(new OcrLayout("Third\nSecond\nFirst", lines), new Size(400, 300));
                var second = ParagraphLayout.Group(new OcrLayout("Third\nSecond\nFirst",
                    new[] { lines[2], lines[1], lines[0] }), new Size(400, 300));
                if (first.Length != 1 || second.Length != 1) return "regions=" + first.Length + "/" + second.Length;
                if (first[0].Text != "First Second Third") return "text='" + first[0].Text + "'";
                if (first[0].Text != second[0].Text || first[0].Bounds != second[0].Bounds)
                    return "input order changed the output";
                return null;
            });

            Case(result, prefix + "/layout_full_crop_fallback", delegate
            {
                var noLines = ParagraphLayout.Group(new OcrLayout("Hello world", null), new Size(100, 50));
                if (noLines.Length != 1) return "no lines regions=" + noLines.Length;
                if (noLines[0].Text != "Hello world") return "no lines text='" + noLines[0].Text + "'";
                if (noLines[0].Bounds != new Rectangle(0, 0, 100, 50)) return "no lines bounds=" + noLines[0].Bounds;

                var invalidBounds = ParagraphLayout.Group(
                    new OcrLayout("Hello world", new[] { new OcrTextRegion("Hello world", Rectangle.Empty) }),
                    new Size(100, 50));
                if (invalidBounds.Length != 1 || invalidBounds[0].Bounds != new Rectangle(0, 0, 100, 50))
                    return "invalid bounds did not fall back to the full crop";

                if (ParagraphLayout.Group(new OcrLayout("Hello", null), new Size(0, 0)).Length != 0)
                    return "fallback ran without a crop size";
                if (ParagraphLayout.Group(new OcrLayout("   ", null), new Size(100, 50)).Length != 0)
                    return "whitespace text produced a region";
                if (ParagraphLayout.Group(null, new Size(100, 50)).Length != 0)
                    return "null layout produced a region";
                return null;
            });

            Case(result, prefix + "/layout_mixed_geometry_fallback", delegate
            {
                // One line has a real box and the next an empty one: the block must not shrink
                // to the valid line and lose the rest of the text.
                var layout = new OcrLayout("Hello world\nSecond line", new[]
                {
                    Line("Hello world", 0, 0, 200, 20),
                    new OcrTextRegion("Second line", Rectangle.Empty)
                });
                var regions = ParagraphLayout.Group(layout, new Size(400, 120));
                if (regions.Length != 1) return "regions=" + regions.Length;
                if (regions[0].Text != "Hello world Second line") return "text='" + regions[0].Text + "'";
                if (regions[0].Bounds != new Rectangle(0, 0, 400, 120))
                    return "mixed geometry did not fall back to the full crop: " + regions[0].Bounds;
                return null;
            });

            Case(result, prefix + "/layout_heading_and_bullet_list_split", delegate
            {
                var layout = new OcrLayout("Features\n\u2022 First item\ncontinued line\n\u2022 Second item\n- Third item\n1. Fourth item", new[]
                {
                    Line("Features", 0, 0, 140, 22),
                    Line("\u2022 First item", 0, 28, 220, 20),
                    Line("continued line", 14, 52, 200, 20),
                    Line("\u2022 Second item", 0, 78, 220, 20),
                    Line("- Third item", 0, 104, 220, 20),
                    Line("1. Fourth item", 0, 130, 220, 20)
                });
                var regions = ParagraphLayout.Group(layout, new Size(400, 300));
                if (regions.Length != 5) return "regions=" + regions.Length;
                if (regions[0].Text != "Features") return "r0='" + regions[0].Text + "'";
                if (regions[1].Text != "\u2022 First item continued line") return "r1='" + regions[1].Text + "'";
                if (regions[2].Text != "\u2022 Second item") return "r2='" + regions[2].Text + "'";
                if (regions[3].Text != "- Third item") return "r3='" + regions[3].Text + "'";
                if (regions[4].Text != "1. Fourth item") return "r4='" + regions[4].Text + "'";
                return null;
            });

            Case(result, prefix + "/layout_heading_colon_and_height_split", delegate
            {
                var layout = new OcrLayout("Overview\nBody text\nNotes:\nNext line\n3.14 ratio", new[]
                {
                    Line("Overview", 0, 0, 180, 30),
                    Line("Body text", 0, 36, 220, 20),
                    Line("Notes:", 0, 62, 120, 20),
                    Line("Next line", 0, 88, 220, 20),
                    Line("3.14 ratio", 0, 114, 220, 20)
                });
                var regions = ParagraphLayout.Group(layout, new Size(400, 300));
                if (regions.Length != 3) return "regions=" + regions.Length;
                if (regions[0].Text != "Overview") return "r0='" + regions[0].Text + "'";
                if (regions[1].Text != "Body text Notes:") return "r1='" + regions[1].Text + "'";
                if (regions[2].Text != "Next line 3.14 ratio") return "r2='" + regions[2].Text + "'";
                return null;
            });

            Case(result, prefix + "/layout_same_row_fragments_merge", delegate
            {
                // WinRT OCR often splits inline code/colored spans on the same row with slight Y/height jitter.
                var layout = new OcrLayout("Codemode api() lookup in codemode", new[]
                {
                    Line("api()", 168, 188, 59, 22),
                    Line("lookup in", 241, 188, 120, 23),
                    Line("Codemode", 57, 189, 98, 17),
                    Line("codemode", 375, 190, 97, 15),
                    Line("section.", 486, 188, 110, 23)
                });
                var regions = ParagraphLayout.Group(layout, new Size(800, 300));
                if (regions.Length != 1) return "regions=" + regions.Length;
                if (regions[0].Text != "Codemode api() lookup in codemode section.")
                    return "text='" + regions[0].Text + "'";
                if (regions[0].Bounds != new Rectangle(57, 188, 539, 23))
                    return "bounds=" + regions[0].Bounds;
                return null;
            });

            Case(result, prefix + "/layout_gap_row_no_block_swallow", delegate
            {
                // Wide gap on row 1 leaves two side-by-side fragments; full-width row 2 must not merge
                // into either fragment and swallow the other.
                var layout = new OcrLayout("Left part Right part\nFull width second row", new[]
                {
                    Line("Left part", 50, 100, 200, 22),
                    Line("Right part", 450, 100, 300, 22),
                    Line("Full width second row", 50, 124, 700, 22)
                });
                var regions = ParagraphLayout.Group(layout, new Size(900, 300));
                if (regions.Length != 3) return "regions=" + regions.Length;
                for (int i = 0; i < regions.Length; i++)
                {
                    for (int j = i + 1; j < regions.Length; j++)
                    {
                        if (!Rectangle.Intersect(regions[i].Bounds, regions[j].Bounds).IsEmpty)
                            return "overlap between " + i + " and " + j + ": " + regions[i].Bounds + " vs " + regions[j].Bounds;
                    }
                }
                return null;
            });

            Case(result, prefix + "/layout_visual_bullet_markers_split", delegate
            {
                // WinRT OCR drops graphical bullets; left-margin pixel detection must split items
                // while keeping wrapped continuation lines attached and ignoring vertical borders.
                using (var bmp = new Bitmap(500, 220))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.FromArgb(48, 48, 48));
                        using (var dot = new SolidBrush(Color.White))
                        {
                            // Bullets on rows 1, 2 (wrapped), and 4.
                            g.FillEllipse(dot, 30, 28, 8, 8);
                            g.FillEllipse(dot, 30, 68, 8, 8);
                            g.FillEllipse(dot, 30, 148, 8, 8);
                        }
                    }

                    var layout = new OcrLayout("item1\nitem2\ncont\nitem3", new[]
                    {
                        Line("First item without bullet text", 54, 20, 320, 24),
                        Line("Second item wraps onto the next", 54, 60, 410, 24),
                        Line("continuation line", 54, 100, 180, 24),
                        Line("Third item after wrapped item", 54, 140, 310, 24)
                    });
                    var regions = ParagraphLayout.Group(layout, bmp.Size, bmp);
                    if (regions.Length != 3) return "regions=" + regions.Length;
                    if (regions[0].Text != "First item without bullet text") return "r0='" + regions[0].Text + "'";
                    if (regions[1].Text != "Second item wraps onto the next continuation line") return "r1='" + regions[1].Text + "'";
                    if (regions[2].Text != "Third item after wrapped item") return "r2='" + regions[2].Text + "'";
                }

                // A continuous vertical blockquote border must not trigger false bullet splits.
                using (var bmp = new Bitmap(500, 140))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.White);
                        using (var bar = new SolidBrush(Color.FromArgb(120, 120, 120)))
                        {
                            g.FillRectangle(bar, 24, 0, 4, 140);
                        }
                    }
                    var layout = new OcrLayout("quote1\nquote2", new[]
                    {
                        Line("Quoted paragraph first line wraps", 46, 20, 380, 24),
                        Line("smoothly onto the second line", 46, 52, 320, 24)
                    });
                    var regions = ParagraphLayout.Group(layout, bmp.Size, bmp);
                    if (regions.Length != 1) return "vertical bar caused split: regions=" + regions.Length;
                }
                return null;
            });

            Case(result, prefix + "/layout_short_sentence_end_split", delegate
            {
                // Short sentence-ending line with ample trailing space starts a new paragraph,
                // whereas a full-width sentence-ending line whose next word would not fit stays joined.
                var layout = new OcrLayout("p1\np2\np3", new[]
                {
                    Line("Short ending sentence.", 50, 20, 220, 24),
                    Line("Next paragraph starts here and fills the full column width easily.", 50, 52, 620, 24),
                    Line("Another wrapped sentence ends right at edge.", 50, 84, 590, 24),
                    Line("Implementation details continue on this line.", 50, 116, 480, 24)
                });
                var regions = ParagraphLayout.Group(layout, new Size(720, 200));
                if (regions.Length != 2) return "regions=" + regions.Length;
                if (regions[0].Text != "Short ending sentence.") return "r0='" + regions[0].Text + "'";
                if (!regions[1].Text.StartsWith("Next paragraph starts here") ||
                    !regions[1].Text.EndsWith("continue on this line."))
                    return "r1='" + regions[1].Text + "'";
                return null;
            });
        }

        // ---- 3. capture routing ----------------------------------------------------------------

        private static void CaptureRouting(BenchResult result, string prefix)
        {
            Case(result, prefix + "/capture_dictionary_word", delegate
            {
                // A dictionary word is bare ASCII letters, optionally joined by straight ' or -.
                if (!TextRules.IsCaptureDictionaryWord("Hello", false)) return "plain word rejected";
                if (!TextRules.IsCaptureDictionaryWord("don't", false)) return "contraction rejected";
                if (!TextRules.IsCaptureDictionaryWord("well-known", false)) return "hyphen rejected";

                // Punctuation now routes to the sentence leg instead of being stripped first.
                if (TextRules.IsCaptureDictionaryWord("hello,", false)) return "trailing comma accepted";
                if (TextRules.IsCaptureDictionaryWord("hello!", false)) return "exclamation accepted";
                if (TextRules.IsCaptureDictionaryWord("\"hello\"", false)) return "straight quotes accepted";
                if (TextRules.IsCaptureDictionaryWord("\u201Chello\u201D", false)) return "curly quotes accepted";
                if (TextRules.IsCaptureDictionaryWord("(hello)", false)) return "parentheses accepted";
                if (TextRules.IsCaptureDictionaryWord("rock\u2019n\u2019roll", false))
                    return "curly apostrophes accepted";

                if (TextRules.IsCaptureDictionaryWord("hello world", false)) return "2 words accepted";
                if (TextRules.IsCaptureDictionaryWord("the quick brown", false)) return "3 words accepted";
                if (TextRules.IsCaptureDictionaryWord("hello, world", false)) return "comma-joined words accepted";
                if (TextRules.IsCaptureDictionaryWord("hello world 2020", false)) return "mixed accepted";
                if (TextRules.IsCaptureDictionaryWord("", false)) return "empty accepted";
                if (TextRules.IsCaptureDictionaryWord("   ", false)) return "whitespace accepted";
                if (TextRules.IsCaptureDictionaryWord("\u4f60\u597d", false)) return "Chinese accepted";
                if (TextRules.IsCaptureDictionaryWord("123", false)) return "digits accepted";

                if (TextRules.IsCaptureDictionaryWord("hello", true)) return "forceSentence did not veto a word";
                return null;
            });

            Case(result, prefix + "/capture_classify", delegate
            {
                // One bare English word is the only dictionary case; two words are already a phrase.
                if (TextRules.Classify("apple", false) != LookupIntent.Word) return "1 word not a word";
                if (TextRules.Classify("hello world", false) != LookupIntent.Sentence) return "2 words not a sentence";
                if (TextRules.Classify("the quick brown", false) != LookupIntent.Sentence)
                    return "3 words not a sentence";

                // Routing happens before key normalization: punctuation routes to the sentence leg.
                if (TextRules.Classify("hello!", false) != LookupIntent.Sentence) return "hello! not a sentence";
                if (TextRules.Classify("hello,", false) != LookupIntent.Sentence) return "hello, not a sentence";
                if (TextRules.Classify("\"hello\"", false) != LookupIntent.Sentence) return "quoted word not a sentence";
                if (TextRules.Classify("\u201Chello\u201D", false) != LookupIntent.Sentence)
                    return "curly-quoted word not a sentence";
                if (TextRules.Classify("rock\u2019n\u2019roll", false) != LookupIntent.Sentence)
                    return "curly apostrophe not a sentence";
                if (TextRules.Classify("\u017F", false) != LookupIntent.Sentence) return "long s not a sentence";
                if (TextRules.Classify("caf\u00E9", false) != LookupIntent.Sentence) return "accented word not a sentence";

                if (TextRules.Classify("don't", false) != LookupIntent.Word) return "straight contraction rejected";
                if (TextRules.Classify("well-known", false) != LookupIntent.Word) return "hyphenated word rejected";

                if (TextRules.Classify("\u4f60\u597d", false) != LookupIntent.Sentence) return "Chinese not a sentence";
                if (TextRules.Classify("\u3053\u3093\u306b\u3061\u306f", false) != LookupIntent.Sentence)
                    return "kana not a sentence";
                if (TextRules.Classify("123", false) != LookupIntent.Sentence) return "digits not a sentence";

                if (TextRules.Classify(null, false) != LookupIntent.Empty) return "null not empty";
                if (TextRules.Classify("   ", false) != LookupIntent.Empty) return "whitespace not empty";
                if (TextRules.Classify(null, true) != LookupIntent.Empty) return "forced null not empty";
                if (TextRules.Classify(" \t\r\n ", true) != LookupIntent.Empty) return "forced whitespace not empty";
                if (TextRules.Classify("apple", true) != LookupIntent.Sentence) return "forced word not a sentence";
                if (TextRules.Classify("hello world", true) != LookupIntent.Sentence)
                    return "forced phrase not a sentence";

                // Both public predicates are exactly the Classify delegations.
                return RoutingMismatch("\u212A", false) ?? RoutingMismatch("pre-\nfix", false) ??
                       RoutingMismatch("apple", false) ?? RoutingMismatch("hello world", false) ??
                       RoutingMismatch("hello!", false) ?? RoutingMismatch("\u201Chello\u201D", false) ??
                       RoutingMismatch("\u4f60\u597d", false) ?? RoutingMismatch("", false) ??
                       RoutingMismatch("   ", false) ?? RoutingMismatch("apple", true) ??
                       RoutingMismatch(null, true);
            });

            Case(result, prefix + "/capture_classify_raw", delegate
            {
                // Routing sees the raw trimmed text, not the cleaned text: cleaning would
                // normalize U+212A and join the hyphenated line break into a dictionary word.
                if (TextRules.Classify("\u212A", false) != LookupIntent.Sentence) return "kelvin sign treated as a word";
                if (TextRules.Classify("pre-\nfix", false) != LookupIntent.Sentence)
                    return "hyphenated line break joined into a word";
                if (TextRules.Classify("pre-\r\nfix", false) != LookupIntent.Sentence)
                    return "CRLF hyphenated line break joined into a word";
                if (TextRules.IsCaptureDictionaryWord("\u212A", false)) return "kelvin sign accepted as word";
                if (TextRules.IsCaptureDictionaryWord("pre-\nfix", false)) return "hyphenated break accepted as word";

                // Plain ASCII words, padded or not, still route to word lookup.
                if (TextRules.Classify("apple", false) != LookupIntent.Word) return "apple not a word";
                if (TextRules.Classify("don't", false) != LookupIntent.Word) return "contraction not a word";
                if (TextRules.Classify("well-known", false) != LookupIntent.Word) return "hyphenated word not a word";
                if (TextRules.Classify("  apple  ", false) != LookupIntent.Word) return "padded word not a word";
                return null;
            });

            Case(result, prefix + "/capture_sentence_route", delegate
            {
                // Any two-word phrase is a sentence now, however short.
                if (!TextRules.IsSentence("one two", false)) return "2 words not a sentence";
                if (!TextRules.IsSentence("one two three", false)) return "3 words not a sentence";
                if (!TextRules.IsSentence("one two three, four!", false)) return "punctuated phrase not a sentence";
                if (!TextRules.IsSentence("hello!", false)) return "punctuated word not a sentence";
                if (TextRules.IsSentence("one", false)) return "1 word became a sentence";
                if (!TextRules.IsSentence("hello", true)) return "forceSentence ignored";
                if (TextRules.IsSentence("", false)) return "empty became a sentence";
                if (TextRules.IsSentence("   ", true)) return "whitespace became a sentence";
                return null;
            });

            Case(result, prefix + "/capture_auto_lookup", delegate
            {
                // Two visible ASCII characters are enough; a single one still needs Enter.
                if (TextRules.CanAutoLookup("a")) return "1 ASCII char accepted";
                if (TextRules.CanAutoLookup(" a ")) return "trimmed 1 ASCII char accepted";
                if (TextRules.CanAutoLookup("1")) return "1 digit accepted";
                if (!TextRules.CanAutoLookup("ab")) return "2 ASCII chars rejected";
                if (!TextRules.CanAutoLookup("12")) return "2 digits rejected";
                if (!TextRules.CanAutoLookup("a.")) return "2 visible chars rejected";

                // One CJK scalar is enough for Han, Kana and Hangul.
                if (!TextRules.CanAutoLookup("\u4f60")) return "single Han rejected";
                if (!TextRules.CanAutoLookup("\u9f98")) return "CJK compatibility ideograph rejected";
                if (!TextRules.CanAutoLookup("\ud840\udc0b")) return "supplementary Han rejected";
                if (!TextRules.CanAutoLookup("\u3042")) return "hiragana rejected";
                if (!TextRules.CanAutoLookup("\u30a2")) return "katakana rejected";
                if (!TextRules.CanAutoLookup("\ud55c")) return "hangul syllable rejected";
                if (!TextRules.CanAutoLookup("\u1100")) return "hangul jamo rejected";

                // Halfwidth Kana/Hangul are CJK; only assigned Han blocks count past the BMP.
                if (!TextRules.CanAutoLookup("\uFF76")) return "halfwidth katakana rejected";
                if (!TextRules.CanAutoLookup("\uFFA1")) return "halfwidth hangul rejected";
                if (!TextRules.CanAutoLookup(char.ConvertFromUtf32(0x2A6DF))) return "extension B upper bound rejected";
                if (!TextRules.CanAutoLookup(char.ConvertFromUtf32(0x31350))) return "extension H rejected";
                if (!TextRules.CanAutoLookup(char.ConvertFromUtf32(0x2F800))) return "compatibility supplement rejected";
                if (TextRules.CanAutoLookup(char.ConvertFromUtf32(0x3FFFF))) return "noncharacter U+3FFFF accepted";
                if (TextRules.CanAutoLookup(char.ConvertFromUtf32(0x2A6E0))) return "unassigned plane 2 gap accepted";

                // Kana ranges are assigned letters only: U+3040 is unassigned and U+30FB is a middle dot.
                if (TextRules.CanAutoLookup("\u3040")) return "unassigned U+3040 accepted";
                if (TextRules.CanAutoLookup("\u30FB")) return "katakana middle dot accepted";
                if (!TextRules.CanAutoLookup(char.ConvertFromUtf32(0x1B001))) return "hentaigana U+1B001 rejected";

                // Whitespace, lone surrogates and non-CJK symbols never trigger a lookup.
                if (TextRules.CanAutoLookup(null)) return "null accepted";
                if (TextRules.CanAutoLookup("")) return "empty accepted";
                if (TextRules.CanAutoLookup("   ")) return "whitespace accepted";
                if (TextRules.CanAutoLookup("\ud800")) return "lone high surrogate accepted";
                if (TextRules.CanAutoLookup("\udc00")) return "lone low surrogate accepted";
                if (TextRules.CanAutoLookup("\ud83d\ude00")) return "emoji accepted";
                return null;
            });

            RoutedLookupChecks(result, prefix);
        }

        private static string RoutingMismatch(string text, bool forceSentence)
        {
            var intent = TextRules.Classify(text, forceSentence);
            if (TextRules.IsSentence(text, forceSentence) != (intent == LookupIntent.Sentence))
                return "IsSentence disagrees with Classify for '" + (text ?? "null") + "'";
            if (TextRules.IsCaptureDictionaryWord(text, forceSentence) != (intent == LookupIntent.Word))
                return "IsCaptureDictionaryWord disagrees with Classify for '" + (text ?? "null") + "'";
            return null;
        }

        // ---- 3b. routed lookup ---------------------------------------------------------------

        private static void RoutedLookupChecks(BenchResult result, string prefix)
        {
            Case(result, prefix + "/routed_word_hit", delegate
            {
                var words = new RoutingWordProvider();
                words.Handler = delegate(string text, CancellationToken ct)
                {
                    return Task.FromResult(new LookupResult<WordEntry>
                    {
                        Error = ErrorCode.None,
                        Value = new WordEntry { Word = "apple" },
                        Source = "word",
                        NetMs = 12,
                        DecodeMs = 3
                    });
                };
                var sentences = new RoutingSentenceProvider();
                var r = FixtureSuite.Sync(RoutedLookup.RunAsync(
                    new LookupCoordinator(words, sentences, 8), "apple", LookupIntent.Word, false,
                    CancellationToken.None, true, null));

                if (r.Error != ErrorCode.None) return "error=" + r.Error;
                if (r.Intent != LookupIntent.Word) return "intent=" + r.Intent;
                if (r.Word == null || r.Word.Word != "apple") return "word missing";
                if (r.Translation != null || r.WordFallback) return "word card marked as fallback";
                if (r.NetMs != 12 || r.DecodeMs != 3) return "timing not carried";
                if (sentences.Calls.Count != 0) return "sentence leg called on a word hit";
                return null;
            });

            Case(result, prefix + "/routed_word_not_found_falls_back", delegate
            {
                var words = new RoutingWordProvider();
                words.Handler = delegate(string text, CancellationToken ct)
                {
                    return Task.FromResult(new LookupResult<WordEntry>
                    {
                        Error = ErrorCode.NotFound,
                        Source = "word",
                        NetMs = 10,
                        DecodeMs = 2
                    });
                };
                var sentences = new RoutingSentenceProvider();
                sentences.Handler = delegate(string text, CancellationToken ct)
                {
                    return Task.FromResult(new LookupResult<string>
                    {
                        Error = ErrorCode.None,
                        Value = "\u82f9\u679c",
                        Source = "sentence",
                        NetMs = 20,
                        DecodeMs = 4
                    });
                };
                var r = FixtureSuite.Sync(RoutedLookup.RunAsync(
                    new LookupCoordinator(words, sentences, 8), "apple", LookupIntent.Word, false,
                    CancellationToken.None, true, null));

                if (r.Error != ErrorCode.None) return "error=" + r.Error;
                if (r.Intent != LookupIntent.Sentence) return "intent=" + r.Intent;
                if (!r.WordFallback) return "fallback flag lost";
                if (r.Word != null) return "word set on fallback";
                if (r.Translation != "\u82f9\u679c") return "translation='" + r.Translation + "'";
                if (r.Source != "sentence") return "source=" + r.Source;
                if (r.NetMs != 30 || r.DecodeMs != 6) return "timing not summed: " + r.NetMs + "/" + r.DecodeMs;
                if (words.Calls.Count != 1 || sentences.Calls.Count != 1) return "call counts";
                if (words.Calls[0] != "apple" || sentences.Calls[0] != "apple") return "fallback text changed";
                return null;
            });

            Case(result, prefix + "/routed_word_error_no_fallback", delegate
            {
                var words = new RoutingWordProvider();
                words.Handler = delegate(string text, CancellationToken ct)
                {
                    return Task.FromResult(new LookupResult<WordEntry>
                    {
                        Error = ErrorCode.Parse,
                        Source = "word",
                        NetMs = 7,
                        DecodeMs = 1
                    });
                };
                var sentences = new RoutingSentenceProvider();
                var r = FixtureSuite.Sync(RoutedLookup.RunAsync(
                    new LookupCoordinator(words, sentences, 8), "apple", LookupIntent.Word, false,
                    CancellationToken.None, true, null));

                if (r.Error != ErrorCode.Parse) return "error=" + r.Error;
                if (r.WordFallback || r.Word != null || r.Translation != null) return "parse failure shaped as success";
                if (r.NetMs != 7 || r.DecodeMs != 1) return "timing lost";
                if (sentences.Calls.Count != 0) return "parse failure reached the sentence leg";
                return null;
            });

            Case(result, prefix + "/routed_word_superseded", delegate
            {
                var words = new RoutingWordProvider();
                words.Handler = delegate(string text, CancellationToken ct)
                {
                    return Task.FromResult(new LookupResult<WordEntry>
                    {
                        Error = ErrorCode.NotFound,
                        Source = "word"
                    });
                };
                var sentences = new RoutingSentenceProvider();
                var checks = 0;
                var canceled = false;
                try
                {
                    FixtureSuite.Sync(RoutedLookup.RunAsync(
                        new LookupCoordinator(words, sentences, 8), "apple", LookupIntent.Word, false,
                        CancellationToken.None, true, delegate { return ++checks == 1; }));
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                }

                if (!canceled) return "superseded card was not canceled";
                if (sentences.Calls.Count != 0) return "superseded card started the sentence leg";
                return null;
            });

            Case(result, prefix + "/routed_sentence_direct", delegate
            {
                var words = new RoutingWordProvider();
                var sentences = new RoutingSentenceProvider();
                sentences.Handler = delegate(string text, CancellationToken ct)
                {
                    return Task.FromResult(new LookupResult<string>
                    {
                        Error = ErrorCode.None,
                        Value = "  ",
                        Source = "sentence"
                    });
                };
                var empty = FixtureSuite.Sync(RoutedLookup.RunAsync(
                    new LookupCoordinator(words, sentences, 8), "hello world", LookupIntent.Sentence, true,
                    CancellationToken.None, true, null));

                if (empty.Error != ErrorCode.Parse) return "blank translation error=" + empty.Error;
                if (empty.Intent != LookupIntent.Sentence) return "intent=" + empty.Intent;
                if (!empty.WordFallback) return "retry fallback flag lost";

                var none = FixtureSuite.Sync(RoutedLookup.RunAsync(
                    new LookupCoordinator(words, sentences, 8), "x", LookupIntent.Empty, false,
                    CancellationToken.None, true, null));
                if (none.Intent != LookupIntent.Empty || none.Error != ErrorCode.None) return "empty intent result";
                if (words.Calls.Count != 0 || sentences.Calls.Count != 1) return "empty intent reached a provider";

                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    var canceled = false;
                    try
                    {
                        FixtureSuite.Sync(RoutedLookup.RunAsync(
                            new LookupCoordinator(words, sentences, 8), "apple", LookupIntent.Word, false,
                            cts.Token, true, null));
                    }
                    catch (OperationCanceledException)
                    {
                        canceled = true;
                    }
                    if (!canceled) return "pre-canceled token did not throw";
                    if (words.Calls.Count != 0) return "pre-canceled lookup reached the provider";
                }
                return null;
            });
        }

        // ---- 4. block translation ---------------------------------------------------------------

        private static void BlockTranslation(BenchResult result, string prefix)
        {
            Case(result, prefix + "/blocks_call_shape", delegate
            {
                var single = new FakeCapture();
                single.Handler = delegate(string text, int index, CancellationToken ct)
                {
                    return Task.FromResult(Pairs(P("Alpha", "\u963f\u5c14\u6cd5")));
                };
                var one = FixtureSuite.Sync(
                    new LookupCoordinator(new NoWordProvider(), single, 8)
                        .TranslateBlocksAsync(new[] { "Alpha" }, CancellationToken.None));
                if (one.Error != ErrorCode.None) return "single error " + one.Error;
                if (one.Value.Length != 1 || one.Value[0] != "\u963f\u5c14\u6cd5") return "single value";
                if (single.Calls.Count != 1 || single.Calls[0] != "Alpha")
                    return "single calls=" + string.Join("|", single.Calls);

                // One block with several paragraphs: non-empty targets join with a space.
                var multi = new FakeCapture();
                multi.Handler = delegate(string text, int index, CancellationToken ct)
                {
                    return Task.FromResult(Pairs(P("a", "\u7532"), P("b", "\u4e59"), P("c", "   ")));
                };
                var joined = FixtureSuite.Sync(
                    new LookupCoordinator(new NoWordProvider(), multi, 8)
                        .TranslateBlocksAsync(new[] { "Alpha" }, CancellationToken.None));
                if (joined.Error != ErrorCode.None) return "joined error " + joined.Error;
                if (joined.Value[0] != "\u7532 \u4e59") return "joined='" + joined.Value[0] + "'";

                // N blocks travel as one newline-joined batch call.
                var batch = new FakeCapture();
                batch.Handler = delegate(string text, int index, CancellationToken ct)
                {
                    return Task.FromResult(Pairs(P("A one", "\u7532\u4e00"), P("B two", "\u4e59\u4e8c")));
                };
                var many = FixtureSuite.Sync(
                    new LookupCoordinator(new NoWordProvider(), batch, 8)
                        .TranslateBlocksAsync(new[] { "A one", "B two" }, CancellationToken.None));
                if (many.Error != ErrorCode.None) return "batch error " + many.Error;
                if (many.Value.Length != 2 || many.Value[0] != "\u7532\u4e00" || many.Value[1] != "\u4e59\u4e8c")
                    return "batch value";
                if (batch.Calls.Count != 1 || batch.Calls[0] != "A one\nB two")
                    return "batch calls=" + string.Join("|", batch.Calls);
                return null;
            });

            Case(result, prefix + "/blocks_serial_fallback", delegate
            {
                var blocks = new[] { "A one", "B two" };
                var batches = new Func<TextPair[]>[]
                {
                    () => new[] { P("A one", "\u7532\u4e00") },
                    () => new[] { P("A one", "\u7532\u4e00"), P("B two", "\u4e59\u4e8c"), P("C", "\u4e19") },
                    () => new[] { P("A one", "\u7532\u4e00"), P("B two", "   ") },
                    () => new[] { P("B two", "\u4e59\u4e8c"), P("A one", "\u7532\u4e00") }
                };
                var labels = new[] { "fewer", "more", "empty", "swapped" };
                for (var c = 0; c < batches.Length; c++)
                {
                    var response = batches[c];
                    var fake = new FakeCapture();
                    fake.Handler = delegate(string text, int index, CancellationToken ct)
                    {
                        if (index == 0) return Task.FromResult(Pairs(response()));
                        return Task.FromResult(Pairs(P(text, "\u8bd1:" + text)));
                    };
                    var r = FixtureSuite.Sync(
                        new LookupCoordinator(new NoWordProvider(), fake, 8)
                            .TranslateBlocksAsync(blocks, CancellationToken.None));
                    if (r.Error != ErrorCode.None) return labels[c] + ": error " + r.Error;
                    if (r.Value.Length != 2 || r.Value[0] != "\u8bd1:A one" || r.Value[1] != "\u8bd1:B two")
                        return labels[c] + ": value=" + string.Join("|", r.Value);
                    var calls = fake.Snapshot();
                    if (calls.Length != 3 || calls[0] != "A one\nB two" || calls[1] != "A one" || calls[2] != "B two")
                        return labels[c] + ": calls=" + string.Join("|", calls);
                }
                return null;
            });

            Case(result, prefix + "/blocks_case_swap_falls_back", delegate
            {
                // Case-only swapped pair: ordinal alignment would attach the wrong translation
                // to one block, so the batch must fall back to one call per block.
                var fake = new FakeCapture();
                fake.Handler = delegate(string text, int index, CancellationToken ct)
                {
                    if (index == 0)
                        return Task.FromResult(Pairs(P("us", "\u4e59\u4e8c"), P("US", "\u7532\u4e00")));
                    return Task.FromResult(Pairs(P(text, "\u8bd1:" + text)));
                };
                var r = FixtureSuite.Sync(
                    new LookupCoordinator(new NoWordProvider(), fake, 8)
                        .TranslateBlocksAsync(new[] { "US", "us" }, CancellationToken.None));
                if (r.Error != ErrorCode.None) return "error=" + r.Error;
                if (r.Value.Length != 2 || r.Value[0] != "\u8bd1:US" || r.Value[1] != "\u8bd1:us")
                    return "value=" + string.Join("|", r.Value);
                var calls = fake.Snapshot();
                if (calls.Length != 3 || calls[0] != "US\nus" || calls[1] != "US" || calls[2] != "us")
                    return "calls=" + string.Join("|", calls);
                return null;
            });

            Case(result, prefix + "/blocks_transport_no_fanout", delegate
            {
                var fake = new FakeCapture();
                fake.Handler = delegate(string text, int index, CancellationToken ct)
                {
                    return Task.FromResult(Failure(ErrorCode.Network));
                };
                var r = FixtureSuite.Sync(
                    new LookupCoordinator(new NoWordProvider(), fake, 8)
                        .TranslateBlocksAsync(new[] { "A one", "B two", "C three" }, CancellationToken.None));
                if (r.Error != ErrorCode.Network) return "error=" + r.Error;
                if (r.Value != null) return "value leaked on a transport failure";
                // One batch call plus the coordinator's single bounded retry; never three per-block calls.
                var calls = fake.Snapshot();
                if (calls.Length != 2) return "calls=" + calls.Length;
                if (calls[0] != "A one\nB two\nC three" || calls[1] != calls[0])
                    return "per-block fanout: " + string.Join("|", calls);
                return null;
            });

            Case(result, prefix + "/blocks_cancel_stops_calls", delegate
            {
                using (var cts = new CancellationTokenSource())
                {
                    var fake = new FakeCapture();
                    fake.Handler = async delegate(string text, int index, CancellationToken ct)
                    {
                        // Cancel the caller mid-batch; the subscriber drops out and cancels the flight.
                        cts.Cancel();
                        await Task.Delay(3000, ct).ConfigureAwait(false);
                        return Pairs(P("A one", "\u7532\u4e00"), P("B two", "\u4e59\u4e8c"));
                    };
                    var coordinator = new LookupCoordinator(new NoWordProvider(), fake, 8);
                    var canceled = false;
                    try
                    {
                        FixtureSuite.Sync(coordinator.TranslateBlocksAsync(
                            new[] { "A one", "B two" }, cts.Token));
                    }
                    catch (OperationCanceledException)
                    {
                        canceled = true;
                    }
                    if (!canceled) return "completed instead of canceling";
                    var calls = fake.Snapshot();
                    if (calls.Length != 1) return "serial fallback ran after cancel: " + calls.Length + " calls";
                }
                return null;
            });

            Case(result, prefix + "/blocks_total_budget_timeout", delegate
            {
                var fake = new FakeCapture();
                fake.Handler = async delegate(string text, int index, CancellationToken ct)
                {
                    await Task.Delay(6000, ct).ConfigureAwait(false);
                    return Pairs(P("A one", "\u7532\u4e00"), P("B two", "\u4e59\u4e8c"));
                };
                var watch = Stopwatch.StartNew();
                var r = FixtureSuite.Sync(
                    new LookupCoordinator(new NoWordProvider(), fake, 8)
                        .TranslateBlocksAsync(new[] { "A one", "B two" }, CancellationToken.None));
                watch.Stop();
                if (r.Error != ErrorCode.Timeout) return "error=" + r.Error;
                if (r.Value != null) return "value leaked on a budget timeout";
                if (watch.ElapsedMilliseconds < 3500) return "timed out too early: " + watch.ElapsedMilliseconds + "ms";
                if (watch.ElapsedMilliseconds > 6000) return "timed out too late: " + watch.ElapsedMilliseconds + "ms";
                if (fake.Calls.Count != 1) return "batched call was split: " + fake.Calls.Count + " calls";
                return null;
            });

            Case(result, prefix + "/blocks_fallback_failure", delegate
            {
                var fake = new FakeCapture();
                fake.Handler = delegate(string text, int index, CancellationToken ct)
                {
                    if (index == 0) return Task.FromResult(Pairs(P("A one", "\u7532\u4e00")));
                    if (text == "A one") return Task.FromResult(Pairs(P("A one", "\u7532\u4e00")));
                    return Task.FromResult(Failure(ErrorCode.NotFound));
                };
                var r = FixtureSuite.Sync(
                    new LookupCoordinator(new NoWordProvider(), fake, 8)
                        .TranslateBlocksAsync(new[] { "A one", "B two" }, CancellationToken.None));
                if (r.Error != ErrorCode.NotFound) return "error=" + r.Error;
                if (r.Value != null) return "partial success leaked after a fallback failure";
                return null;
            });

            Case(result, prefix + "/blocks_cache", delegate
            {
                // Aligned batch answers keep a cache miss down to one provider call.
                var fake = new FakeCapture();
                fake.Handler = delegate(string text, int index, CancellationToken ct)
                {
                    if (text == "A one\nB two")
                        return Task.FromResult(Pairs(P("A one", "\u7532\u4e00"), P("B two", "\u4e59\u4e8c")));
                    return Task.FromResult(Pairs(P(text, "\u8bd1:" + text)));
                };
                var coordinator = new LookupCoordinator(new NoWordProvider(), fake, 8);
                var blocks = new[] { "A one", "B two" };

                var first = FixtureSuite.Sync(coordinator.TranslateBlocksAsync(blocks, CancellationToken.None));
                if (first.Error != ErrorCode.None) return "first error " + first.Error;
                if (fake.Calls.Count != 1) return "first calls=" + fake.Calls.Count;
                if (first.Value[0] != "\u7532\u4e00" || first.Value[1] != "\u4e59\u4e8c") return "first value wrong";

                var second = FixtureSuite.Sync(coordinator.TranslateBlocksAsync(blocks, CancellationToken.None));
                if (second.Source != "cache") return "repeat source=" + second.Source;
                if (fake.Calls.Count != 1) return "repeat refetched: " + fake.Calls.Count + " calls";
                if (second.Value[0] != "\u7532\u4e00" || second.Value[1] != "\u4e59\u4e8c") return "cached value wrong";

                // A different split uses a different key: no collision with the two-block entry.
                var merged = FixtureSuite.Sync(
                    coordinator.TranslateBlocksAsync(new[] { "A one B two" }, CancellationToken.None));
                if (merged.Source == "cache") return "a different split collided with the cached key";
                if (fake.Calls.Count != 2) return "merged calls=" + fake.Calls.Count;
                if (merged.Value.Length != 1 || merged.Value[0] != "\u8bd1:A one B two") return "merged value wrong";

                var again = FixtureSuite.Sync(coordinator.TranslateBlocksAsync(blocks, CancellationToken.None));
                if (again.Source != "cache" || fake.Calls.Count != 2) return "the two-block entry was replaced";

                // useCache=false bypasses the LRU read.
                var bypass = FixtureSuite.Sync(coordinator.TranslateBlocksAsync(blocks, CancellationToken.None, false));
                if (bypass.Source == "cache") return "useCache=false served cache";
                if (fake.Calls.Count != 3) return "bypass calls=" + fake.Calls.Count;
                return null;
            });

            Case(result, prefix + "/blocks_cache_only_aligned", delegate
            {
                // A misaligned batch that cannot be repaired is an error and never enters the cache.
                var fake = new FakeCapture();
                fake.Handler = delegate(string text, int index, CancellationToken ct)
                {
                    if (index == 0) return Task.FromResult(Pairs(P("B two", "\u9519"), P("A one", "\u9519")));
                    return Task.FromResult(Failure(ErrorCode.NotFound));
                };
                var coordinator = new LookupCoordinator(new NoWordProvider(), fake, 8);
                var blocks = new[] { "A one", "B two" };
                var failed = FixtureSuite.Sync(coordinator.TranslateBlocksAsync(blocks, CancellationToken.None));
                if (failed.Error != ErrorCode.NotFound) return "error=" + failed.Error;
                var callsAfterFailure = fake.Calls.Count;

                var retried = FixtureSuite.Sync(coordinator.TranslateBlocksAsync(blocks, CancellationToken.None));
                if (retried.Error != ErrorCode.NotFound) return "retry error=" + retried.Error;
                if (fake.Calls.Count <= callsAfterFailure) return "the failed result was cached";
                return null;
            });

            Case(result, prefix + "/blocks_stale_preserves_source", delegate
            {
                using (var temp = new TempWorkspace())
                using (var queue = new BenchSerialQueue("bench-overlay-blocks"))
                {
                    var cache = new FileLookupCache(Path.Combine(temp.Create("blocks"), "stale.json"), queue.TryPost);
                    var blocks = new[] { "A one" };
                    cache.Remember("B:zh-CHS:v1:" + string.Join("\n", blocks), "\u65e7\u8bd1", DateTime.UtcNow);

                    var fake = new FakeCapture();
                    fake.Handler = delegate(string text, int index, CancellationToken ct)
                    {
                        return Task.FromResult(Failure(ErrorCode.Network));
                    };
                    var r = FixtureSuite.Sync(
                        new LookupCoordinator(new NoWordProvider(), fake, cache, 4)
                            .TranslateBlocksAsync(blocks, CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error=" + r.Error;
                    if (r.Source != "stale") return "source=" + r.Source;
                    if (r.Value.Length != 1 || r.Value[0] != "\u65e7\u8bd1") return "stale value wrong";
                }
                return null;
            });

            Case(result, prefix + "/blocks_single_flight", delegate
            {
                var fake = new FakeCapture();
                fake.Handler = async delegate(string text, int index, CancellationToken ct)
                {
                    await Task.Delay(300, ct).ConfigureAwait(false);
                    return Pairs(P("A one", "\u7532\u4e00"), P("B two", "\u4e59\u4e8c"));
                };
                var coordinator = new LookupCoordinator(new NoWordProvider(), fake, 8);
                var blocks = new[] { "A one", "B two" };
                var first = coordinator.TranslateBlocksAsync(blocks, CancellationToken.None);
                var second = coordinator.TranslateBlocksAsync(blocks, CancellationToken.None);
                var a = FixtureSuite.Sync(first);
                var b = FixtureSuite.Sync(second);
                if (a.Error != ErrorCode.None || b.Error != ErrorCode.None) return "shared flight failed";
                if (fake.Calls.Count != 1) return "same-key calls=" + fake.Calls.Count;
                if (a.Value[1] != b.Value[1]) return "subscribers saw different values";

                // A different key supersedes the live flight; the old subscriber is canceled.
                var slow = new FakeCapture();
                slow.Handler = async delegate(string text, int index, CancellationToken ct)
                {
                    await Task.Delay(400, ct).ConfigureAwait(false);
                    return Pairs(P(text, "\u65e7"));
                };
                var supervisor = new LookupCoordinator(new NoWordProvider(), slow, 8);
                var oldFlight = supervisor.TranslateBlocksAsync(new[] { "X one" }, CancellationToken.None);
                Thread.Sleep(80);
                var newFlight = supervisor.TranslateBlocksAsync(new[] { "Y one" }, CancellationToken.None);
                var superseded = false;
                try { FixtureSuite.Sync(oldFlight); }
                catch (OperationCanceledException) { superseded = true; }
                if (!superseded) return "different key did not supersede the old flight";
                var fresh = FixtureSuite.Sync(newFlight);
                if (fresh.Error != ErrorCode.None || fresh.Source != "fake") return "replacement failed";
                return null;
            });

            Case(result, prefix + "/blocks_legacy_provider", delegate
            {
                var coordinator = new LookupCoordinator(new NoWordProvider(), new LegacySentenceProvider(), 8);
                var thrown = false;
                try
                {
                    FixtureSuite.Sync(coordinator.TranslateBlocksAsync(new[] { "Hello" }, CancellationToken.None));
                }
                catch (InvalidOperationException ex)
                {
                    thrown = ex.Message.IndexOf("paragraph translation", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                if (!thrown) return "a legacy provider did not throw InvalidOperationException";

                // Existing sentence translation keeps working on the same coordinator.
                var sentence = FixtureSuite.Sync(
                    coordinator.TranslateSentenceAsync("Hello world.", CancellationToken.None));
                if (sentence.Error != ErrorCode.None || sentence.Value != "\u8bd1\u6587")
                    return "legacy TranslateSentenceAsync broke";
                return null;
            });

            Case(result, prefix + "/blocks_empty_input", delegate
            {
                var fake = new FakeCapture();
                fake.Handler = delegate(string text, int index, CancellationToken ct)
                {
                    return Task.FromResult(Pairs(P(text, "\u8bd1")));
                };
                var r = FixtureSuite.Sync(
                    new LookupCoordinator(new NoWordProvider(), fake, 8)
                        .TranslateBlocksAsync(new string[0], CancellationToken.None));
                if (r.Error != ErrorCode.Parse) return "empty error=" + r.Error;
                if (fake.Calls.Count != 0) return "empty input reached the provider";
                return null;
            });

            Case(result, prefix + "/blocks_provider_cache_isolation", delegate
            {
                using (var temp = new TempWorkspace())
                using (var queue = new BenchSerialQueue("bench-provider-iso"))
                {
                    var cache = new FileLookupCache(Path.Combine(temp.Create("iso"), "cache.json"), queue.TryPost);
                    var pA = new ProfiledCapture("google", 4000, "G:");
                    var pB = new ProfiledCapture("youdao", 4000, "Y:");

                    var cA = new LookupCoordinator(new NoWordProvider(), pA, cache, 8);
                    var rA = FixtureSuite.Sync(cA.TranslateBlocksAsync(new[] { "Hello" }, CancellationToken.None));
                    if (rA.Error != ErrorCode.None || rA.Value[0] != "G:Hello") return "cA failed";

                    var cB = new LookupCoordinator(new NoWordProvider(), pB, cache, 8);
                    var rB = FixtureSuite.Sync(cB.TranslateBlocksAsync(new[] { "Hello" }, CancellationToken.None));
                    if (rB.Error != ErrorCode.None || rB.Source == "cache" || rB.Value[0] != "Y:Hello")
                        return "provider B hit provider A cache: src=" + rB.Source + " val=" + (rB.Value != null && rB.Value.Length > 0 ? rB.Value[0] : "");
                }
                return null;
            });
        }

        private sealed class ProfiledCapture : ICaptureSentenceProvider, IProviderProfile
        {
            private readonly string _cacheId;
            private readonly int _budgetMs;
            private readonly string _prefix;

            public ProfiledCapture(string cacheId, int budgetMs, string prefix)
            {
                _cacheId = cacheId;
                _budgetMs = budgetMs;
                _prefix = prefix;
            }

            public string CacheId { get { return _cacheId; } }
            public int TotalBudgetMs { get { return _budgetMs; } }

            public Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
            {
                return Task.FromResult(new LookupResult<string> { Error = ErrorCode.None, Value = _prefix + text, Source = _cacheId });
            }

            public Task<LookupResult<TextPair[]>> TranslateToChineseParagraphsAsync(string text, CancellationToken ct)
            {
                return Task.FromResult(new LookupResult<TextPair[]>
                {
                    Error = ErrorCode.None,
                    Value = new[] { new TextPair { Text = text, Meaning = _prefix + text } },
                    Source = _cacheId
                });
            }
        }

        // ---- helpers ----------------------------------------------------------------------------

        private static OcrTextRegion Line(string text, int x, int y, int width, int height)
        {
            return new OcrTextRegion(text, new Rectangle(x, y, width, height));
        }

        private static TextPair P(string src, string tgt)
        {
            return new TextPair { Text = src, Meaning = tgt };
        }

        private static LookupResult<TextPair[]> Pairs(params TextPair[] pairs)
        {
            return new LookupResult<TextPair[]> { Error = ErrorCode.None, Value = pairs, Source = "fake" };
        }

        private static LookupResult<TextPair[]> Failure(ErrorCode error)
        {
            return new LookupResult<TextPair[]> { Error = error, Source = "error" };
        }

        private static void Case(BenchResult result, string id, Func<string> body)
        {
            var watch = Stopwatch.StartNew();
            string failure;
            try
            {
                failure = body();
            }
            catch (Exception ex)
            {
                watch.Stop();
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
                return;
            }
            watch.Stop();
            if (failure == null) result.Pass(id, "ok", watch.Elapsed.TotalMilliseconds);
            else result.Fail(id, failure);
        }

        /// <summary>Records every paragraph-translation call in order, then answers through Handler.</summary>
        private sealed class FakeCapture : ICaptureSentenceProvider
        {
            private readonly object _gate = new object();
            private readonly List<string> _calls = new List<string>();

            public Func<string, int, CancellationToken, Task<LookupResult<TextPair[]>>> Handler;

            public List<string> Calls { get { return _calls; } }

            public string[] Snapshot()
            {
                lock (_gate) { return _calls.ToArray(); }
            }

            public Task<LookupResult<TextPair[]>> TranslateToChineseParagraphsAsync(string text, CancellationToken ct)
            {
                int index;
                lock (_gate)
                {
                    _calls.Add(text ?? "");
                    index = _calls.Count - 1;
                }
                return Handler(text, index, ct);
            }

            public Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
            {
                return Task.FromResult(new LookupResult<string>
                {
                    Error = ErrorCode.None,
                    Value = "\u8bd1\u6587",
                    Source = "fake"
                });
            }
        }

        /// <summary>Plain ISentenceProvider without paragraph support: the legacy shape.</summary>
        private sealed class LegacySentenceProvider : ISentenceProvider
        {
            public Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
            {
                return Task.FromResult(new LookupResult<string>
                {
                    Error = ErrorCode.None,
                    Value = "\u8bd1\u6587",
                    Source = "legacy"
                });
            }
        }

        private sealed class NoWordProvider : ILookupProvider
        {
            public Task<LookupResult<WordEntry>> LookupAsync(string text, CancellationToken ct)
            {
                return Task.FromResult(new LookupResult<WordEntry>
                {
                    Error = ErrorCode.NotFound,
                    Source = "none"
                });
            }
        }

        /// <summary>Word provider whose answer and call order are fully scripted by a check.</summary>
        private sealed class RoutingWordProvider : ILookupProvider
        {
            private readonly List<string> _calls = new List<string>();

            public Func<string, CancellationToken, Task<LookupResult<WordEntry>>> Handler;

            public List<string> Calls { get { return _calls; } }

            public Task<LookupResult<WordEntry>> LookupAsync(string text, CancellationToken ct)
            {
                _calls.Add(text ?? "");
                return Handler(text, ct);
            }
        }

        /// <summary>Sentence provider with a scripted TranslateAsync; blocks are not used here.</summary>
        private sealed class RoutingSentenceProvider : ICaptureSentenceProvider
        {
            private readonly List<string> _calls = new List<string>();

            public Func<string, CancellationToken, Task<LookupResult<string>>> Handler;

            public List<string> Calls { get { return _calls; } }

            public Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
            {
                _calls.Add(text ?? "");
                return Handler(text, ct);
            }

            public Task<LookupResult<TextPair[]>> TranslateToChineseParagraphsAsync(string text, CancellationToken ct)
            {
                return Task.FromResult(new LookupResult<TextPair[]>
                {
                    Error = ErrorCode.Parse,
                    Source = "unused"
                });
            }
        }
    }
}