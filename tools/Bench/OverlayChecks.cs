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
        }

        // ---- 3. capture routing ----------------------------------------------------------------

        private static void CaptureRouting(BenchResult result, string prefix)
        {
            Case(result, prefix + "/capture_dictionary_word", delegate
            {
                if (!TextRules.IsCaptureDictionaryWord("Hello", false)) return "plain word rejected";
                if (!TextRules.IsCaptureDictionaryWord("hello,", false)) return "trailing punctuation rejected";
                if (!TextRules.IsCaptureDictionaryWord("\"hello\"", false)) return "quotes rejected";
                if (!TextRules.IsCaptureDictionaryWord("(hello)", false)) return "parentheses rejected";
                if (!TextRules.IsCaptureDictionaryWord("don't", false)) return "contraction rejected";
                if (!TextRules.IsCaptureDictionaryWord("well-known", false)) return "hyphen rejected";
                if (!TextRules.IsCaptureDictionaryWord("rock\u2019n\u2019roll", false))
                    return "curly apostrophes rejected";
                if (!TextRules.IsCaptureDictionaryWord("hello!", false)) return "exclamation rejected";

                if (TextRules.IsCaptureDictionaryWord("hello world", false)) return "2 words accepted";
                if (TextRules.IsCaptureDictionaryWord("the quick brown", false)) return "3 words accepted";
                if (TextRules.IsCaptureDictionaryWord("hello, world", false)) return "comma-joined words accepted";
                if (TextRules.IsCaptureDictionaryWord("", false)) return "empty accepted";
                if (TextRules.IsCaptureDictionaryWord("   ", false)) return "whitespace accepted";
                if (TextRules.IsCaptureDictionaryWord("\u4f60\u597d", false)) return "Chinese accepted";
                if (TextRules.IsCaptureDictionaryWord("123", false)) return "digits accepted";
                if (TextRules.IsCaptureDictionaryWord("hello world 2020", false)) return "mixed accepted";

                if (TextRules.IsCaptureDictionaryWord("hello", true)) return "forceSentence did not veto a word";
                return null;
            });

            Case(result, prefix + "/capture_sentence_rule_unchanged", delegate
            {
                // Alt+Q routing still uses the old rule: more than three effective words.
                if (TextRules.IsSentence("one two three", false)) return "3 words became a sentence";
                if (!TextRules.IsSentence("one two three four", false)) return "4 words not a sentence";
                if (!TextRules.IsSentence("one two three, four!", false)) return "punctuated 4 words not a sentence";
                if (!TextRules.IsSentence("hello", true)) return "forceSentence ignored";
                if (TextRules.IsSentence("", false)) return "empty became a sentence";
                if (TextRules.IsSentence("hello world", false)) return "2 words became a sentence";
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
    }
}