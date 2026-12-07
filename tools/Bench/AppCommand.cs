using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using ScreenDict.Core;
using ScreenDict.Net;

namespace ScreenDict.Bench
{
    /// <summary>e2e and workflow: drive a real ScreenDict.exe through injected hotkey + drag selection.</summary>
    public static class AppCommand
    {
        private const string Hotkey = "Alt+Z";
        private const string PopupTitle = "ScreenDict";
        private const string OverlayTitle = "ScreenDict 原位翻译";
        private const string ReviewTitle = "ScreenDict 复习";

        public static int RunE2E(string[] argv)
        {
            var args = Args.Parse(argv, 1,
                new[] { "app", "corpus", "words", "sentences", "cache", "network", "out" }, new string[0]);
            if (args.Error.Length > 0) return Program.Fail("e2e", args.Error);

            var network = args.GetNetwork();
            if (args.Error.Length > 0) return Program.Fail("e2e", args.Error);

            var wordTarget = args.GetInt("words", 20);
            var sentenceTarget = args.GetInt("sentences", 20);
            if (wordTarget < 1 || sentenceTarget < 1)
                return Program.Fail("e2e", "--words and --sentences must be positive");

            var outDir = Program.OutDir(args);
            Directory.CreateDirectory(outDir);
            var result = new BenchResult("e2e");
            var app = args.Get("app", "");
            result.AddData(new Dictionary<string, object>
            {
                { "app", app },
                { "network", network },
                { "cache", args.Get("cache", "off") },
                { "words", wordTarget },
                { "sentences", sentenceTarget },
                { "host", MachineInfo.Collect() }
            });

            if (app.Length == 0 || !File.Exists(app))
            {
                result.Fail("e2e/app", "missing target exe: " + (app.Length == 0 ? "(no --app)" : app));
                return Program.Finish(result, outDir, "e2e");
            }

            List<SampleItem> words, sentences;
            SampleSourceInfo source;
            SampleBuilder.Build(args.Get("corpus", ""), wordTarget, sentenceTarget, out words, out sentences, out source);
            result.AddData(source.ToJson());
            var corpusTag = source.CorpusMode == "real" ? "[real_corpus] " : "[synthetic_smoke] ";
            if (source.CorpusMode != "real")
                result.Skip("e2e/corpus_real", SampleSourceInfo.SyntheticNote);

            var online = network == "on";
            var probeDetail = network == "off" ? "network=off" : "network=on";
            if (network == "auto")
            {
                var probe = ProvidersCommand.Probe("https://dict.youdao.com");
                online = probe.Item1;
                probeDetail = probe.Item2;
            }
            result.AddData(new Dictionary<string, object> { { "networkOnline", online }, { "networkDetail", probeDetail } });
            if (!online)
            {
                result.Skip("e2e/word", corpusTag + "network " + network + " offline (" + probeDetail + "); live acceptance SKIP");
                result.Skip("e2e/sentence", corpusTag + "network " + network + " offline (" + probeDetail + "); live acceptance SKIP");
                SampleBuilder.DisposeAll(words);
                SampleBuilder.DisposeAll(sentences);
                return Program.Finish(result, outDir, "e2e");
            }

            string error;
            using (var driver = AppDriver.Start(app, "", 20000, out error))
            {
                if (driver == null)
                {
                    result.Fail("e2e/app", error);
                    SampleBuilder.DisposeAll(words);
                    SampleBuilder.DisposeAll(sentences);
                    return Program.Finish(result, outDir, "e2e");
                }

                var wordTotals = RunGroup(result, "word", words, driver);
                var sentenceTotals = RunGroup(result, "sentence", sentences, driver);

                WriteGroupStats(result, "word", wordTotals);
                WriteGroupStats(result, "sentence", sentenceTotals);
                JudgeGroup(result, "e2e/word", wordTotals, wordTarget, 400.0, corpusTag);
                JudgeGroup(result, "e2e/sentence", sentenceTotals, sentenceTarget, 900.0, corpusTag);
            }

            SampleBuilder.DisposeAll(words);
            SampleBuilder.DisposeAll(sentences);
            return Program.Finish(result, outDir, "e2e");
        }

        public static int RunWorkflow(string[] argv)
        {
            var args = Args.Parse(argv, 1, new[] { "app", "network", "out" }, new string[0]);
            if (args.Error.Length > 0) return Program.Fail("workflow", args.Error);

            var network = args.GetNetwork();
            if (args.Error.Length > 0) return Program.Fail("workflow", args.Error);

            var outDir = Program.OutDir(args);
            Directory.CreateDirectory(outDir);
            var result = new BenchResult("workflow");
            var app = args.Get("app", "");

            var online = network == "on";
            var probeDetail = network == "off" ? "network=off" : "network=on";
            if (network == "auto")
            {
                var probe = ProvidersCommand.Probe("https://dict.youdao.com");
                online = probe.Item1;
                probeDetail = probe.Item2;
            }

            result.AddData(new Dictionary<string, object>
            {
                { "app", app },
                { "network", network },
                { "networkOnline", online },
                { "networkDetail", probeDetail },
                { "host", MachineInfo.Collect() }
            });

            if (app.Length == 0 || !File.Exists(app))
            {
                result.Fail("workflow/app", "missing target exe: " + (app.Length == 0 ? "(no --app)" : app));
                return Program.Finish(result, outDir, "workflow");
            }

            string error;
            using (var driver = AppDriver.Start(app, "", 20000, out error))
            {
                if (driver == null)
                {
                    result.Fail("workflow/app", error);
                    return Program.Finish(result, outDir, "workflow");
                }

                CheckMultiscreen(result, driver);
                CheckEscCancel(result, driver);
                CheckShiftSentence(result, driver);
                CheckWordRoute(result, driver);
                CheckPhraseRoute(result, driver);
                CheckSentenceOverlay(result, driver);
                CheckQuickLauncher(result, driver);
                CheckShortcutsAndSave(result, driver, online);
            }

            return Program.Finish(result, outDir, "workflow");
        }

        // ---- e2e helpers ------------------------------------------------------------------------

        private sealed class AppTiming
        {
            public double Capture, Ocr, Net, Decode, Render, Total, Window;
        }

        private sealed class GroupTotals
        {
            public readonly List<AppTiming> Successes = new List<AppTiming>();
            public int Attempts, Failures;

            public double P95(string stage)
            {
                if (Successes.Count == 0) return -1;
                var values = new List<double>(Successes.Count);
                foreach (var t in Successes) values.Add(StageValue(t, stage));
                return Stats.NearestRank(Stats.Sorted(values), 0.95);
            }

            public static double StageValue(AppTiming t, string stage)
            {
                switch (stage)
                {
                    case "capture": return t.Capture;
                    case "ocr": return t.Ocr;
                    case "net": return t.Net;
                    case "decode": return t.Decode;
                    case "render": return t.Render;
                    case "window": return t.Window;
                    default: return t.Total;
                }
            }
        }

        private static GroupTotals RunGroup(BenchResult result, string group, List<SampleItem> items, AppDriver driver)
        {
            var totals = new GroupTotals();
            var expectedTitle = group == "sentence" ? OverlayTitle : PopupTitle;
            var wrongTitle = group == "sentence" ? PopupTitle : OverlayTitle;
            foreach (var item in items)
            {
                var id = "e2e/" + group + "/" + item.Id;
                totals.Attempts++;
                try
                {
                    var fromLine = driver.CountTimingLines();
                    using (var window = new ForegroundSample(item.Image))
                    {
                        window.ShowAndActivate();
                        var foreground = Native.GetForegroundWindow();
                        var selection = Shrink(window.ScreenRect, 3);
                        InputSim.HotkeyAltZ();
                        Thread.Sleep(400);
                        var watch = Stopwatch.StartNew();
                        InputSim.Drag(window.ScreenRect, 3);

                        Dictionary<string, object> record;
                        var got = driver.WaitTimingAfter(fromLine, out record, 15000);
                        var shown = WindowProbe.WaitVisibleHandle(driver.ProcessId, expectedTitle, got ? 3000 : 0);
                        var windowMs = watch.ElapsedMilliseconds;
                        var rect = WindowProbe.RectOf(shown);
                        var wrongVisible = StillVisible(driver.ProcessId, wrongTitle, 600);
                        var focusKept = Native.GetForegroundWindow() == foreground;
                        var titles = WindowProbe.TitlesText(driver.ProcessId);

                        AppTiming timing = null;
                        var failure = got ? null : "no timing.jsonl record within 15s (windows: " + titles + ")";
                        if (got)
                        {
                            timing = new AppTiming
                            {
                                Capture = Num(record, "capture"),
                                Ocr = Num(record, "ocr"),
                                Net = Num(record, "net"),
                                Decode = Num(record, "decode"),
                                Render = Num(record, "render"),
                                Total = Num(record, "total"),
                                Window = windowMs
                            };
                            failure = ValidateRecord(group, item.Text, record, focusKept);
                        }
                        if (failure == null && shown == IntPtr.Zero)
                            failure = "'" + expectedTitle + "' not visible within 3000ms of the timing record (windows: " + titles + ")";
                        if (failure == null && wrongVisible)
                            failure = "wrong card: '" + wrongTitle + "' is visible for kind=" + group;
                        if (failure == null && group == "sentence" &&
                            !WindowProbe.HasExStyle(shown, WindowProbe.WsExNoActivate))
                            failure = "overlay lacks WS_EX_NOACTIVATE (exStyle=0x" +
                                      WindowProbe.ExStyle(shown).ToString("X8") + ")";
                        if (failure == null && group == "sentence" &&
                            !(rect.HasValue && OverlayCovers(rect.Value, selection)))
                            failure = "overlay " + RectText(rect) + " is not in place over selection " + selection;

                        InputSim.Escape();
                        var closed = shown == IntPtr.Zero || WindowProbe.WaitGone(driver.ProcessId, expectedTitle, 1500);
                        if (failure == null && !closed)
                            failure = "'" + expectedTitle + "' stayed visible 1.5s after Esc";

                        if (failure == null)
                        {
                            totals.Successes.Add(timing);
                            result.Pass(id, "total=" + timing.Total.ToString("0.0") + "ms, window=" + windowMs +
                                "ms, kind=" + group + ", ocr matched, '" + expectedTitle + "' shown, focus kept", timing.Total);
                        }
                        else
                        {
                            totals.Failures++;
                            result.Fail(id, failure + (timing == null ? "" :
                                " (total=" + timing.Total.ToString("0.0") + "ms, window=" + windowMs + "ms)") +
                                " windows: " + titles);
                        }
                    }
                }
                catch (Exception ex)
                {
                    totals.Failures++;
                    result.Fail(id, ex.GetType().Name + ": " + ex.Message);
                }
            }
            return totals;
        }

        /// <summary>All five gates must pass; a failed sample never enters P50/P95.</summary>
        private static string ValidateRecord(string group, string truth, IDictionary<string, object> record, bool focusKept)
        {
            object okValue;
            var ok = record.TryGetValue("ok", out okValue) && okValue is bool && (bool)okValue;
            if (!ok) return "ok=false error=" + Str(record, "error");
            var source = Str(record, "source");
            if (source.Length == 0) return "source=<empty>";
            if (source == "cache") return "source=cache";
            var kind = Str(record, "kind");
            if (kind != group) return "kind=" + kind + " (expected " + group + ")";
            var ocrText = Str(record, "text");
            var textOk = group == "sentence" ? TextMatch.SentenceOk(truth, ocrText) : TextMatch.WordOk(truth, ocrText);
            if (!textOk)
                return "cer=" + TextMatch.Cer(truth, ocrText).ToString("0.00") +
                       " ocr='" + ProvidersCommand.Shorten(ocrText, 30) + "'";
            if (!focusKept) return "focusKept=false (foreground was stolen)";
            return null;
        }

        private static void WriteGroupStats(BenchResult result, string group, GroupTotals totals)
        {
            result.AddTable(new[] { "e2e", "group", "attempts", "ok", "fail" },
                new[] { "e2e", group, totals.Attempts.ToString(), totals.Successes.Count.ToString(), totals.Failures.ToString() });

            var stages = new[] { "capture", "ocr", "net", "decode", "render", "window", "total" };
            var data = new Dictionary<string, object>();
            foreach (var stage in stages)
            {
                var values = new List<double>(totals.Successes.Count);
                foreach (var t in totals.Successes) values.Add(GroupTotals.StageValue(t, stage));
                var sorted = Stats.Sorted(values);
                var percentiles = Stats.Percentiles(sorted);
                result.AddTable(new[] { "e2e", "group", "stage", "n", "p50", "p95", "max" }, new[]
                {
                    "e2e", group, stage, sorted.Length.ToString(),
                    ((double)percentiles["p50"]).ToString("0.0"),
                    ((double)percentiles["p95"]).ToString("0.0"),
                    ((double)percentiles["max"]).ToString("0.0")
                });
                data[stage] = percentiles;
            }
            result.AddData(new Dictionary<string, object>
            {
                { group + "Attempts", totals.Attempts },
                { group + "Failures", totals.Failures },
                { group + "Stages", data }
            });
        }

