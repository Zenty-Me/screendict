using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using ScreenDict.Capture;
using ScreenDict.Core;
using ScreenDict.Net;
using ScreenDict.Ocr;

namespace ScreenDict.Bench
{
    /// <summary>pipeline: capture -> ocr -> net -> decode -> render probes over word and sentence samples.</summary>
    public static class PipelineCommand
    {
        private const string Base = "https://dict.youdao.com";
        // User-approved Q3 budget: the word gate allows 600 ms because retry and stale rescue
        // add bounded work on the same flight; the sentence gate stays at 900 ms.
        private const double WordBudgetP95Ms = 600.0;
        private const double SentenceBudgetP95Ms = 900.0;
        // Approved global budget over every successful sample of both groups.
        private const double GlobalBudgetP99Ms = 1500.0;

        public static int Run(string[] argv)
        {
            var args = Args.Parse(argv, 1,
                new[] { "corpus", "words", "sentences", "cache", "network", "scale", "out" }, new string[0]);
            if (args.Error.Length > 0) return Program.Fail("pipeline", args.Error);

            var network = args.GetNetwork();
            if (args.Error.Length > 0) return Program.Fail("pipeline", args.Error);

            var cache = args.Get("cache", "off").ToLowerInvariant();
            if (cache != "off" && cache != "on") return Program.Fail("pipeline", "--cache must be off or on");

            var wordTarget = args.GetInt("words", 20);
            var sentenceTarget = args.GetInt("sentences", 20);
            if (wordTarget < 1 || sentenceTarget < 1)
                return Program.Fail("pipeline", "--words and --sentences must be positive");

            var scale = 2.0; // Gate M verdict: OCR runs at 2x
            var scaleText = args.Get("scale", "2.0");
            if (!double.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out scale) ||
                double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0)
                return Program.Fail("pipeline", "--scale must be a positive number");

            var outDir = Program.OutDir(args);
            Directory.CreateDirectory(outDir);
            var result = new BenchResult("pipeline");

            List<SampleItem> words, sentences;
            SampleSourceInfo source;
            SampleBuilder.Build(args.Get("corpus", ""), wordTarget, sentenceTarget, out words, out sentences, out source);

            result.AddData(source.ToJson());
            var corpusTag = source.CorpusMode == "real" ? "[real_corpus] " : "[synthetic_smoke] ";
            if (source.CorpusMode != "real")
                result.Skip("pipeline/corpus_real", SampleSourceInfo.SyntheticNote);
            result.AddData(new Dictionary<string, object>
            {
                { "network", network },
                { "cache", cache },
                { "ocrScale", scale },
                { "host", MachineInfo.Collect() }
            });

            var ocr = new WindowsOcrService(new[] { "en-US", "zh-Hans-CN" }, scale);
            result.AddData(new Dictionary<string, object>
            {
                { "ocrLanguage", ocr.CurrentLanguage },
                { "ocrAvailable", string.Join(",", ocr.AvailableLanguages) }
            });

            if (string.IsNullOrEmpty(ocr.CurrentLanguage))
            {
                result.Skip("pipeline/word", "no OCR language pack installed");
                result.Skip("pipeline/sentence", "no OCR language pack installed");
                result.Skip("pipeline/budget/word", "no OCR language pack installed");
                result.Skip("pipeline/budget/sentence", "no OCR language pack installed");
                result.Skip("pipeline/budget/global_p99", "no OCR language pack installed");
                SampleBuilder.DisposeAll(words);
                SampleBuilder.DisposeAll(sentences);
                return Program.Finish(result, outDir, "pipeline");
            }

            var online = network == "on";
            var probeDetail = network == "off" ? "network=off" : "network=on";
            if (network == "auto")
            {
                var probe = ProvidersCommand.Probe(Base);
                online = probe.Item1;
                probeDetail = probe.Item2;
            }
            result.AddData(new Dictionary<string, object> { { "networkOnline", online }, { "networkDetail", probeDetail } });