        private static void JudgeGroup(BenchResult result, string id, GroupTotals totals, int target, double budgetMs, string tag)
        {
            if (totals.Successes.Count == 0)
            {
                result.Fail(id, tag + "no successful " + target + "-sample run (attempts=" + totals.Attempts +
                    ", fail=" + totals.Failures + ")");
                return;
            }
            var totalsList = new List<double>(totals.Successes.Count);
            foreach (var t in totals.Successes) totalsList.Add(t.Total);
            var sorted = Stats.Sorted(totalsList);
            var p95 = Stats.NearestRank(sorted, 0.95);
            result.Check(totals.Successes.Count >= target && totals.Failures == 0 && p95 <= budgetMs, id,
                tag + totals.Successes.Count + " ok, fail=" + totals.Failures + ", p95=" + p95.ToString("0.0") +
                "ms <= " + budgetMs + "ms",
                tag + totals.Successes.Count + " ok, fail=" + totals.Failures + ", p95=" + p95.ToString("0.0") +
                "ms budget=" + budgetMs + "ms");
        }

        // ---- workflow checks --------------------------------------------------------------------

        private static void CheckMultiscreen(BenchResult result, AppDriver driver)
        {
            Screen secondary = null;
            Screen negative = null;
            foreach (var screen in Screen.AllScreens)
            {
                if (!screen.Primary && secondary == null) secondary = screen;
                if ((screen.Bounds.X < 0 || screen.Bounds.Y < 0) && negative == null) negative = screen;
            }

            if (secondary == null)
                result.Skip("workflow/secondary_screen", "single monitor; no secondary screen to exercise mixed-DPI placement");
            else
                CaptureOnScreen(result, driver, secondary, "workflow/secondary_screen", "secondary screen");

            if (negative == null)
                result.Skip("workflow/negative_coords", "no monitor with negative origin in current display topology");
            else
                CaptureOnScreen(result, driver, negative, "workflow/negative_coords", "negative-origin screen");
        }

        private static void CaptureOnScreen(BenchResult result, AppDriver driver, Screen screen, string id, string label)
        {
            var area = screen.WorkingArea;
            try
            {
                using (var image = SyntheticSamples.Render("monitor"))
                using (var window = new ForegroundSample(image, new Point(area.X + 80, area.Y + 80)))
                {
                    window.ShowAndActivate();
                    var foreground = Native.GetForegroundWindow();
                    var fromLine = driver.CountTimingLines();
                    InputSim.HotkeyAltZ();
                    Thread.Sleep(400);
                    InputSim.Drag(window.ScreenRect, 3);
                    Dictionary<string, object> record;
                    var got = driver.WaitTimingAfter(fromLine, out record, 15000);
                    var focusKept = Native.GetForegroundWindow() == foreground;
                    if (!got)
                    {
                        InputSim.Escape();
                        result.Fail(id, "no timing record from " + label + " " + area +
                            " foreground=" + WindowProbe.ForegroundInfo() +
                            " sampleForeground=" + (Native.GetForegroundWindow() == window.Handle) +
                            " timingLines=" + driver.CountTimingLines());
                        return;
                    }
                    var failure = ValidateRecord("word", "monitor", record, focusKept);
                    if (failure == null)
                    {
                        var popup = WindowProbe.FindVisibleHandle(driver.ProcessId, PopupTitle);
                        var overlay = WindowProbe.FindVisibleHandle(driver.ProcessId, OverlayTitle);
                        if (popup == IntPtr.Zero || overlay != IntPtr.Zero)
                            failure = "single-word route showed" +
                                      " popup=" + (popup != IntPtr.Zero) + " overlay=" + (overlay != IntPtr.Zero);
                    }
                    InputSim.Escape();
                    if (failure != null)
                        failure += " foreground=" + WindowProbe.ForegroundInfo();
                    result.Check(failure == null, id,
                        label + " " + area + " captured, ocr='monitor', focus kept",
                        label + " " + area + " failed: " + failure);
                }
            }
            catch (Exception ex)
            {
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void CheckEscCancel(BenchResult result, AppDriver driver)
        {
            const string id = "workflow/esc_cancel";
            try
            {
                using (var image = SyntheticSamples.Render("cancel sample"))
                using (var window = new ForegroundSample(image))
                {
                    window.ShowAndActivate();
                    var before = driver.CountTimingLines();
                    InputSim.HotkeyAltZ();
                    Thread.Sleep(400);
                    // Esc must land while the marquee is still held; releasing first would confirm the lookup.
                    InputSim.BeginDragWithoutRelease(window.ScreenRect, 3);
                    Thread.Sleep(150);
                    InputSim.Escape();
                    Thread.Sleep(100);
                    InputSim.ReleaseMouseLeft();
                    Thread.Sleep(1000);
                    var after = driver.CountTimingLines();
                    result.Check(after <= before, id,
                        "Esc closed the overlay without a lookup record",
                        "timing.jsonl grew " + before + " -> " + after + " despite Esc cancel");
                }
            }
            catch (Exception ex)
            {
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void CheckShiftSentence(BenchResult result, AppDriver driver)
        {
            const string id = "workflow/shift_sentence";
            const string truth = "anchor";
            try
            {
                using (var image = SyntheticSamples.Render(truth))
                using (var window = new ForegroundSample(image))
                {
                    window.ShowAndActivate();
                    var foreground = Native.GetForegroundWindow();
                    var selection = Shrink(window.ScreenRect, 3);
                    var fromLine = driver.CountTimingLines();
                    InputSim.HotkeyAltZ(true);
                    Thread.Sleep(400);
                    InputSim.Drag(window.ScreenRect, 3);

                    Dictionary<string, object> record;
                    var got = driver.WaitTimingAfter(fromLine, out record, 15000);
                    var overlay = WindowProbe.WaitVisibleHandle(driver.ProcessId, OverlayTitle, got ? 3000 : 0);
                    var rect = WindowProbe.RectOf(overlay);
                    var popupVisible = StillVisible(driver.ProcessId, PopupTitle, 600);
                    var focusKept = Native.GetForegroundWindow() == foreground;
                    var kind = got ? Str(record, "kind") : "";
                    object okValue;
                    var ok = got && record.TryGetValue("ok", out okValue) && okValue is bool && (bool)okValue;
                    var textOk = got && TextMatch.WordOk(truth, Str(record, "text"));
                    var placed = rect.HasValue && OverlayCovers(rect.Value, selection);
                    var noActivate = WindowProbe.HasExStyle(overlay, WindowProbe.WsExNoActivate);

                    InputSim.Escape();
                    var closed = overlay == IntPtr.Zero || WindowProbe.WaitGone(driver.ProcessId, OverlayTitle, 1500);
                    result.Check(ok && kind == "sentence" && textOk && overlay != IntPtr.Zero && !popupVisible &&
                                 placed && noActivate && focusKept && closed, id,
                        "Shift+Alt+Z on a single word forced the sentence route into '" + OverlayTitle +
                        "' (kind=sentence, in place, no activation, focus kept, Esc closed)",
                        "ok=" + ok + " kind=" + kind + " textOk=" + textOk + " overlay=" + (overlay != IntPtr.Zero) +
                        " popupVisible=" + popupVisible + " placed=" + placed + " noActivate=" + noActivate +
                        " focusKept=" + focusKept + " escClosed=" + closed +
                        " windows=" + WindowProbe.TitlesText(driver.ProcessId));
                }
            }
            catch (Exception ex)
            {
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                CloseCards(driver.ProcessId);
            }
        }

        private static void CheckWordRoute(BenchResult result, AppDriver driver)
        {
            const string id = "workflow/word_route";
            const string truth = "candle";
            try
            {
                using (var image = SyntheticSamples.Render(truth))
                using (var window = new ForegroundSample(image))
                {
                    window.ShowAndActivate();
                    var foreground = Native.GetForegroundWindow();
                    var fromLine = driver.CountTimingLines();
                    InputSim.HotkeyAltZ();
                    Thread.Sleep(400);
                    InputSim.Drag(window.ScreenRect, 3);

                    Dictionary<string, object> record;
                    var got = driver.WaitTimingAfter(fromLine, out record, 15000);
                    var popup = WindowProbe.WaitVisibleHandle(driver.ProcessId, PopupTitle, got ? 3000 : 0);
                    var overlayVisible = StillVisible(driver.ProcessId, OverlayTitle, 600);
                    var focusKept = Native.GetForegroundWindow() == foreground;
                    var kind = got ? Str(record, "kind") : "";
                    object okValue;
                    var ok = got && record.TryGetValue("ok", out okValue) && okValue is bool && (bool)okValue;
                    var textOk = got && TextMatch.WordOk(truth, Str(record, "text"));

                    InputSim.Escape();
                    var closed = popup == IntPtr.Zero || WindowProbe.WaitGone(driver.ProcessId, PopupTitle, 1500);
                    result.Check(ok && kind == "word" && textOk && popup != IntPtr.Zero && !overlayVisible &&
                                 focusKept && closed, id,
                        "Alt+Z on a single word opened the dictionary card '" + PopupTitle +
                        "' (kind=word, focus kept, Esc closed)",
                        "ok=" + ok + " kind=" + kind + " textOk=" + textOk + " popup=" + (popup != IntPtr.Zero) +
                        " overlayVisible=" + overlayVisible + " focusKept=" + focusKept + " escClosed=" + closed +
                        " windows=" + WindowProbe.TitlesText(driver.ProcessId));
                }
            }
            catch (Exception ex)
            {
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                CloseCards(driver.ProcessId);
            }
        }

        private static void CheckPhraseRoute(BenchResult result, AppDriver driver)
        {
            const string id = "workflow/phrase_route";
            const string truth = "red apple";
            try
            {
                using (var image = SyntheticSamples.Render(truth))
                using (var window = new ForegroundSample(image))
                {
                    window.ShowAndActivate();
                    var foreground = Native.GetForegroundWindow();
                    var selection = Shrink(window.ScreenRect, 3);
                    var fromLine = driver.CountTimingLines();
                    InputSim.HotkeyAltZ();
                    Thread.Sleep(400);
                    InputSim.Drag(window.ScreenRect, 3);

                    Dictionary<string, object> record;
                    var got = driver.WaitTimingAfter(fromLine, out record, 15000);
                    var overlay = WindowProbe.WaitVisibleHandle(driver.ProcessId, OverlayTitle, got ? 3000 : 0);
                    var rect = WindowProbe.RectOf(overlay);
                    var popupVisible = StillVisible(driver.ProcessId, PopupTitle, 600);
                    var focusKept = Native.GetForegroundWindow() == foreground;
                    var kind = got ? Str(record, "kind") : "";
                    var text = got ? Str(record, "text") : "";
                    var placed = rect.HasValue && OverlayCovers(rect.Value, selection);
                    var noActivate = WindowProbe.HasExStyle(overlay, WindowProbe.WsExNoActivate);

                    InputSim.Escape();
                    var closed = overlay == IntPtr.Zero || WindowProbe.WaitGone(driver.ProcessId, OverlayTitle, 1500);
                    result.Check(!string.IsNullOrEmpty(text) && kind == "sentence" && overlay != IntPtr.Zero &&
                                 !popupVisible && placed && noActivate && focusKept && closed, id,
                        "a multi-word phrase opened the in-place overlay '" + OverlayTitle +
                        "' (kind=sentence, in place, no activation, focus kept, Esc closed)",
                        "kind=" + kind + " text='" + text + "' overlay=" + (overlay != IntPtr.Zero) +
                        " popupVisible=" + popupVisible + " placed=" + placed + " noActivate=" + noActivate +
                        " focusKept=" + focusKept + " escClosed=" + closed +
                        " windows=" + WindowProbe.TitlesText(driver.ProcessId));
                }
            }
            catch (Exception ex)
            {
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                CloseCards(driver.ProcessId);
            }
        }

        private static void CheckSentenceOverlay(BenchResult result, AppDriver driver)
        {
            const string routeId = "workflow/overlay_route";
            const string manualId = "workflow/overlay_manual";
            const string keysId = "workflow/overlay_keys";
            const string escId = "workflow/overlay_esc";
            var truth = SyntheticSamples.Sentences[0];
            IDataObject savedData = null;
            var savedText = "";
            var backupKnown = false;
            var backupWasEmpty = false;
            // The clipboard is only touched by the sentinel write below; ownedClipboardSeq is the
            // sequence number that write (or the overlay's C copy) left behind.
            var clipboardMutated = false;
            var ownedClipboardSeq = 0u;
            var routeChecked = false;
            try
            {
                using (var image = SyntheticSamples.Render(truth))
                // Non-topmost source: the topmost overlay must stay above it when either is raised.
                using (var window = new ForegroundSample(image, new Point(180, 180), false))
                {
                    window.ShowAndActivate();
                    var foreground = Native.GetForegroundWindow();
                    var selection = Shrink(window.ScreenRect, 3);
                    var fromLine = driver.CountTimingLines();
                    InputSim.HotkeyAltZ();
                    Thread.Sleep(400);
                    InputSim.Drag(window.ScreenRect, 3);

                    Dictionary<string, object> record;
                    var got = driver.WaitTimingAfter(fromLine, out record, 15000);
                    var overlay = WindowProbe.WaitVisibleHandle(driver.ProcessId, OverlayTitle, got ? 3000 : 0);
                    var rect = WindowProbe.RectOf(overlay);
                    var popupVisible = StillVisible(driver.ProcessId, PopupTitle, 600);
                    var focusKept = Native.GetForegroundWindow() == foreground;
                    var kind = got ? Str(record, "kind") : "";
                    object okValue;
                    var ok = got && record.TryGetValue("ok", out okValue) && okValue is bool && (bool)okValue;
                    var textOk = got && TextMatch.SentenceOk(truth, Str(record, "text"));
                    var placed = rect.HasValue && OverlayCovers(rect.Value, selection);
                    var noActivate = WindowProbe.HasExStyle(overlay, WindowProbe.WsExNoActivate);
                    var imageOffset = rect.HasValue ? OverlayImageOffset(rect.Value, selection) : Point.Empty;

                    result.Check(ok && kind == "sentence" && textOk && overlay != IntPtr.Zero && !popupVisible &&
                                 placed && noActivate && focusKept, routeId,
                        "multi-word capture opened the in-place overlay '" + OverlayTitle +
                        "' over the selection (kind=sentence, no activation, focus kept)",
                        "ok=" + ok + " kind=" + kind + " textOk=" + textOk + " overlay=" + (overlay != IntPtr.Zero) +
                        " popupVisible=" + popupVisible + " placed=" + placed + " noActivate=" + noActivate +
                        " focusKept=" + focusKept + " windows=" + WindowProbe.TitlesText(driver.ProcessId));
                    routeChecked = true;
                    if (overlay == IntPtr.Zero)
                    {
                        result.Skip(manualId, "overlay not visible; manual non-modal checks need it");
                        result.Skip(keysId, "overlay not visible; Tab/C checks need it");
                        result.Skip(escId, "overlay not visible; Esc check needs it");
                        return;
                    }

                    // Manual, non-modal: clicking and dragging the overlay must not activate it or hide it.
                    Thread.Sleep(200);
                    var current = WindowProbe.RectOf(overlay) ?? rect.Value;
                    var center = new Point(current.Left + current.Width / 2, current.Top + current.Height / 2);
                    InputSim.ClickAt(center.X, center.Y);
                    Thread.Sleep(150);
                    var clickFocus = Native.GetForegroundWindow() == foreground;
                    var clickVisible = WindowProbe.FindVisibleHandle(driver.ProcessId, OverlayTitle) == overlay;

                    var dragStart = WindowProbe.RectOf(overlay) ?? current;
                    InputSim.DragBy(center.X, center.Y, 60, 40);
                    Thread.Sleep(200);
                    var dragFocus = Native.GetForegroundWindow() == foreground;
                    var dragged = WindowProbe.RectOf(overlay);
                    var moved = dragged.HasValue &&
                                (Math.Abs(dragged.Value.Left - dragStart.Left) >= 30 ||
                                 Math.Abs(dragged.Value.Top - dragStart.Top) >= 30);
                    var dragVisible = WindowProbe.FindVisibleHandle(driver.ProcessId, OverlayTitle) == overlay;
                    var outside = PickOutsidePoint(window.ScreenRect, dragged ?? dragStart);
                    InputSim.ClickAt(outside.X, outside.Y);
                    var outsideKept = WaitVisibleFor(driver.ProcessId, OverlayTitle, 600);
                    var outsideFocus = Native.GetForegroundWindow() == foreground;

                    // Foreground switch keeps it; Tab/C/Esc must pass through to the other app.
                    var switchFocus = false;
                    var switchKept = false;
                    var passTab = false;
                    var passC = false;
                    var passEsc = false;
                    using (var other = new ForegroundSample(image, new Point(8, 8), false))
                    {
                        other.TrackKeys = true;
                        other.ShowAndActivate();
                        switchFocus = WindowProbe.IsForeground(other.Handle);
                        switchKept = WaitVisibleFor(driver.ProcessId, OverlayTitle, 600);
                        InputSim.Key(0x09);
                        InputSim.Key(0x43);
                        InputSim.Key(0x1B);
                        Pump(500);
                        passTab = other.ReceivedKeys.Contains(0x09);
                        passC = other.ReceivedKeys.Contains(0x43);
                        passEsc = other.ReceivedKeys.Contains(0x1B);
                    }

                    result.Check(clickFocus && clickVisible && dragFocus && moved && dragVisible &&
                                 outsideKept && outsideFocus && switchFocus && switchKept &&
                                 passTab && passC && passEsc, manualId,
                        "overlay stayed visible through outside click, drag and foreground switch without focus loss; " +
                        "Tab/C/Esc passed through to the other app",
                        "clickFocus=" + clickFocus + " clickVisible=" + clickVisible + " dragFocus=" + dragFocus +
                        " moved=" + moved + " dragVisible=" + dragVisible + " outsideKept=" + outsideKept +
                        " outsideFocus=" + outsideFocus + " switchFocus=" + switchFocus + " switchKept=" + switchKept +
                        " passTab=" + passTab + " passC=" + passC + " passEsc=" + passEsc);

                    // Back to the source window; activation must not raise it over the topmost overlay.
                    for (var attempt = 0; attempt < 3 && !WindowProbe.IsForeground(window.Handle); attempt++)
                    {
                        WindowProbe.ForceForeground(window.Handle);
                        Pump(150);
                    }
                    var sourceBack = WindowProbe.IsForeground(window.Handle);
                    var stillOpen = WindowProbe.FindVisibleHandle(driver.ProcessId, OverlayTitle) != IntPtr.Zero;

                    // Modified chords belong to the focused app: the overlay hook owns only
                    // unmodified Tab/C/Esc, so Ctrl+C and Shift+Tab must reach the source window.
                    window.TrackKeys = true;
                    window.ReceivedKeys.Clear();
                    InputSim.Chord(0x11, 0x43); // Ctrl+C
                    InputSim.Chord(0x10, 0x09); // Shift+Tab
                    Pump(400);
                    var passCtrlC = window.ReceivedKeys.Contains(0x43);
                    var passShiftTab = window.ReceivedKeys.Contains(0x09);
                    result.Check(passCtrlC && passShiftTab, "workflow/overlay_modifier_keys",
                        "Ctrl+C and Shift+Tab reached the focused source window instead of being swallowed by the overlay hook",
                        "ctrlC=" + passCtrlC + " shiftTab=" + passShiftTab +
                        " received=" + window.ReceivedKeys.Count);

                    var toggleA = false;
                    var toggleB = false;
                    var copyOk = false;
                    var copyFocus = false;
                    var copyVisible = false;
                    var sentinelReady = false;
                    var copied = "";
                    var copyLength = 0;
                    if (!ok)
                    {
                        result.Skip(keysId, "lookup failed (ok=false); Tab/C need a translated overlay");
                    }
                    else
                    {
                        // Hash the cropped image band only: the toolbar repaints its pressed
                        // button on every Tab and must not be able to pass this check alone.
                        var live = WindowProbe.RectOf(overlay) ?? current;
                        var imageBand = ImageBand(live, selection, imageOffset);
                        Thread.Sleep(200);
                        var translatedHash = ScreenHash(imageBand);
                        InputSim.Key(0x09); // Tab: original
                        toggleA = WaitScreenChange(imageBand, translatedHash, 1500);
                        InputSim.Key(0x09); // Tab: translated
                        // The second Tab must restore those exact pixels, not merely repaint.
                        toggleB = WaitScreenHash(imageBand, translatedHash, 1500);

                        copyFocus = Native.GetForegroundWindow() == foreground;
                        copyVisible = WindowProbe.FindVisibleHandle(driver.ProcessId, OverlayTitle) != IntPtr.Zero;
                        // Backup immediately before the write, so a long screenshot/OCR phase
                        // cannot make the restore put back a stale clipboard.
                        backupKnown = TryBackupClipboard(out savedData, out savedText, out backupWasEmpty);
                        if (!backupKnown)
                        {
                            result.Skip(keysId, "clipboard could not be backed up; refusing to overwrite it for the C copy check");
                        }
                        else
                        {
                            var sentinel = "screendict-bench-clipboard-" + Guid.NewGuid().ToString("N");
                            // A refused sentinel write would leave the caller's own text in place,
                            // so the C check fails instead of reading that as a successful copy.
                            clipboardMutated = true;
                            sentinelReady = TrySetClipboardText(sentinel) && ReadClipboardText() == sentinel;
                            if (sentinelReady)
                            {
                                ownedClipboardSeq = GetClipboardSequenceNumber();
                                var writeSeq = ownedClipboardSeq;
                                InputSim.Key(0x43); // C: copy all translations
                                // WaitClipboardText advances ownedClipboardSeq when the overlay's
                                // own copy lands, so the finally block still recognises it as ours.
                                copied = WaitClipboardText(sentinel, 2000, ref ownedClipboardSeq);
                                // Never log the clipboard text itself: the length and the flags below
                                // are enough to diagnose a missing copy.
                                copyOk = copied != null && copied.Length > 0 && copied != sentinel &&
                                         ownedClipboardSeq != writeSeq &&
                                         !string.Equals(copied.Trim(), truth.Trim(), StringComparison.OrdinalIgnoreCase);
                                copyLength = copyOk ? copied.Length : 0;
                            }

                            result.Check(sourceBack && stillOpen && toggleA && toggleB && copyOk && copyFocus &&
                                         copyVisible, keysId,
                                "Tab toggled original/translated, the second Tab restored the translated pixels, " +
                                "and C copied " + copyLength + " characters without closing the overlay or losing focus",
                                "sourceBack=" + sourceBack + " stillOpen=" + stillOpen + " toggleA=" + toggleA +
                                " toggleB=" + toggleB + " copyOk=" + copyOk + " copyChars=" + copyLength +
                                " sentinelReady=" + sentinelReady + " copyFocus=" + copyFocus +
                                " copyVisible=" + copyVisible);
                        }
                    }

                    // Esc from the source window closes it.
                    var escForeground = Native.GetForegroundWindow() == foreground;
                    InputSim.Escape();
                    var closed = WindowProbe.WaitGone(driver.ProcessId, OverlayTitle, 2000);
                    var escFocus = Native.GetForegroundWindow() == foreground;
                    result.Check(escForeground && closed && escFocus, escId,
                        "Esc over the source window closed the overlay and kept focus",
                        "escForeground=" + escForeground + " closed=" + closed + " escFocus=" + escFocus);
                }
            }
            catch (Exception ex)
            {
                result.Fail(routeChecked ? manualId : routeId, ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                // A thrown check must not leave a manual overlay on screen for the next workflow step.
                CloseCards(driver.ProcessId);
                // Restore only our own sentinel: a skipped C test, a failed write, or a clipboard
                // another app changed in the meantime must be left exactly as it is.
                if (clipboardMutated && GetClipboardSequenceNumber() == ownedClipboardSeq)
                    RestoreClipboard(backupKnown, backupWasEmpty, savedData, savedText);
            }
        }

        // ---- quick launcher (Alt+Q) --------------------------------------------------------------

        /// <summary>Height a rendered card adds over the hint row; smaller differences are layout noise.</summary>
        private const int QuickCardGrowth = 20;

        private static int HeightOrZero(Rectangle? rect)
        {
            return rect.HasValue ? rect.Value.Height : 0;
        }

        /// <summary>Foregrounds the sample window, presses Alt+Q and waits for one launcher window.</summary>
        /// <remarks>
        /// Returns <see cref="IntPtr.Zero"/> with <paramref name="problem"/> set when the bench itself
        /// could not raise its sample: the app then remembers another source window and the Esc check
        /// would blame the app for a bench problem.
        /// </remarks>
        private static IntPtr OpenQuickLauncher(AppDriver driver, ForegroundSample source, out string problem)
        {
            problem = null;
            source.ShowAndActivate();
            if (!WindowProbe.IsForeground(source.Handle))
            {
                problem = "bench could not foreground its sample window: " + WindowProbe.ForegroundInfo();
                return IntPtr.Zero;
            }
            // The launcher takes the foreground itself, so the app needs permission for that.
            Native.AllowSetForegroundWindow((int)driver.ProcessId);
            InputSim.HotkeyAltQ();
            return WindowProbe.WaitVisibleHandle(driver.ProcessId, PopupTitle, 5000);
        }

        /// <summary>Waits for the launcher to grow past its hint row, which only a rendered card does.</summary>
        private static bool WaitCardGrowth(IntPtr launcher, Rectangle? hintRect, int timeoutMs)
        {
            if (!hintRect.HasValue) return false;
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                var rect = WindowProbe.RectOf(launcher);
                if (rect.HasValue && rect.Value.Height > hintRect.Value.Height + QuickCardGrowth) return true;
                WindowProbe.PumpSleep(50);
            }
            return false;
        }

        /// <summary>Skips every launcher check that needs a working Alt+Q open.</summary>
        private static void SkipQuickRest(BenchResult result, string reason)
        {
            result.Skip("workflow/quick_single_char", reason);
            result.Skip("workflow/quick_inline", reason);
            result.Skip("workflow/quick_cjk", reason);
            result.Skip("workflow/quick_esc_restore", reason);
            result.Skip("workflow/quick_light_dismiss", reason);
            result.Skip("workflow/quick_drag", reason);
        }

        /// <summary>
        /// The quick launcher draws its card in its own window, so a lookup must never add a second
        /// card window, and only Esc may hand the foreground back to the window Alt+Q was pressed on.
        /// </summary>
        private static void CheckQuickLauncher(BenchResult result, AppDriver driver)
        {
            try
            {
                using (var image = SyntheticSamples.Render("candle"))
                using (var source = new ForegroundSample(image))
                using (var other = new ForegroundSample(image, new Point(40, 40)))
                {
                    var sourceWindow = source.Handle;
                    string openProblem;
                    var launcher = OpenQuickLauncher(driver, source, out openProblem);
                    var input = WindowProbe.FindChildByClass(launcher, "EDIT");
                    var windows = WindowProbe.CountVisible(driver.ProcessId, PopupTitle);
                    var activating = launcher != IntPtr.Zero &&
                                     !WindowProbe.HasExStyle(launcher, WindowProbe.WsExNoActivate);
                    var focused = launcher != IntPtr.Zero && WindowProbe.WaitForeground(launcher, 1500);
                    result.Check(launcher != IntPtr.Zero && windows == 1 && input != IntPtr.Zero &&
                                 activating && focused, "workflow/quick_open",
                        "Alt+Q opened one activating launcher window with an input box",
                        (openProblem != null ? openProblem + "; " : "") +
                        "launcher=" + (launcher != IntPtr.Zero) + " count=" + windows + " input=" +
                        (input != IntPtr.Zero) + " activating=" + activating + " foreground=" + focused +
                        " titles=" + WindowProbe.TitlesText(driver.ProcessId));

                    if (launcher == IntPtr.Zero || input == IntPtr.Zero)
                    {
                        SkipQuickRest(result, openProblem ??
                            "Alt+Q did not open a launcher window with an input box");
                        return;
                    }

                    // One ASCII character stays under the auto-lookup threshold; only Enter may act.
                    // Characters go straight into the edit box: the desktop's IME is irrelevant here.
                    var hintHeight = WindowProbe.RectOf(launcher);
                    InputSim.PostText(input, "c");
                    WindowProbe.PumpSleep(1200);
                    var typed = WindowProbe.TextOf(input);
                    var singleHeight = WindowProbe.RectOf(launcher);
                    var singleOk = hintHeight.HasValue && singleHeight.HasValue &&
                                   singleHeight.Value.Height <= hintHeight.Value.Height + QuickCardGrowth &&
                                   string.Equals(typed, "c", StringComparison.OrdinalIgnoreCase);
                    result.Check(singleOk, "workflow/quick_single_char",
                        "one ASCII character left the launcher on its hint row",
                        "text='" + typed + "' height=" + HeightOrZero(hintHeight) + "->" +
                        HeightOrZero(singleHeight) + " foreground=" + WindowProbe.IsForeground(launcher));

                    // The second character crosses the threshold: the card must land in this window.
                    var fromLine = driver.CountTimingLines();
                    InputSim.PostText(input, "andle");
                    var grew = WaitCardGrowth(launcher, hintHeight, 8000);
                    // WaitTimingAfter only returns once FirstResultPainted fired, so a record proves the
                    // card settled; offline runs settle on the error card, which paints the same way.
                    Dictionary<string, object> record;
                    var settled = driver.WaitTimingAfter(fromLine, out record, 8000);
                    var recordChars = record == null ? -1 : (int)Num(record, "chars");
                    var recordOk = record == null ? "<missing>" : Str(record, "ok");
                    var recordText = record == null ? "<missing>" : Str(record, "text");
                    var query = WindowProbe.TextOf(input);
                    var inline = grew && settled &&
                                 WindowProbe.FindVisibleHandle(driver.ProcessId, PopupTitle) == launcher &&
                                 WindowProbe.CountVisible(driver.ProcessId, PopupTitle) == 1;
                    // A repeat Alt+Q on the open card must keep the same window, query and foreground.
                    InputSim.HotkeyAltQ();
                    var sameWindow = WindowProbe.WaitVisibleHandle(driver.ProcessId, PopupTitle, 3000) == launcher;
                    var repeatForeground = WindowProbe.WaitForeground(launcher, 1500);
                    var repeatSingle = WindowProbe.CountVisible(driver.ProcessId, PopupTitle) == 1;
                    var repeatQuery = WindowProbe.TextOf(input);
                    // Enter re-runs the same lookup in place instead of closing the launcher.
                    var beforeEnterLine = driver.CountTimingLines();
                    InputSim.Enter();
                    Dictionary<string, object> enterRecord;
                    var enterSettled = driver.WaitTimingAfter(beforeEnterLine, out enterRecord, 8000);
                    var enterChars = enterRecord == null ? -1 : (int)Num(enterRecord, "chars");
                    var enterText = enterRecord == null ? "<missing>" : Str(enterRecord, "text");
                    var keptAfterEnter = WindowProbe.FindVisibleHandle(driver.ProcessId, PopupTitle) == launcher &&
                                         WindowProbe.CountVisible(driver.ProcessId, PopupTitle) == 1;
                    result.Check(inline && keptAfterEnter && enterSettled &&
                                 enterChars == 6 && string.IsNullOrEmpty(enterText) &&
                                 string.Equals(query, "candle", StringComparison.OrdinalIgnoreCase) &&
                                 recordChars == 6 && string.IsNullOrEmpty(recordText) &&
                                 sameWindow && repeatSingle && repeatForeground &&
                                 string.Equals(repeatQuery, "candle", StringComparison.OrdinalIgnoreCase),
                        "workflow/quick_inline",
                        "the typed card settled in the launcher window, a repeat Alt+Q kept it, and Enter reran the lookup there",
                        "grew=" + grew + " settled=" + settled + " ok=" + recordOk + " chars=" +
                        recordChars + " text='" + recordText + "' query='" + query + "' inline=" + inline +
                        " sameWindow=" + sameWindow + " repeatSingle=" + repeatSingle + " repeatForeground=" +
                        repeatForeground + " repeatQuery='" + repeatQuery + "' afterEnter=" +
                        keptAfterEnter + " enterSettled=" + enterSettled + " enterChars=" + enterChars +
                        " enterText='" + enterText + "' titles=" + WindowProbe.TitlesText(driver.ProcessId));

                    // Pressing the header outside the query box drags the launcher; a later
                    // relayout must keep the dragged position instead of centering it again.
                    var dragStart = WindowProbe.RectOf(launcher);
                    if (dragStart.HasValue)
                    {
                        InputSim.DragBy(dragStart.Value.Left + 20, dragStart.Value.Top + 30, 60, 40);
                    }
                    var afterDrag = dragStart.HasValue ? WindowProbe.RectOf(launcher) : null;
                    var dragMoved = dragStart.HasValue && afterDrag.HasValue &&
                                    (Math.Abs(afterDrag.Value.Left - dragStart.Value.Left) >= 30 ||
                                     Math.Abs(afterDrag.Value.Top - dragStart.Value.Top) >= 30);
                    var dragVisible = WindowProbe.FindVisibleHandle(driver.ProcessId, PopupTitle) == launcher;
                    var dragForeground = WindowProbe.IsForeground(launcher);

                    Rectangle? afterRelayout = null;
                    var dragSettled = false;
                    if (afterDrag.HasValue)
                    {
                        var dragLine = driver.CountTimingLines();
                        InputSim.Enter();
                        dragSettled = driver.WaitTimingAfter(dragLine, out _, 8000);
                        afterRelayout = WindowProbe.RectOf(launcher);
                    }
                    var dragKept = afterRelayout.HasValue && afterDrag.HasValue &&
                                   Math.Abs(afterRelayout.Value.Left - afterDrag.Value.Left) <= 4;
                    result.Check(dragMoved && dragVisible && dragForeground && dragSettled && dragKept,
                        "workflow/quick_drag",
                        "dragging the header moved the launcher and the next lookup kept its dragged position",
                        "start=" + dragStart + " afterDrag=" + afterDrag + " moved=" + dragMoved +
                        " visible=" + dragVisible + " foreground=" + dragForeground + " settled=" +
                        dragSettled + " afterRelayout=" + afterRelayout + " kept=" + dragKept);

                    // Esc is the explicit close: hide the launcher and hand the foreground back.
                    InputSim.Escape();
                    var hid = WindowProbe.WaitGone(driver.ProcessId, PopupTitle, 2000);
                    var restored = WindowProbe.WaitForeground(sourceWindow, 2000);
                    result.Check(hid && restored, "workflow/quick_esc_restore",
                        "Esc hid the launcher and restored the window Alt+Q was pressed on",
                        "hid=" + hid + " restored=" + restored + " foreground=" +
                        WindowProbe.ForegroundInfo());

                    // Let Win32 focus and hotkey state settle before the bench asks for a reopen.
                    WindowProbe.PumpSleep(150);

                    // A single CJK character is a whole query, so it must start the lookup alone.
                    string reopenProblem;
                    launcher = OpenQuickLauncher(driver, source, out reopenProblem);
                    input = WindowProbe.FindChildByClass(launcher, "EDIT");
                    var cjkHint = WindowProbe.RectOf(launcher);
                    if (launcher == IntPtr.Zero || input == IntPtr.Zero || !cjkHint.HasValue)
                    {
                        var reason = reopenProblem ??
                                     "launcher did not reopen with an input box after Esc";
                        // Only a bench foreground failure is SKIP; a real reopen failure is the app's.
                        if (reopenProblem != null) result.Skip("workflow/quick_drag_saved", reason);
                        else result.Fail("workflow/quick_drag_saved", reason);
                        if (reopenProblem != null) result.Skip("workflow/quick_cjk", reason);
                        else result.Fail("workflow/quick_cjk", reason);
                        result.Skip("workflow/quick_light_dismiss", reason);
                        return;
                    }

                    // Reopening after Esc keeps the dragged spot and persists it into settings.json.
                    var settingsPath = Path.Combine(driver.DataDir, "settings.json");
                    AppSettings savedSettings = null;
                    var saveDeadline = Environment.TickCount + 2000;
                    while (Environment.TickCount - saveDeadline < 0)
                    {
                        if (File.Exists(settingsPath))
                        {
                            var loaded = new SettingsFile(settingsPath).Load();
                            if (loaded.QuickLauncherX.HasValue && loaded.QuickLauncherY.HasValue)
                            {
                                savedSettings = loaded;
                                break;
                            }
                        }
                        Thread.Sleep(50);
                    }
                    var reopenKept = afterDrag.HasValue &&
                                     Math.Abs(cjkHint.Value.Left - afterDrag.Value.Left) <= 4 &&
                                     Math.Abs(cjkHint.Value.Top - afterDrag.Value.Top) <= 4;
                    var persistedKept = afterDrag.HasValue && savedSettings != null &&
                                        savedSettings.QuickLauncherX.HasValue && savedSettings.QuickLauncherY.HasValue &&
                                        Math.Abs(savedSettings.QuickLauncherX.Value - afterDrag.Value.Left) <= 4 &&
                                        Math.Abs(savedSettings.QuickLauncherY.Value - afterDrag.Value.Top) <= 4;
                    result.Check(reopenKept && persistedKept, "workflow/quick_drag_saved",
                        "reopening after Esc kept the dragged position and saved it to settings.json",
                        "afterDrag=" + afterDrag + " reopen=" + cjkHint + " saved=" +
                        (savedSettings == null ? "<none>" : savedSettings.QuickLauncherX + "," + savedSettings.QuickLauncherY));

                    InputSim.PostChar(input, '\u4e2d');
                    var cjkGrew = WaitCardGrowth(launcher, cjkHint, 8000);
                    var cjkInline = WindowProbe.FindVisibleHandle(driver.ProcessId, PopupTitle) == launcher &&
                                    WindowProbe.CountVisible(driver.ProcessId, PopupTitle) == 1;
                    result.Check(cjkGrew && cjkInline, "workflow/quick_cjk",
                        "one CJK character started a lookup in the launcher window",
                        "grew=" + cjkGrew + " inline=" + cjkInline + " text='" +
                        WindowProbe.TextOf(input) + "' titles=" + WindowProbe.TitlesText(driver.ProcessId));

                    // Activating another window is a light dismiss: the foreground stays there.
                    other.Show();
                    if (!WindowProbe.ForceForeground(other.Handle))
                    {
                        result.Skip("workflow/quick_light_dismiss",
                            "bench could not activate a second window: " + WindowProbe.ForegroundInfo());
                        return;
                    }
                    var dismissed = WindowProbe.WaitGone(driver.ProcessId, PopupTitle, 2000);
                    var stayed = WindowProbe.WaitForeground(other.Handle, 1000);
                    result.Check(dismissed && stayed, "workflow/quick_light_dismiss",
                        "activating another window dismissed the launcher and left that window in front",
                        "dismissed=" + dismissed + " foregroundKept=" + stayed + " foreground=" +
                        WindowProbe.ForegroundInfo());
                }
            }
            finally
            {
                CloseCards(driver.ProcessId);
            }
        }

        private static void CheckShortcutsAndSave(BenchResult result, AppDriver driver, bool online)
        {
            const string id = "workflow/shortcuts";
            var vocabPath = Path.Combine(driver.DataDir, "vocab.json");
            try
            {
                var beforeCount = 0;
                if (File.Exists(vocabPath))
                {
                    var existing = new JsonStore(vocabPath);
                    existing.Load();
                    beforeCount = existing.Count;
                }

                string savedWord = null;
                using (var image = SyntheticSamples.Render("harbor"))
                using (var window = new ForegroundSample(image))
                {
                    window.ShowAndActivate();
                    var foreground = Native.GetForegroundWindow();
                    var fromLine = driver.CountTimingLines();
                    InputSim.HotkeyAltZ();
                    Thread.Sleep(400);
                    InputSim.Drag(window.ScreenRect, 3);
                    Dictionary<string, object> record;
                    if (!driver.WaitTimingAfter(fromLine, out record, 15000))
                    {
                        result.Fail(id, "no lookup record for the shortcut sample");
                        SkipRest(result, "no lookup record for the shortcut sample");
                        InputSim.Escape();
                        return;
                    }
                    savedWord = Str(record, "text");
                    InputSim.Key(0x53); // S: save
                    Thread.Sleep(400);

                    if (!online)
                    {
                        result.Skip("workflow/audio_key", "network offline; dictionary audio requires the network");
                    }
                    else
                    {
                        ClearAudioCache(savedWord);
                        InputSim.Key(0x50); // P: play audio
                        var mp3 = WaitAudioFile(savedWord, 2000);
                        result.Check(mp3 != null, "workflow/audio_key",
                            "P produced " + (mp3 == null ? 0 : new FileInfo(mp3).Length) + " byte mp3 for '" + savedWord + "'",
                            "no mp3 >100 bytes for '" + savedWord + "' within 2s");
                    }

                    var compact = WindowProbe.FindVisible(driver.ProcessId, PopupTitle);
                    if (!compact.HasValue)
                    {
                        result.Fail("workflow/expand_collapse", "popup window not visible for the height probe");
                    }
                    else
                    {
                        InputSim.Key(0x27); // Right: expand
                        var expanded = WaitHeight(driver.ProcessId, compact.Value.Height, true, 1000);
                        InputSim.Key(0x25); // Left: collapse
                        var collapsed = expanded.HasValue
                            ? WaitHeight(driver.ProcessId, expanded.Value, false, 1000)
                            : null;
                        result.Check(expanded.HasValue && collapsed.HasValue &&
                                     Math.Abs(collapsed.Value - compact.Value.Height) <= 2,
                            "workflow/expand_collapse",
                            "height " + compact.Value.Height + " -> " + HeightText(expanded) + " -> " + HeightText(collapsed),
                            "height " + compact.Value.Height + " -> " + HeightText(expanded) + " -> " + HeightText(collapsed) +
                            " (Right must grow, Left must return)");
                    }

                    var popup = WindowProbe.FindVisible(driver.ProcessId, PopupTitle);
                    if (!popup.HasValue)
                    {
                        result.Fail("workflow/outside_click", "popup window not visible for the outside-click probe");
                    }
                    else
                    {
                        // Manual non-modal contract: neither an outside click nor a foreground
                        // switch hides the card; only Esc on the bound source window or the
                        // close button does.
                        var point = PickOutsidePoint(window.ScreenRect, popup.Value);
                        InputSim.ClickAt(point.X, point.Y);
                        var clickKept = WaitVisibleFor(driver.ProcessId, PopupTitle, 600);
                        var focusKept = Native.GetForegroundWindow() == foreground;

                        bool switchFocus, switchKept;
                        using (var other = new ForegroundSample(image, new Point(8, 8)))
                        {
                            other.ShowAndActivate();
                            switchFocus = WindowProbe.IsForeground(other.Handle);
                            switchKept = WaitVisibleFor(driver.ProcessId, PopupTitle, 600);
                        }

                        window.ShowAndActivate();
                        var sourceBack = WindowProbe.IsForeground(window.Handle);
                        InputSim.Escape();
                        var closed = WindowProbe.WaitGone(driver.ProcessId, PopupTitle, 1500);
                        result.Check(clickKept && focusKept && switchFocus && switchKept && sourceBack && closed,
                            "workflow/outside_click",
                            "outside click at (" + point.X + "," + point.Y + ") and foreground switch kept the popup; " +
                            "Esc on the source window closed it",
                            "outsideVisible=" + clickKept + " focusKept=" + focusKept +
                            " switchFocus=" + switchFocus + " switchVisible=" + switchKept +
                            " sourceForeground=" + sourceBack + " escClosed=" + closed);
                    }
                    InputSim.Escape();
                    Thread.Sleep(300);
                }

                var alive = driver.Alive;
                var vocabExists = File.Exists(vocabPath);
                var count = 0;
                if (vocabExists)
                {
                    var store = new JsonStore(vocabPath);
                    store.Load();
                    count = store.Count;
                }
                result.Check(alive && vocabExists && count > beforeCount, id,
                    "app survived S/P/arrow keys and saved a card (" + beforeCount + " -> " + count + ")",
                    "alive=" + alive + " vocabExists=" + vocabExists + " cards=" + beforeCount + " -> " + count);

                var store2 = LoadStore(vocabPath);
                var item = store2 == null ? null : FindSaved(store2, savedWord);
                if (item == null)
                {
                    result.Fail("workflow/save_restart_ctx", "saved card not found for '" + savedWord + "'");
                    result.Skip("workflow/review_grading", "no saved card to grade");
                    result.Skip("workflow/repeat_save_schedule", "no saved card to verify");
                    result.Skip("workflow/grading_quota_restart", "no saved card to verify");
                    return;
                }

                var context = item.Context ?? "";
                result.Check(context.IndexOf("harbor", StringComparison.OrdinalIgnoreCase) >= 0, "workflow/save_restart_ctx",
                    "context restored from screen contains 'harbor': " + ProvidersCommand.Shorten(context, 40),
                    "saved context does not contain 'harbor' (context='" + ProvidersCommand.Shorten(context, 40) + "')");

                // Grade the card through the real ReviewForm: Space reveals, 3 = Good (q=5), Esc closes.
                bool reviewFocused;
                var reviewRect = OpenReviewFocused(driver, out reviewFocused);
                var reviewVisible = reviewRect.HasValue && reviewFocused;
                if (reviewVisible)
                {
                    InputSim.Key(0x20); // Space: show answer
                    Thread.Sleep(200);
                    InputSim.Key(0x33); // 3: Good
                    Thread.Sleep(600);
                    InputSim.Key(0x1B); // Esc: close review
                    Thread.Sleep(300);
                }

                var gradedStore = LoadStore(vocabPath);
                var graded = gradedStore == null ? null : FindSaved(gradedStore, savedWord);
                var gradedInterval = graded == null ? -1 : graded.Interval;
                var gradedReps = graded == null ? -1 : graded.Reps;
                var gradedEase = graded == null ? double.NaN : graded.Ease;
                var gradedDue = graded == null ? DateTime.MinValue : graded.Due;
                var daily = ReadDailyNew(vocabPath);
                var gradedOk = reviewVisible && graded != null && graded.HasBeenGraded &&
                               graded.Interval == 1 && graded.Reps == 1 && daily == 1;
                result.Check(gradedOk, "workflow/review_grading",
                    "ReviewForm graded Good: interval=1 reps=1 ease=" + gradedEase.ToString("0.00") + " daily.new=1",
                    "visible=" + reviewVisible + " interval=" + gradedInterval + " reps=" + gradedReps +
                    " hasBeenGraded=" + (graded != null && graded.HasBeenGraded) + " daily.new=" + daily +
                    " windowVisible=" + reviewRect.HasValue + " focus=" + LastFocusInfo);

                // A real duplicate save must keep the graded schedule and the original context.
                var repeatRecorded = false;
                var repeatKept = false;
                if (!gradedOk)
                {
                    // Ungraded card: a repeat save would trivially "match" interval=0 and prove nothing.
                    repeatRecorded = true;
                    result.Fail("workflow/repeat_save_schedule",
                        "prerequisite review grading failed: interval=" + gradedInterval + " reps=" + gradedReps +
                        " daily.new=" + daily + "; repeat save was not attempted");
                }
                else
                using (var image = SyntheticSamples.Render("harbor"))
                using (var window = new ForegroundSample(image))
                {
                    window.ShowAndActivate();
                    var fromLine = driver.CountTimingLines();
                    InputSim.HotkeyAltZ();
                    Thread.Sleep(400);
                    InputSim.Drag(window.ScreenRect, 3);
                    Dictionary<string, object> again;
                    if (!driver.WaitTimingAfter(fromLine, out again, 15000))
                    {
                        repeatRecorded = true;
                        result.Fail("workflow/repeat_save_schedule", "second lookup produced no timing record");
                    }
                    else
                    {
                        InputSim.Key(0x53); // S: save again
                        Thread.Sleep(400);
                        InputSim.Escape();
                        Thread.Sleep(200);
                        var repeatStore = LoadStore(vocabPath);
                        var repeat = repeatStore == null ? null : FindSaved(repeatStore, savedWord);
                        if (repeat == null)
                        {
                            repeatRecorded = true;
                            result.Fail("workflow/repeat_save_schedule", "card missing after the repeat save");
                        }
                        else
                        {
                            repeatKept = repeat.Interval == gradedInterval && repeat.Reps == gradedReps &&
                                         Math.Abs(repeat.Ease - gradedEase) < 0.0001 &&
                                         repeat.Due == gradedDue &&
                                         (repeat.Context ?? "").IndexOf("harbor", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (!repeatKept)
                            {
                                repeatRecorded = true;
                                result.Fail("workflow/repeat_save_schedule",
                                    "repeat save changed the schedule: interval=" + repeat.Interval + " reps=" + repeat.Reps +
                                    " ease=" + repeat.Ease.ToString("0.00") + " due=" + repeat.Due.ToString("o") +
                                    " expected interval=" + gradedInterval + " reps=" + gradedReps +
                                    " ease=" + gradedEase.ToString("0.00") + " due=" + gradedDue.ToString("o"));
                            }
                        }
                    }
                }

                var dataDir = driver.DataDir;
                driver.Stop(false);
                string restartError;
                AppDriver restarted = null;
                try
                {
                    restarted = AppDriver.Start(driver.Exe, "", 20000, out restartError, dataDir);
                    if (restarted == null)
                    {
                        if (!repeatRecorded)
                            result.Fail("workflow/repeat_save_schedule", "restart failed: " + restartError);
                        result.Fail("workflow/grading_quota_restart", "restart failed: " + restartError);
                        return;
                    }

                    var reloaded = LoadStore(vocabPath);
                    var afterRestart = reloaded == null ? null : FindSaved(reloaded, savedWord);
                    var restartedKept = afterRestart != null &&
                                        afterRestart.Interval == gradedInterval && afterRestart.Reps == gradedReps &&
                                        Math.Abs(afterRestart.Ease - gradedEase) < 0.0001 &&
                                        afterRestart.Due == gradedDue &&
                                        (afterRestart.Context ?? "").IndexOf("harbor", StringComparison.OrdinalIgnoreCase) >= 0;
                    int newUsed = -1, reviewUsed = -1;
                    if (reloaded != null) reloaded.GetDailyUsed(DateTime.Now, out newUsed, out reviewUsed);

                    bool restartedFocus = false;
                    var restartedReviewRect = restarted.Alive
                        ? OpenReviewFocused(restarted, out restartedFocus) : (Rectangle?)null;
                    var reviewRestartedAlive = restarted.Alive && restartedReviewRect.HasValue && restartedFocus;
                    if (reviewRestartedAlive)
                    {
                        InputSim.Key(0x1B);
                        Thread.Sleep(200);
                    }

                    if (!repeatRecorded)
                        result.Check(restarted.Alive && repeatKept && restartedKept, "workflow/repeat_save_schedule",
                            "repeat save and restart kept interval=" + gradedInterval + " reps=" + gradedReps +
                            " ease=" + gradedEase.ToString("0.00") + " due and context",
                            "alive=" + restarted.Alive + " interval=" +
                            (afterRestart == null ? -1 : afterRestart.Interval) + " reps=" +
                            (afterRestart == null ? -1 : afterRestart.Reps) + " context keeps 'harbor'=" +
                            (afterRestart != null && (afterRestart.Context ?? "").IndexOf("harbor", StringComparison.OrdinalIgnoreCase) >= 0));

                    result.Check(reviewRestartedAlive && newUsed == 1 && gradedOk, "workflow/grading_quota_restart",
                        "graded card and daily.new=1 survived restart; ReviewForm reopens after restart",
                        "alive=" + restarted.Alive + " reviewVisible=" + reviewRestartedAlive +
                        " daily.new=" + newUsed + " gradedOk=" + gradedOk);

                    // Verify the dragged quick-launcher coordinates survive a full process restart.
                    var restartedSettings = new SettingsFile(Path.Combine(dataDir, "settings.json")).Load();
                    if (!restartedSettings.QuickLauncherX.HasValue || !restartedSettings.QuickLauncherY.HasValue)
                    {
                        result.Skip("workflow/quick_drag_restart", "no persisted quick launcher position in settings.json");
                    }
                    else
                    {
                        using (var qImg = SyntheticSamples.Render("restart"))
                        using (var qSrc = new ForegroundSample(qImg))
                        {
                            string qProblem;
                            var qHandle = OpenQuickLauncher(restarted, qSrc, out qProblem);
                            var qRect = qHandle == IntPtr.Zero ? (Rectangle?)null : WindowProbe.RectOf(qHandle);
                            if (qHandle != IntPtr.Zero)
                            {
                                InputSim.Escape();
                                WindowProbe.WaitGone(restarted.ProcessId, PopupTitle, 2000);
                            }
                            if (qHandle == IntPtr.Zero && qProblem != null)
                            {
                                result.Skip("workflow/quick_drag_restart", qProblem);
                            }
                            else
                            {
                                var restartPosOk = qRect.HasValue &&
                                                   Math.Abs(qRect.Value.Left - restartedSettings.QuickLauncherX.Value) <= 4 &&
                                                   Math.Abs(qRect.Value.Top - restartedSettings.QuickLauncherY.Value) <= 4;
                                result.Check(restartPosOk, "workflow/quick_drag_restart",
                                    "quick launcher reopened at its persisted dragged position after restart",
                                    "saved=" + restartedSettings.QuickLauncherX + "," + restartedSettings.QuickLauncherY +
                                    " actual=" + qRect);
                            }
                        }
                    }
                }
                finally
                {
                    if (restarted != null) restarted.Dispose();
                    else TempWorkspace.DeleteQuietly(dataDir);
                }
            }
            catch (Exception ex)
            {
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void SkipRest(BenchResult result, string reason)
        {
            result.Skip("workflow/save_restart_ctx", reason);
            result.Skip("workflow/review_grading", reason);
            result.Skip("workflow/repeat_save_schedule", reason);
            result.Skip("workflow/grading_quota_restart", reason);
        }

        private static JsonStore LoadStore(string path)
        {
            if (!File.Exists(path)) return null;
            var store = new JsonStore(path);
            store.Load();
            return store;
        }

        private static int ReadDailyNew(string vocabPath)
        {
            try
            {
                var root = BenchJson.Parse(File.ReadAllText(vocabPath)) as IDictionary<string, object>;
                if (root == null) return -1;
                object dailyValue;
                if (!root.TryGetValue("daily", out dailyValue)) return 0;
                var daily = dailyValue as IDictionary<string, object>;
                return daily == null ? -1 : (int)Num(daily, "new");
            }
            catch
            {
                return -1;
            }
        }

        private static string[] AudioCachePaths(string word)
        {
            var key = TextRules.NormalizeWordKey(word);
            var dir = Path.Combine(Path.GetTempPath(), "screendict");
            return new[]
            {
                Path.Combine(dir, HashUtil.Sha256Hex(key + "|us").Substring(0, 16) + ".mp3"),
                Path.Combine(dir, HashUtil.Sha256Hex(key + "|uk").Substring(0, 16) + ".mp3")
            };
        }

        private static void ClearAudioCache(string word)
        {
            foreach (var path in AudioCachePaths(word))
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }

        private static string WaitAudioFile(string word, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                foreach (var path in AudioCachePaths(word))
                {
                    try
                    {
                        var info = new FileInfo(path);
                        if (info.Exists && info.Length > 100) return path;
                    }
                    catch { }
                }
                Thread.Sleep(50);
            }
            return null;
        }

        private static int? WaitHeight(uint processId, int reference, bool expand, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                var rect = WindowProbe.FindVisible(processId, PopupTitle);
                if (rect.HasValue)
                {
                    if (expand && rect.Value.Height > reference) return rect.Value.Height;
                    if (!expand && rect.Value.Height <= reference + 2) return rect.Value.Height;
                }
                Thread.Sleep(50);
            }
            return null;
        }

        private static string HeightText(int? height)
        {
            return height.HasValue ? height.Value + "px" : "<none>";
        }

        /// <summary>
        /// Opens ReviewForm and takes the foreground so injected keys land there: this process is
        /// background (Windows foreground lock blocks the app's own Activate), and the form can even
        /// open behind the user's other windows, so raise it first, click the title bar, then verify.
        /// </summary>
        private static Rectangle? OpenReviewFocused(AppDriver driver, out bool focused)
        {
            focused = false;
            LastFocusInfo = "";
            Native.AllowSetForegroundWindow((int)driver.ProcessId);
            driver.OpenReview();
            var watch = Stopwatch.StartNew();
            var hwnd = IntPtr.Zero;
            while (watch.ElapsedMilliseconds < 1500)
            {
                hwnd = WindowProbe.FindVisibleHandle(driver.ProcessId, ReviewTitle);
                if (hwnd != IntPtr.Zero) break;
                Thread.Sleep(50);
            }
            if (hwnd == IntPtr.Zero) return null;

            // SWP_NOSIZE|SWP_NOMOVE: raise without moving; TOPMOST is the only z-order raise the
            // foreground lock cannot refuse, and it is reverted right after the click.
            Native.SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002);
            Native.SetForegroundWindow(hwnd);
            Thread.Sleep(120);
            var rect = WindowProbe.FindVisible(driver.ProcessId, ReviewTitle);
            if (!rect.HasValue)
            {
                Native.SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, 0x0001 | 0x0002);
                return null;
            }
            InputSim.ClickAt(rect.Value.Left + rect.Value.Width / 2, rect.Value.Top + 12);
            Thread.Sleep(180);
            focused = WindowProbe.IsForeground(hwnd);
            var forced = focused || WindowProbe.ForceForeground(hwnd);
            if (forced) focused = true;
            Native.SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, 0x0001 | 0x0002);
            LastFocusInfo = "hwnd=" + hwnd + " focused=" + focused + " forced=" + forced +
                            " foreground=" + WindowProbe.ForegroundInfo() + " rect=" + rect.Value;
            return rect;
        }

        public static string LastFocusInfo = "";

        private static Point PickOutsidePoint(Rectangle sample, Rectangle popup)
        {
            var candidates = new[]
            {
                new Point(sample.X + 20, sample.Y + 20),
                new Point(sample.Right - 20, sample.Y + 20),
                new Point(sample.X + 20, sample.Bottom - 20),
                new Point(sample.Right - 20, sample.Bottom - 20),
                new Point(sample.Left + sample.Width / 2, sample.Bottom - 10)
            };
            foreach (var point in candidates)
                if (sample.Contains(point) && !popup.Contains(point)) return point;
            return new Point(sample.Left + sample.Width / 2, sample.Bottom - 5);
        }

        /// <summary>True while the titled window stays visible for the whole grace window (no light dismiss).</summary>
        private static bool WaitVisibleFor(uint processId, string title, int windowMs)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < windowMs)
            {
                if (WindowProbe.FindVisibleHandle(processId, title) == IntPtr.Zero) return false;
                Thread.Sleep(50);
            }
            return true;
        }