            var timingLogPath = Path.Combine(outDir, "pipeline-timing.jsonl");
            var log = new TimingLog(timingLogPath);
            try
            {
                result.AddData(new Dictionary<string, object> { { "timingLog", timingLogPath } });

                LookupCoordinator coordinator = null;
                WinHttpTransport transport = null;
                if (online)
                {
                    transport = new WinHttpTransport();
                    coordinator = new LookupCoordinator(
                        new YoudaoWordProvider(transport, Base),
                        new YoudaoSentenceProvider(transport), 200);
                }

                // one throwaway paint: process-first WinForms/GDI+ init is not billed to a sample's render stage
                try { RenderProbe.Measure("", 1000); }
                catch (Exception) { }

                var wordRun = MeasureGroup(result, "word", words, ocr, coordinator, online, cache == "on", log);
                var sentenceRun = MeasureGroup(result, "sentence", sentences, ocr, coordinator, online, cache == "on", log);

                WriteStats(result, "word", wordRun, online);
                WriteStats(result, "sentence", sentenceRun, online);

                if (online)
                {
                    var rows = new List<string[]>
                    {
                        new[] { "cacheHits", "id", "text", "firstSource", "firstNetMs", "hitSource", "hitMs", "hit" }
                    };
                    coordinator.ClearCache(); // MeasureGroup warmed the cache; 'first' must be a real network call
                    for (var i = 0; i < words.Count && i < 5; i++)
                    {
                        var item = words[i];
                        var first = FixtureSuite.Sync(coordinator.LookupWordAsync(item.Text, CancellationToken.None, true));
                        var second = FixtureSuite.Sync(coordinator.LookupWordAsync(item.Text, CancellationToken.None, true));
                        var hit = first.Error == ErrorCode.None && first.Source != "cache" && first.NetMs > 0 &&
                                  second.Error == ErrorCode.None && second.Source == "cache";
                        rows.Add(new[]
                        {
                            "cacheHits", item.Id, item.Text,
                            first.Source, first.NetMs.ToString("0.0"),
                            second.Source, second.NetMs.ToString("0.0"),
                            hit ? "PASS" : "FAIL"
                        });
                        result.Check(hit, "pipeline/cache/" + item.Id,
                            "first call hit the network, second served from cache (0 ms)",
                            "first net=" + first.NetMs + " source=" + first.Source +
                            " error=" + first.Error + "; second net=" + second.NetMs + " source=" + second.Source);
                    }
                    result.AddTable(rows.ToArray());
                }
                else
                {
                    result.Skip("pipeline/cache", "cache comparison needs the live network");
                }

                var wordP95 = wordRun.P95("total");
                var sentenceP95 = sentenceRun.P95("total");
                var allTotals = new List<double>(wordRun.Successes.Count + sentenceRun.Successes.Count);
                foreach (var t in wordRun.Successes) allTotals.Add(t.Total);
                foreach (var t in sentenceRun.Successes) allTotals.Add(t.Total);
                var globalP99 = Stats.NearestRank(Stats.Sorted(allTotals), 0.99);
                if (online && network != "off")
                {
                    var wordOk = wordRun.Successes.Count >= wordTarget && wordRun.FailCount == 0 &&
                                 wordP95 >= 0 && wordP95 <= WordBudgetP95Ms;
                    var sentenceOk = sentenceRun.Successes.Count >= sentenceTarget && sentenceRun.FailCount == 0 &&
                                     sentenceP95 >= 0 && sentenceP95 <= SentenceBudgetP95Ms;
                    var globalOk = wordRun.FailCount == 0 && sentenceRun.FailCount == 0 &&
                                   allTotals.Count > 0 && globalP99 <= GlobalBudgetP99Ms;
                    result.Check(wordOk, "pipeline/budget/word",
                        corpusTag + wordRun.Successes.Count + " ok, p95=" + wordP95.ToString("0.0") + "ms <= " + WordBudgetP95Ms,
                        corpusTag + "ok=" + wordRun.Successes.Count + " fail=" + wordRun.FailCount +
                        " p95=" + wordP95.ToString("0.0") + "ms budget=" + WordBudgetP95Ms);
                    result.Check(sentenceOk, "pipeline/budget/sentence",
                        corpusTag + sentenceRun.Successes.Count + " ok, p95=" + sentenceP95.ToString("0.0") + "ms <= " + SentenceBudgetP95Ms,
                        corpusTag + "ok=" + sentenceRun.Successes.Count + " fail=" + sentenceRun.FailCount +
                        " p95=" + sentenceP95.ToString("0.0") + "ms budget=" + SentenceBudgetP95Ms);
                    result.Check(globalOk, "pipeline/budget/global_p99",
                        corpusTag + allTotals.Count + " ok, p99=" + globalP99.ToString("0.0") + "ms <= " +
                        GlobalBudgetP99Ms,
                        corpusTag + "ok=" + allTotals.Count + " wordFail=" + wordRun.FailCount +
                        " sentenceFail=" + sentenceRun.FailCount + " p99=" + globalP99.ToString("0.0") +
                        "ms budget=" + GlobalBudgetP99Ms);
                }
                else
                {
                    var reason = network == "off"
                        ? "network=off; budget gate requires the live network"
                        : "offline (" + probeDetail + "); online acceptance SKIP pending connectivity";
                    result.Skip("pipeline/budget/word", corpusTag + reason);
                    result.Skip("pipeline/budget/sentence", corpusTag + reason);
                    result.Skip("pipeline/budget/global_p99", corpusTag + reason);
                }

                if (transport != null) transport.Dispose();
                SampleBuilder.DisposeAll(words);
                SampleBuilder.DisposeAll(sentences);
                return Program.Finish(result, outDir, "pipeline");
            }
            finally
            {
                log.Dispose();
            }
        }