        /// <summary>True when the titled window is still on screen after a short settle window.</summary>
        private static bool StillVisible(uint processId, string title, int graceMs)
        {
            return WindowProbe.FindVisibleHandle(processId, title) != IntPtr.Zero &&
                   !WindowProbe.WaitGone(processId, title, graceMs);
        }

        /// <summary>Dismisses a card left behind by a thrown check so the next step starts clean.</summary>
        private static void CloseCards(uint processId)
        {
            var popup = WindowProbe.FindVisibleHandle(processId, PopupTitle);
            if (popup != IntPtr.Zero)
            {
                WindowProbe.ForceForeground(popup);
                InputSim.Escape();
                WindowProbe.WaitGone(processId, PopupTitle, 1000);
            }
            var overlay = WindowProbe.FindVisibleHandle(processId, OverlayTitle);
            if (overlay != IntPtr.Zero)
            {
                WindowProbe.ForceForeground(overlay);
                InputSim.Escape();
                WindowProbe.WaitGone(processId, OverlayTitle, 1000);
            }
        }

        /// <summary>Shrinks a drag rectangle to the selection the overlay crops.</summary>
        private static Rectangle Shrink(Rectangle rect, int inset)
        {
            return Rectangle.FromLTRB(rect.Left + inset, rect.Top + inset, rect.Right - inset, rect.Bottom - inset);
        }

        private const int OverlayAlignTolerance = 5;
        private const int MaxToolbarHeight = 96;
        private const int MaxToolbarWidth = 640;

        /// <summary>
        /// In-place check: the overlay covers the cropped selection plus at most one toolbar strip,
        /// its image band flush with the selection's top or bottom edge. A narrow capture may push
        /// the toolbar past one side edge, so horizontal alignment is not required to be the left one.
        /// </summary>
        private static bool OverlayCovers(Rectangle overlay, Rectangle selection)
        {
            if (overlay.Left > selection.Left + OverlayAlignTolerance) return false;
            if (overlay.Right < selection.Right - OverlayAlignTolerance) return false;
            if (overlay.Top > selection.Top + OverlayAlignTolerance) return false;
            if (overlay.Bottom < selection.Bottom - OverlayAlignTolerance) return false;

            var extraWidth = overlay.Width - selection.Width;
            var extraHeight = overlay.Height - selection.Height;
            // Only the toolbar may inflate the crop: a 34 logical px strip, DPI scaled, plus
            // the 3 px the drag rectangle is shrunk by.
            if (extraWidth > MaxToolbarWidth || extraHeight > MaxToolbarHeight) return false;

            var topAligned = Math.Abs(overlay.Top - selection.Top) <= OverlayAlignTolerance;
            var bottomAligned = Math.Abs(overlay.Bottom - selection.Bottom) <= OverlayAlignTolerance;
            if (!topAligned && !bottomAligned) return false;

            var leftAligned = Math.Abs(overlay.Left - selection.Left) <= OverlayAlignTolerance;
            var rightAligned = Math.Abs(overlay.Right - selection.Right) <= OverlayAlignTolerance;
            // A toolbar wider than the selection clamps to the overlay edge instead of the
            // selection edge; the image itself stays pinned at selection.Left.
            var toolbarClamped = overlay.Left >= selection.Left - MaxToolbarWidth &&
                                 overlay.Right <= selection.Right + MaxToolbarWidth;
            return leftAligned || rightAligned || toolbarClamped;
        }