        // ---- measurement ------------------------------------------------------------------------

        private sealed class GroupRun
        {
            public readonly List<Timing> Successes = new List<Timing>();
            public int Attempts, FailCount, CanceledCount;

            public double P95(string stage)
            {
                if (Successes.Count == 0) return -1;
                var values = new List<double>(Successes.Count);
                foreach (var t in Successes) values.Add(Value(t, stage));
                var sorted = Stats.Sorted(values);
                return Stats.NearestRank(sorted, 0.95);
            }
        }

        private sealed class Timing
        {
            public double Capture, Ocr, Net, Decode, Render, Total;
        }

        private static double Value(Timing t, string stage)
        {
            switch (stage)
            {
                case "capture": return t.Capture;
                case "ocr": return t.Ocr;
                case "net": return t.Net;
                case "decode": return t.Decode;
                case "render": return t.Render;
                default: return t.Total;
            }
        }

        private static GroupRun MeasureGroup(BenchResult result, string group, List<SampleItem> items,
            WindowsOcrService ocr, LookupCoordinator coordinator, bool online, bool useCache, TimingLog log)
        {
            var run = new GroupRun();
            foreach (var item in items)
            {
                run.Attempts++;
                var id = "pipeline/" + group + "/" + item.Id;
                var timing = new Timing();
                var record = new TimingRecord { Ts = DateTime.UtcNow, Kind = group, Text = item.Text, Chars = item.Text.Length };
                string failure = null;
                var canceled = false;
                Bitmap crop = null;
                ScreenFrame frame = null;
                try
                {
                    // capture stage: only the frozen virtual-screen grab; the sample window is already on screen
                    var screenRect = Rectangle.Empty;
                    using (var window = new SampleWindow(item.Image))
                    {
                        window.ShowAndWaitPainted();
                        screenRect = window.ScreenRect;
                        frame = VirtualScreenCapture.CaptureVirtualScreen();
                        timing.Capture = frame.CaptureMs;
                        record.Capture = timing.Capture;
                        window.Close();
                        Application.DoEvents();
                    }

                    // total = confirm-to-first-paint wall clock: crop, ocr, net, decode, render
                    var wall = Stopwatch.StartNew();
                    crop = frame.Bitmap == null ? null : VirtualScreenCapture.CropPhysical(frame, screenRect);
                    if (crop == null)
                    {
                        failure = "capture produced no crop";
                        record.Error = ErrorCode.OcrUnavailable;
                    }
                    else
                    {
                        var ocrWatch = Stopwatch.StartNew();
                        var layoutResult = FixtureSuite.Sync(ocr.RecognizeLayoutAsync(crop, CancellationToken.None));
                        ocrWatch.Stop();
                        timing.Ocr = ocrWatch.Elapsed.TotalMilliseconds;
                        record.Ocr = timing.Ocr;
                        var layout = layoutResult.Value;
                        var text = layoutResult.Error == ErrorCode.None && layout != null
                            ? TextRules.CleanOcrText(layout.Text)
                            : "";
                        record.Source = layoutResult.Source;
                        if (layoutResult.Error != ErrorCode.None)
                        {
                            failure = "ocr " + layoutResult.Error;
                            record.Error = layoutResult.Error;
                        }
                        else if (text.Length == 0)
                        {
                            failure = "ocr returned no text";
                            record.Error = ErrorCode.OcrEmpty;
                        }
                        else
                        {
                            var query = text;
                            // A single dictionary word keeps the word provider; anything else is a capture paragraph.
                            var routedWord = TextRules.IsCaptureDictionaryWord(query, false);
                            var textOk = item.IsSentence
                                ? TextMatch.SentenceOk(item.Text, query)
                                : TextMatch.WordOk(item.Text, query);
                            if (routedWord == item.IsSentence)
                            {
                                failure = "route " + (routedWord ? "word" : "blocks") +
                                    " != expected " + group + " (ocr: '" + ProvidersCommand.Shorten(query, 30) + "')";
                            }
                            else if (!textOk)
                            {
                                failure = "ocr mismatch cer=" + TextMatch.Cer(item.Text, query).ToString("0.00") +
                                    " (ocr: '" + ProvidersCommand.Shorten(query, 30) + "')";
                            }
                            else if (string.IsNullOrEmpty(record.Source) || record.Source == "cache")
                            {
                                failure = "source=" + (string.IsNullOrEmpty(record.Source) ? "<empty>" : record.Source);
                            }
                            else if (online)
                            {
                                LookupResult<string> lookup;
                                WordEntry entry = null;
                                if (routedWord)
                                {
                                    var wordResult = FixtureSuite.Sync(coordinator.LookupWordAsync(query, CancellationToken.None, useCache));
                                    entry = wordResult.Value;
                                    lookup = new LookupResult<string>
                                    {
                                        Error = wordResult.Error,
                                        Value = DisplayWord(entry, query),
                                        Source = wordResult.Source,
                                        NetMs = wordResult.NetMs,
                                        DecodeMs = wordResult.DecodeMs
                                    };
                                }
                                else
                                {
                                    var blocks = BlockTexts(layout, crop.Size, query);
                                    var blocksResult = FixtureSuite.Sync(
                                        coordinator.TranslateBlocksAsync(blocks, CancellationToken.None, useCache));
                                    lookup = new LookupResult<string>
                                    {
                                        Error = blocksResult.Error,
                                        Value = blocksResult.Error == ErrorCode.None && blocksResult.Value != null
                                            ? string.Join(" ", blocksResult.Value)
                                            : "",
                                        Source = blocksResult.Source,
                                        NetMs = blocksResult.NetMs,
                                        DecodeMs = blocksResult.DecodeMs
                                    };
                                }
                                timing.Net = lookup.NetMs;
                                timing.Decode = lookup.DecodeMs;
                                record.Net = lookup.NetMs;
                                record.Decode = lookup.DecodeMs;
                                record.Source = lookup.Source;
                                if (lookup.Error != ErrorCode.None)
                                {
                                    failure = "net " + lookup.Error + " (ocr: '" + ProvidersCommand.Shorten(text, 30) + "')";
                                    record.Error = lookup.Error;
                                }
                                else if (string.IsNullOrEmpty(lookup.Source) || lookup.Source == "cache")
                                {
                                    failure = "source=" + (string.IsNullOrEmpty(lookup.Source) ? "<empty>" : lookup.Source);
                                }
                                else
                                {
                                    var render = RenderProbe.Measure(lookup.Value ?? query, 3000);
                                    timing.Render = render.PaintMs;
                                    record.Render = timing.Render;
                                    if (!render.Painted) failure = "render first paint not observed";
                                }
                            }
                            else
                            {
                                var render = RenderProbe.Measure(text, 3000);
                                timing.Render = render.PaintMs;
                                record.Render = timing.Render;
                                if (!render.Painted) failure = "render first paint not observed";
                            }
                        }
                        wall.Stop();
                        timing.Total = timing.Capture + wall.Elapsed.TotalMilliseconds;
                        record.Total = timing.Total;
                    }
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                    failure = "canceled";
                }
                catch (Exception ex)
                {
                    failure = ex.GetType().Name + ": " + ex.Message;
                }
                finally
                {
                    if (crop != null) crop.Dispose();
                    if (frame != null) frame.Dispose();
                }

                record.Ok = failure == null;
                if (canceled) run.CanceledCount++;
                else if (failure == null) run.Successes.Add(timing);
                else run.FailCount++;
                log.Append(record);

                if (failure == null)
                    result.Pass(id, item.Origin + " total=" + timing.Total.ToString("0.0") + "ms", timing.Total);
                else if (canceled)
                    result.Skip(id, "canceled");
                else
                    result.Fail(id, failure);
            }
            return run;
        }

        /// <summary>
        /// Paragraph blocks for a capture: the grouped layout regions in reading order. A layout
        /// without usable lines (or with no text) degrades to the whole capture as one block.
        /// </summary>
        private static string[] BlockTexts(OcrLayout layout, Size cropSize, string fallbackText)
        {
            if (layout != null)
            {
                var regions = ParagraphLayout.Group(layout, cropSize);
                var texts = new List<string>(regions.Length);
                foreach (var region in regions)
                {
                    if (region != null && !string.IsNullOrEmpty(region.Text)) texts.Add(region.Text);
                }
                if (texts.Count > 0) return texts.ToArray();
            }
            return new[] { fallbackText ?? "" };
        }

        private static string DisplayWord(WordEntry entry, string fallback)
        {
            if (entry == null) return fallback ?? "";
            var phone = string.IsNullOrEmpty(entry.UsPhone) ? (entry.UkPhone ?? "") : entry.UsPhone;
            var definition = entry.Definitions != null && entry.Definitions.Length > 0 ? entry.Definitions[0] : "";
            return (entry.Word ?? fallback) + (phone.Length > 0 ? " [" + phone + "]" : "") +
                   (definition.Length > 0 ? "\n" + definition : "");
        }

        private static void WriteStats(BenchResult result, string group, GroupRun run, bool online)
        {
            result.AddTable(new[]
            {
                "attempts", "group", "attempts", "ok", "fail", "skip", "canceled"
            }, new[]
            {
                "attempts", group,
                run.Attempts.ToString(), run.Successes.Count.ToString(), run.FailCount.ToString(),
                "0", run.CanceledCount.ToString()
            });

            var stages = online
                ? new[] { "capture", "ocr", "net", "decode", "render", "total" }
                : new[] { "capture", "ocr", "render", "total" };
            var data = new Dictionary<string, object>();
            foreach (var stage in stages)
            {
                if (run.Successes.Count == 0) continue;
                var values = new List<double>(run.Successes.Count);
                foreach (var t in run.Successes) values.Add(Value(t, stage));
                var sorted = Stats.Sorted(values);
                var percentiles = Stats.Percentiles(sorted);
                result.AddTable(new[] { "pipeline", "group", "stage", "n", "p50", "p95", "max" }, new[]
                {
                    "pipeline", group, stage, sorted.Length.ToString(),
                    ((double)percentiles["p50"]).ToString("0.0"),
                    ((double)percentiles["p95"]).ToString("0.0"),
                    ((double)percentiles["max"]).ToString("0.0")
                });
                data[stage] = percentiles;
            }
            result.AddData(new Dictionary<string, object> { { group + "Stats", data } });
        }
    }
}