        /// <summary>
        /// Top-left of the cropped image inside the overlay: the toolbar may sit above it, below it,
        /// or float inside, and a narrow capture can leave the image offset to the right.
        /// </summary>
        private static Point OverlayImageOffset(Rectangle overlay, Rectangle selection)
        {
            var extraHeight = overlay.Height - selection.Height;
            var offsetX = Math.Max(0, Math.Min(Math.Max(0, overlay.Width - selection.Width), selection.Left - overlay.Left));
            // A toolbar strip above the image pushes it down; top alignment or a floating
            // toolbar leaves it at the overlay's top edge.
            var toolbarAbove = extraHeight > OverlayAlignTolerance &&
                               Math.Abs(overlay.Top - selection.Top) > OverlayAlignTolerance;
            return new Point(offsetX, toolbarAbove ? extraHeight : 0);
        }

        /// <summary>
        /// Pixel band of the cropped image inside the moved overlay window, excluding the toolbar
        /// so its button highlight cannot stand in for a text-mode change.
        /// </summary>
        private static Rectangle ImageBand(Rectangle overlay, Rectangle selection, Point imageOffset)
        {
            var width = Math.Max(1, Math.Min(selection.Width, Math.Max(0, overlay.Width - imageOffset.X)));
            var height = Math.Max(1, Math.Min(selection.Height, Math.Max(0, overlay.Height - imageOffset.Y)));
            return new Rectangle(overlay.Left + imageOffset.X, overlay.Top + imageOffset.Y, width, height);
        }

        private static bool WaitScreenHash(Rectangle rect, long expected, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                if (ScreenHash(rect) == expected) return true;
                Thread.Sleep(100);
            }
            return false;
        }

        private static string RectText(Rectangle? rect)
        {
            return rect.HasValue ? rect.Value.ToString() : "<none>";
        }

        /// <summary>Cheap sampled hash of a screen rectangle, used to prove the overlay repainted.</summary>
        private static long ScreenHash(Rectangle rect)
        {
            using (var bitmap = new Bitmap(rect.Width, rect.Height))
            {
                using (var g = Graphics.FromImage(bitmap))
                    g.CopyFromScreen(rect.Location, Point.Empty, rect.Size);
                long hash = 17;
                for (var y = 0; y < bitmap.Height; y += 4)
                    for (var x = 0; x < bitmap.Width; x += 4)
                        hash = hash * 31 + bitmap.GetPixel(x, y).ToArgb();
                return hash;
            }
        }

        private static bool WaitScreenChange(Rectangle rect, long baseline, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                if (ScreenHash(rect) != baseline) return true;
                Thread.Sleep(100);
            }
            return false;
        }

        private static void Pump(int windowMs)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < windowMs)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr newOwner);

        [DllImport("user32.dll")]
        private static extern uint CountClipboardFormats();

        /// <summary>Changes whenever the clipboard content or owner changes; 0 when unavailable.</summary>
        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll")]
        private static extern bool CloseClipboard();

        /// <summary>Format count on the clipboard, or -1 when another process holds it open.</summary>
        private static int ClipboardFormatCount()
        {
            if (!OpenClipboard(IntPtr.Zero)) return -1;
            try { return (int)CountClipboardFormats(); }
            finally { CloseClipboard(); }
        }

        /// <summary>
        /// Backs up the clipboard for a later restore. False means its contents are unknown
        /// (locked or unreadable), so no restore may clear it in that case.
        /// </summary>
        private static bool TryBackupClipboard(out IDataObject data, out string text, out bool wasEmpty)
        {
            data = null;
            text = "";
            wasEmpty = false;
            var formats = ClipboardFormatCount();
            if (formats < 0) return false;
            try
            {
                wasEmpty = formats == 0;
                text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
                data = Clipboard.GetDataObject();
                return true;
            }
            catch (Exception)
            {
                data = null;
                text = "";
                wasEmpty = false;
                return false;
            }
        }

        private static string ReadClipboardText()
        {
            try { return Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
            catch (Exception) { return ""; }
        }

        private static bool TrySetClipboardText(string text)
        {
            try { Clipboard.SetText(text); return true; }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Waits for the overlay's C key to replace the sentinel; null means it never did. ownedSeq
        /// advances to the sequence number of the observed copy, so the restore knows it is ours.
        /// </summary>
        private static string WaitClipboardText(string previous, int timeoutMs, ref uint ownedSeq)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                var text = ReadClipboardText();
                if (text.Length > 0 && text != previous)
                {
                    ownedSeq = GetClipboardSequenceNumber();
                    return text;
                }
                Thread.Sleep(50);
            }
            return null;
        }

        /// <summary>Puts the caller's clipboard back; an unknown or locked clipboard is never cleared.</summary>
        private static void RestoreClipboard(bool backupKnown, bool wasEmpty, IDataObject data, string text)
        {
            if (!backupKnown) return;
            try
            {
                if (wasEmpty)
                {
                    Clipboard.Clear();
                    return;
                }
                if (data != null) Clipboard.SetDataObject(data, true);
                else if (!string.IsNullOrEmpty(text)) Clipboard.SetText(text);
            }
            catch (Exception)
            {
            }
        }

        private static VocabItem FindSaved(JsonStore store, string word)
        {
            if (string.IsNullOrEmpty(word)) return null;
            var direct = store.Get(word);
            if (direct != null) return direct;
            var key = TextRules.NormalizeWordKey(word);
            foreach (var item in store.All())
                if (TextRules.NormalizeWordKey(item.Word) == key) return item;
            return null;
        }

        private static double Num(IDictionary<string, object> node, string key)
        {
            object value;
            if (!node.TryGetValue(key, out value) || value == null) return 0;
            try { return Convert.ToDouble(value, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        private static string Str(IDictionary<string, object> node, string key)
        {
            object value;
            return node.TryGetValue(key, out value) && value != null ? Convert.ToString(value, CultureInfo.InvariantCulture) : "";
        }
    }

    /// <summary>Finds visible top-level windows of one process by exact title.</summary>
    internal static class WindowProbe
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int maxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

        public static Rectangle? FindVisible(uint processId, string title)
        {
            var hwnd = FindVisibleHandle(processId, title);
            return RectOf(hwnd);
        }

        public static IntPtr FindVisibleHandle(uint processId, string title)
        {
            var found = IntPtr.Zero;
            EnumWindows((hWnd, lParam) =>
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid != processId || !IsWindowVisible(hWnd)) return true;
                var text = new StringBuilder(256);
                GetWindowText(hWnd, text, text.Capacity);
                if (text.ToString() != title) return true;
                found = hWnd;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>Number of visible top-level windows of one process carrying the exact title.</summary>
        public static int CountVisible(uint processId, string title)
        {
            var count = 0;
            EnumWindows((hWnd, lParam) =>
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid != processId || !IsWindowVisible(hWnd)) return true;
                var text = new StringBuilder(256);
                GetWindowText(hWnd, text, text.Capacity);
                if (text.ToString() == title) count++;
                return true;
            }, IntPtr.Zero);
            return count;
        }

        /// <summary>
        /// First visible child whose class name contains the fragment, or <see cref="IntPtr.Zero"/>.
        /// A WinForms TextBox registers a subclassed class such as "WindowsForms10.EDIT.app.0...",
        /// so the class name is matched as a case-insensitive fragment, not as an exact name.
        /// </summary>
        public static IntPtr FindChildByClass(IntPtr parent, string fragment)
        {
            if (parent == IntPtr.Zero) return IntPtr.Zero;
            var found = IntPtr.Zero;
            EnumChildWindows(parent, (hWnd, lParam) =>
            {
                if (found != IntPtr.Zero || !IsWindowVisible(hWnd)) return true;
                var name = new StringBuilder(128);
                GetClassName(hWnd, name, name.Capacity);
                if (name.ToString().IndexOf(fragment, StringComparison.OrdinalIgnoreCase) < 0) return true;
                found = hWnd;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        private const int WmGetText = 0x000D;
        private const int SmtoAbortIfHung = 0x0002;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam,
            StringBuilder lParam, uint flags, uint timeout, out IntPtr result);

        /// <summary>Current window text, used to prove typed characters reached a control.</summary>
        /// <remarks>
        /// GetWindowText cannot be used here: for a window owned by another process it returns the
        /// caption only, and an edit box has none, so a filled input box always read as empty.
        /// </remarks>
        public static string TextOf(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            var text = new StringBuilder(256);
            IntPtr result;
            var ok = SendMessageTimeout(hwnd, WmGetText, new IntPtr(text.Capacity), text,
                SmtoAbortIfHung, 1000, out result);
            return ok == IntPtr.Zero ? "" : text.ToString();
        }

        /// <summary>
        /// Sleeps in short slices while pumping queued messages. A caller that blocks this thread for
        /// seconds without pumping makes the windows it owns unresponsive, and Windows then swaps them
        /// for a ghost window whose HWND differs from the one the check captured.
        /// </summary>
        public static void PumpSleep(int ms)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < ms)
            {
                Application.DoEvents();
                Thread.Sleep(20);
            }
            Application.DoEvents();
        }

        public static IntPtr WaitVisibleHandle(uint processId, string title, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                var hwnd = FindVisibleHandle(processId, title);
                if (hwnd != IntPtr.Zero) return hwnd;
                if (watch.ElapsedMilliseconds >= timeoutMs) return IntPtr.Zero;
                PumpSleep(40);
            }
        }

        public static bool WaitGone(uint processId, string title, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                if (FindVisibleHandle(processId, title) == IntPtr.Zero) return true;
                PumpSleep(40);
            }
            return false;
        }

        public static List<string> VisibleTitles(uint processId)
        {
            var titles = new List<string>();
            EnumWindows((hWnd, lParam) =>
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid != processId || !IsWindowVisible(hWnd)) return true;
                var text = new StringBuilder(256);
                GetWindowText(hWnd, text, text.Capacity);
                var title = text.ToString();
                if (title.Length > 0) titles.Add(title);
                return true;
            }, IntPtr.Zero);
            titles.Sort(StringComparer.Ordinal);
            return titles;
        }

        public static string TitlesText(uint processId)
        {
            var titles = VisibleTitles(processId);
            return titles.Count == 0 ? "<none>" : string.Join(" | ", titles.ToArray());
        }

        /// <summary>Waits until the given window holds the foreground.</summary>
        public static bool WaitForeground(IntPtr hwnd, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                if (IsForeground(hwnd)) return true;
                PumpSleep(50);
            }
            return false;
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        public const int WsExNoActivate = 0x08000000;
        private const int GwlExStyle = -20;

        public static int ExStyle(IntPtr hwnd)
        {
            return hwnd == IntPtr.Zero ? 0 : GetWindowLong(hwnd, GwlExStyle);
        }

        public static bool HasExStyle(IntPtr hwnd, int style)
        {
            return hwnd != IntPtr.Zero && (ExStyle(hwnd) & style) == style;
        }

        public static Rectangle? RectOf(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            Rect rect;
            if (!GetWindowRect(hwnd, out rect)) return null;
            return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        public static bool IsForeground(IntPtr hwnd)
        {
            return hwnd != IntPtr.Zero && Native.GetForegroundWindow() == hwnd;
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint attach, uint to, bool doAttach);

        [DllImport("user32.dll")]
        private static extern IntPtr SetActiveWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr hWnd);

        public static bool ForceForeground(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            uint pid;
            var target = GetWindowThreadProcessId(hwnd, out pid);
            var front = Native.GetForegroundWindow();
            uint frontPid;
            var frontThread = front == IntPtr.Zero ? 0 : GetWindowThreadProcessId(front, out frontPid);
            var current = GetCurrentThreadId();
            var joined = new List<uint>();
            Join(current, target, joined);
            Join(current, frontThread, joined);
            SetActiveWindow(hwnd);
            SetFocus(hwnd);
            Native.SetForegroundWindow(hwnd);
            var ok = IsForeground(hwnd);
            foreach (var thread in joined) AttachThreadInput(current, thread, false);
            return ok;
        }

        private static void Join(uint current, uint other, List<uint> joined)
        {
            if (other == 0 || other == current || joined.Contains(other)) return;
            if (!AttachThreadInput(current, other, true)) return;
            joined.Add(other);
        }

        public static string ForegroundInfo()
        {
            var hwnd = Native.GetForegroundWindow();
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            var text = new StringBuilder(256);
            GetWindowText(hwnd, text, text.Capacity);
            return "'" + text + "' pid=" + pid;
        }
    }

    /// <summary>Visible foreground sample window used by e2e/workflow.</summary>
    public sealed class ForegroundSample : Form
    {
        private readonly Bitmap _image;

        public ForegroundSample(Bitmap image)
            : this(image, new Point(180, 180))
        {
        }

        public ForegroundSample(Bitmap image, Point location)
            : this(image, location, true)
        {
        }

        public ForegroundSample(Bitmap image, Point location, bool topMost)
        {
            _image = image;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = location;
            ClientSize = image.Size;
            BackColor = Color.White;
            DoubleBuffered = true;
            TopMost = topMost;
            Text = "ScreenDict bench sample";
        }

        /// <summary>Records keys this sample receives, for pass-through assertions.</summary>
        public bool TrackKeys;

        public readonly List<int> ReceivedKeys = new List<int>();

        protected override bool IsInputKey(Keys keyData)
        {
            var key = keyData & Keys.KeyCode;
            if (key == Keys.Tab || key == Keys.Escape || key == Keys.C) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (TrackKeys) ReceivedKeys.Add(e.KeyValue);
            base.OnKeyDown(e);
        }

        public void ShowAndActivate()
        {
            // Another topmost window (a screen-share viewer, say) can take the foreground back and
            // swallow the injected hotkey or sit over the sample, so verify and raise once more.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                Show();
                BringToFront();
                Activate();
                WindowProbe.ForceForeground(Handle);
                var deadline = Environment.TickCount + 1000;
                while (Environment.TickCount < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                if (WindowProbe.IsForeground(Handle)) return;
            }
        }

        public Rectangle ScreenRect
        {
            get
            {
                var topLeft = PointToScreen(Point.Empty);
                var bottomRight = PointToScreen(new Point(ClientSize.Width, ClientSize.Height));
                return Rectangle.FromLTRB(topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // physical 1:1 draw; DrawImageUnscaled would scale by the monitor DPI and clip the sample
            e.Graphics.DrawImage(_image,
                new Rectangle(0, 0, _image.Width, _image.Height),
                new Rectangle(0, 0, _image.Width, _image.Height), GraphicsUnit.Pixel);
        }
    }

    /// <summary>Real ScreenDict.exe process with the W3 bench contract (ready/exit events, timing.jsonl).</summary>
    public sealed class AppDriver : IDisposable
    {
        private Process _process;
        private EventWaitHandle _exit;
        private EventWaitHandle _reviewEvent;
        private bool _disposed;
        private bool _stopped;

        public string Exe { get; private set; }
        public string DataDir { get; private set; }
        public string TimingPath { get { return Path.Combine(DataDir, "timing.jsonl"); } }
        public bool Alive { get { return _process != null && !_process.HasExited; } }
        public uint ProcessId { get { return _process == null ? 0u : (uint)_process.Id; } }

        public static AppDriver Start(string exe, string extraArgs, int readyTimeoutMs, out string error,
            string existingDataDir = null)
        {
            error = null;
            var driver = new AppDriver
            {
                Exe = exe,
                DataDir = string.IsNullOrEmpty(existingDataDir)
                    ? Path.Combine(Path.GetTempPath(), "sd-bench-app-" + Guid.NewGuid().ToString("N").Substring(0, 8))
                    : existingDataDir
            };
            Directory.CreateDirectory(driver.DataDir);

            var readyName = "screendict-bench-ready-" + Guid.NewGuid().ToString("N");
            var exitName = "screendict-bench-exit-" + Guid.NewGuid().ToString("N");
            var reviewName = "screendict-bench-review-" + Guid.NewGuid().ToString("N");
            EventWaitHandle ready = null;
            try
            {
                driver._exit = new EventWaitHandle(false, EventResetMode.ManualReset, exitName);
                driver._reviewEvent = new EventWaitHandle(false, EventResetMode.ManualReset, reviewName);
                ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);

                var arguments = "--data-dir \"" + driver.DataDir + "\" --ready-event " + readyName +
                                " --exit-event " + exitName + " --review-event " + reviewName;
                if (!string.IsNullOrEmpty(extraArgs)) arguments += " " + extraArgs;

                var info = new ProcessStartInfo(exe, arguments)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory
                };
                driver._process = Process.Start(info);
                if (driver._process == null)
                {
                    error = "Process.Start returned null";
                    driver.Dispose();
                    return null;
                }

                if (!ready.WaitOne(readyTimeoutMs))
                {
                    error = "ready event not signaled within " + readyTimeoutMs + "ms (app may not implement the W3 bench contract)";
                    driver.Dispose();
                    return null;
                }
                return driver;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                if (ready != null) ready.Dispose();
                driver.Dispose();
                return null;
            }
            finally
            {
                if (ready != null) ready.Dispose();
            }
        }

        public int CountTimingLines()
        {
            try
            {
                if (!File.Exists(TimingPath)) return 0;
                var count = 0;
                using (var reader = new StreamReader(new FileStream(TimingPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                {
                    while (reader.ReadLine() != null) count++;
                }
                return count;
            }
            catch
            {
                return 0;
            }
        }

        public bool WaitTimingAfter(int fromLine, out Dictionary<string, object> record, int timeoutMs)
        {
            record = null;
            var deadline = Environment.TickCount + timeoutMs;
            while (Environment.TickCount < deadline)
            {
                var lines = ReadTimingLines();
                if (lines.Count > fromLine)
                {
                    record = lines[lines.Count - 1];
                    return true;
                }
                Thread.Sleep(100);
            }
            return false;
        }

        private List<Dictionary<string, object>> ReadTimingLines()
        {
            var list = new List<Dictionary<string, object>>();
            try
            {
                if (!File.Exists(TimingPath)) return list;
                using (var stream = new FileStream(TimingPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Trim().Length == 0) continue;
                        try
                        {
                            var parsed = BenchJson.Parse(line) as Dictionary<string, object>;
                            if (parsed != null) list.Add(parsed);
                        }
                        catch
                        {
                            // partial trailing line while the app writes; ignore
                        }
                    }
                }
            }
            catch
            {
                // transient sharing failure; caller retries
            }
            return list;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop(true);
        }

        /// <summary>Signals the app to open the real ReviewForm window.</summary>
        public void OpenReview()
        {
            if (_reviewEvent != null) _reviewEvent.Set();
        }

        /// <summary>Stops the app; the data dir survives only when <paramref name="deleteDataDir"/> is false.</summary>
        public void Stop(bool deleteDataDir)
        {
            if (_stopped) return;
            _stopped = true;
            try
            {
                if (_exit != null) _exit.Set();
                if (_process != null && !_process.HasExited)
                {
                    if (!_process.WaitForExit(8000))
                    {
                        try { _process.Kill(); } catch { }
                        try { _process.WaitForExit(2000); } catch { }
                    }
                }
            }
            catch
            {
                // best effort shutdown
            }
            finally
            {
                if (_process != null) { _process.Dispose(); _process = null; }
                if (_exit != null) { _exit.Dispose(); _exit = null; }
                if (_reviewEvent != null) { _reviewEvent.Dispose(); _reviewEvent = null; }
                if (deleteDataDir) TempWorkspace.DeleteQuietly(DataDir);
            }
        }
    }

    /// <summary>Win32 input injection for the real hotkey / drag / key probes.</summary>
    public static class InputSim
    {
        private const uint KeyDown = 0;
        private const uint KeyUp = 0x0002;
        private const uint MouseLeftDown = 0x0002;
        private const uint MouseLeftUp = 0x0004;
        private const byte VkMenu = 0x12;
        private const byte VkShift = 0x10;
        private const byte VkZ = 0x5A;
        private const byte VkQ = 0x51;
        private const byte VkReturn = 0x0D;
        private const byte VkEscape = 0x1B;
        private const int WmChar = 0x0102;

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        public static void Key(byte vk)
        {
            keybd_event(vk, 0, KeyDown, UIntPtr.Zero);
            Thread.Sleep(30);
            keybd_event(vk, 0, KeyUp, UIntPtr.Zero);
            Thread.Sleep(30);
        }

        public static void ClickAt(int x, int y)
        {
            SetCursorPos(x, y);
            Thread.Sleep(80);
            mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(40);
            mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(80);
        }

        public static void HotkeyAltZ(bool shift = false)
        {
            HotkeyAlt(VkZ, shift);
        }

        /// <summary>Alt+Q, the Quick Launcher hotkey.</summary>
        public static void HotkeyAltQ()
        {
            HotkeyAlt(VkQ);
        }

        private static void HotkeyAlt(byte vk, bool shift = false)
        {
            keybd_event(VkMenu, 0, KeyDown, UIntPtr.Zero);
            if (shift) keybd_event(VkShift, 0, KeyDown, UIntPtr.Zero);
            Thread.Sleep(20);
            keybd_event(vk, 0, KeyDown, UIntPtr.Zero);
            Thread.Sleep(50);
            keybd_event(vk, 0, KeyUp, UIntPtr.Zero);
            if (shift) keybd_event(VkShift, 0, KeyUp, UIntPtr.Zero);
            keybd_event(VkMenu, 0, KeyUp, UIntPtr.Zero);
        }

        /// <summary>Types ASCII through the keyboard queue, one key at a time, so the debounce sees each edit.</summary>
        public static void TypeAscii(string text)
        {
            foreach (var ch in text)
            {
                if (ch >= 'a' && ch <= 'z') Key((byte)(ch - 'a' + 0x41));
                else if (ch >= 'A' && ch <= 'Z') Key((byte)ch);
                else if (ch == ' ') Key(0x20);
            }
        }

        public static void Enter()
        {
            Key(VkReturn);
        }

        /// <summary>Posts one character straight into a control, so CJK input needs no IME layout.</summary>
        public static void PostChar(IntPtr hwnd, char ch)
        {
            if (hwnd == IntPtr.Zero) return;
            PostMessage(hwnd, WmChar, new IntPtr(ch), IntPtr.Zero);
            Thread.Sleep(80);
        }

        /// <summary>
        /// Posts ASCII text one character at a time. Unlike <see cref="TypeAscii"/> this never enters
        /// the desktop keyboard queue, so an active IME cannot divert the characters into its
        /// pre-edit buffer and leave the target control empty.
        /// </summary>
        public static void PostText(IntPtr hwnd, string text)
        {
            foreach (var ch in text) PostChar(hwnd, ch);
        }

        public static void Escape()
        {
            Key(VkEscape);
        }

        /// <summary>One modifier plus one key, for the modifier pass-through checks.</summary>
        public static void Chord(byte modifier, byte vk)
        {
            keybd_event(modifier, 0, KeyDown, UIntPtr.Zero);
            Thread.Sleep(20);
            keybd_event(vk, 0, KeyDown, UIntPtr.Zero);
            Thread.Sleep(50);
            keybd_event(vk, 0, KeyUp, UIntPtr.Zero);
            keybd_event(modifier, 0, KeyUp, UIntPtr.Zero);
            Thread.Sleep(30);
        }

        public static void Drag(Rectangle rect, int inset)
        {
            if (rect.Width <= 2 * inset || rect.Height <= 2 * inset) return;
            BeginDragWithoutRelease(rect, inset);
            Thread.Sleep(120);
            ReleaseMouseLeft();
        }

        /// <summary>Presses the left button and drags to the corner without releasing, so a caller can cancel mid-drag.</summary>
        public static void BeginDragWithoutRelease(Rectangle rect, int inset)
        {
            var left = rect.Left + inset;
            var top = rect.Top + inset;
            var right = rect.Right - inset;
            var bottom = rect.Bottom - inset;
            if (right <= left || bottom <= top) return;

            SetCursorPos(left, top);
            Thread.Sleep(120);
            mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(120);
            const int steps = 12;
            for (var i = 1; i <= steps; i++)
            {
                SetCursorPos(left + (right - left) * i / steps, top + (bottom - top) * i / steps);
                Thread.Sleep(20);
            }
        }

        public static void ReleaseMouseLeft()
        {
            mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
        }

        /// <summary>Drags by a delta from one point, for the overlay no-activate drag test.</summary>
        public static void DragBy(int x, int y, int dx, int dy)
        {
            SetCursorPos(x, y);
            Thread.Sleep(80);
            mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(80);
            const int steps = 8;
            for (var i = 1; i <= steps; i++)
            {
                SetCursorPos(x + dx * i / steps, y + dy * i / steps);
                Thread.Sleep(20);
            }
            mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(100);
        }
    }
}