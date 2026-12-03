using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using ScreenDict.Core;

namespace ScreenDict.Bench
{
    /// <summary>e2e and workflow: drive a real ScreenDict.exe through injected hotkey + drag selection.</summary>
    public static class AppCommand
    {
        private const string Hotkey = "Ctrl+Alt+D";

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
                result.Skip("e2e/word", "network " + network + " offline (" + probeDetail + "); live acceptance SKIP");
                result.Skip("e2e/sentence", "network " + network + " offline (" + probeDetail + "); live acceptance SKIP");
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

                JudgeGroup(result, "e2e/word", wordTotals, wordTarget, 400.0);
                JudgeGroup(result, "e2e/sentence", sentenceTotals, sentenceTarget, 900.0);
                result.AddData(new Dictionary<string, object>
                {
                    { "wordTotals", wordTotals },
                    { "sentenceTotals", sentenceTotals }
                });
            }

            SampleBuilder.DisposeAll(words);
            SampleBuilder.DisposeAll(sentences);
            return Program.Finish(result, outDir, "e2e");
        }

        public static int RunWorkflow(string[] argv)
        {
            var args = Args.Parse(argv, 1, new[] { "app", "out" }, new string[0]);
            if (args.Error.Length > 0) return Program.Fail("workflow", args.Error);

            var outDir = Program.OutDir(args);
            Directory.CreateDirectory(outDir);
            var result = new BenchResult("workflow");
            var app = args.Get("app", "");
            result.AddData(new Dictionary<string, object>
            {
                { "app", app },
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
                var sentenceRecord = CheckShiftSentence(result, driver);
                CheckShortcutsAndSave(result, driver, sentenceRecord);
            }

            return Program.Finish(result, outDir, "workflow");
        }

        // ---- e2e helpers ------------------------------------------------------------------------

        private static List<double> RunGroup(BenchResult result, string group, List<SampleItem> items, AppDriver driver)
        {
            var totals = new List<double>();
            var failures = 0;
            foreach (var item in items)
            {
                var id = "e2e/" + group + "/" + item.Id;
                try
                {
                    var fromLine = driver.CountTimingLines();
                    using (var window = new ForegroundSample(item.Image))
                    {
                        window.ShowAndActivate();
                        var foreground = Native.GetForegroundWindow();
                        InputSim.HotkeyCtrlAltD();
                        Thread.Sleep(400);
                        InputSim.Drag(window.ScreenRect, 3);

                        Dictionary<string, object> record;
                        var got = driver.WaitTimingAfter(fromLine, out record, 15000);
                        var focusKept = Native.GetForegroundWindow() == foreground;
                        if (!got)
                        {
                            failures++;
                            result.Fail(id, "no timing.jsonl record within 15s");
                        }
                        else
                        {
                            var total = Num(record, "total");
                            totals.Add(total);
                            result.Check(focusKept, id,
                                "total=" + total.ToString("0.0") + "ms, focus kept",
                                "total=" + total.ToString("0.0") + "ms, foreground was stolen");
                        }
                        InputSim.Escape();
                        Thread.Sleep(250);
                    }
                }
                catch (Exception ex)
                {
                    failures++;
                    result.Fail(id, ex.GetType().Name + ": " + ex.Message);
                }
            }
            if (failures > 0)
                result.AddData(new Dictionary<string, object> { { group + "Failures", failures } });
            return totals;
        }

        private static void JudgeGroup(BenchResult result, string id, List<double> totals, int target, double budgetMs)
        {
            if (totals.Count == 0)
            {
                result.Fail(id, "no successful " + target + "-sample run");
                return;
            }
            var sorted = Stats.Sorted(totals);
            var p95 = Stats.NearestRank(sorted, 0.95);
            result.Check(totals.Count >= target && p95 <= budgetMs, id,
                totals.Count + " ok, p95=" + p95.ToString("0.0") + "ms <= " + budgetMs + "ms",
                totals.Count + " ok, p95=" + p95.ToString("0.0") + "ms budget=" + budgetMs + "ms");
        }

        // ---- workflow checks --------------------------------------------------------------------

        private static void CheckMultiscreen(BenchResult result, AppDriver driver)
        {
            const string id = "workflow/multiscreen";
            if (Screen.AllScreens.Length < 2)
            {
                result.Skip(id, "single monitor; multi-screen/negative-coordinate acceptance SKIP");
                return;
            }

            var secondary = Screen.AllScreens[0].Primary ? Screen.AllScreens[1] : Screen.AllScreens[0];
            var area = secondary.WorkingArea;
            try
            {
                using (var image = SyntheticSamples.Render("multi screen sample"))
                using (var window = new ForegroundSample(image, new Point(area.X + 80, area.Y + 80)))
                {
                    window.ShowAndActivate();
                    var foreground = Native.GetForegroundWindow();
                    var fromLine = driver.CountTimingLines();
                    InputSim.HotkeyCtrlAltD();
                    Thread.Sleep(400);
                    InputSim.Drag(window.ScreenRect, 3);
                    Dictionary<string, object> record;
                    var got = driver.WaitTimingAfter(fromLine, out record, 15000);
                    var focusKept = Native.GetForegroundWindow() == foreground;
                    InputSim.Escape();
                    if (!got) result.Fail(id, "no timing record from secondary screen " + area);
                    else if (!focusKept) result.Fail(id, "popup stole focus on secondary screen");
                    else result.Pass(id, "negative/secondary screen " + area + " selection recorded");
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
                    InputSim.HotkeyCtrlAltD();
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

        private static Dictionary<string, object> CheckShiftSentence(BenchResult result, AppDriver driver)
        {
            const string id = "workflow/shift_sentence";
            try
            {
                using (var image = SyntheticSamples.Render(SyntheticSamples.Sentences[0]))
                using (var window = new ForegroundSample(image))
                {
                    window.ShowAndActivate();
                    var foreground = Native.GetForegroundWindow();
                    var fromLine = driver.CountTimingLines();
                    InputSim.HotkeyCtrlAltD(true);
                    Thread.Sleep(400);
                    InputSim.Drag(window.ScreenRect, 3);
                    Dictionary<string, object> record;
                    var got = driver.WaitTimingAfter(fromLine, out record, 15000);
                    var focusKept = Native.GetForegroundWindow() == foreground;
                    if (!got)
                    {
                        result.Fail(id, "Shift+hotkey produced no timing record");
                        InputSim.Escape();
                        return null;
                    }
                    var kind = Str(record, "kind");
                    result.Check(kind == "sentence" && focusKept, id,
                        "kind=sentence, focus kept", "kind=" + kind + " focusKept=" + focusKept);
                    InputSim.Escape();
                    return record;
                }
            }
            catch (Exception ex)
            {
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
                return null;
            }
        }

        private static void CheckShortcutsAndSave(BenchResult result, AppDriver driver, Dictionary<string, object> sentenceRecord)
        {
            const string id = "workflow/shortcuts";
            try
            {
                var vocabPath = Path.Combine(driver.DataDir, "vocab.json");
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
                    var fromLine = driver.CountTimingLines();
                    InputSim.HotkeyCtrlAltD();
                    Thread.Sleep(400);
                    InputSim.Drag(window.ScreenRect, 3);
                    Dictionary<string, object> record;
                    if (!driver.WaitTimingAfter(fromLine, out record, 15000))
                    {
                        result.Fail(id, "no lookup record for the shortcut sample");
                        InputSim.Escape();
                        return;
                    }
                    savedWord = Str(record, "text");
                    InputSim.Key(0x53); // S: save
                    Thread.Sleep(400);
                    InputSim.Key(0x50); // P: play audio (best effort)
                    Thread.Sleep(300);
                    InputSim.Key(0x27); // Right
                    Thread.Sleep(150);
                    InputSim.Key(0x25); // Left
                    Thread.Sleep(150);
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

                if (!vocabExists || count == 0)
                {
                    result.Skip("workflow/save_restart_ctx", "no saved card to verify");
                    result.Skip("workflow/repeat_save_schedule", "no saved card to verify");
                    result.Skip("workflow/grading_quota_restart", "no saved card to verify");
                    return;
                }

                var store2 = new JsonStore(vocabPath);
                store2.Load();
                var item = FindSaved(store2, savedWord);
                if (item == null)
                {
                    result.Fail("workflow/save_restart_ctx", "saved card not found for " + savedWord);
                    result.Skip("workflow/repeat_save_schedule", "saved card not found");
                    result.Skip("workflow/grading_quota_restart", "saved card not found");
                    return;
                }

                var context = item.Context ?? "";
                var interval = item.Interval;
                var reps = item.Reps;
                var due = item.Due;
                result.Check(context.Length > 0, "workflow/save_restart_ctx",
                    "context restored from screen: " + ProvidersCommand.Shorten(context, 40),
                    "saved card has empty context");

                // Keep the data dir across the restart, otherwise vocab.json is deleted with the temp dir.
                var dataDir = driver.DataDir;
                driver.Stop(false);
                string restartError;
                AppDriver restarted = null;
                try
                {
                    restarted = AppDriver.Start(driver.Exe, "", 20000, out restartError, dataDir);
                    if (restarted == null)
                    {
                        result.Fail("workflow/repeat_save_schedule", "restart failed: " + restartError);
                        result.Fail("workflow/grading_quota_restart", "restart failed: " + restartError);
                        return;
                    }
                    var reloaded = new JsonStore(vocabPath);
                    reloaded.Load();
                    var afterRestart = FindSaved(reloaded, savedWord);
                    if (afterRestart == null)
                    {
                        result.Fail("workflow/repeat_save_schedule", "card lost after restart (alive=" + restarted.Alive + ")");
                        result.Fail("workflow/grading_quota_restart", "card lost after restart");
                    }
                    else
                    {
                        var kept = afterRestart.Context == context &&
                                   afterRestart.Interval == interval && afterRestart.Reps == reps;
                        result.Check(restarted.Alive && kept, "workflow/repeat_save_schedule",
                            "context and schedule survived restart (interval=" + afterRestart.Interval +
                            ", reps=" + afterRestart.Reps + ")",
                            "alive=" + restarted.Alive + " context='" + afterRestart.Context + "' interval=" +
                            afterRestart.Interval + " reps=" + afterRestart.Reps + " expected interval=" +
                            interval + " reps=" + reps);

                        int newUsed, reviewUsed;
                        reloaded.GetDailyUsed(DateTime.Now, out newUsed, out reviewUsed);
                        result.Skip("workflow/grading_quota_restart",
                            "grading keys are not part of the W3 CLI contract; SM-2 and quota covered by offline/core_store_sm2");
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

    /// <summary>Visible foreground sample window used by e2e/workflow.</summary>
    public sealed class ForegroundSample : Form
    {
        private readonly Bitmap _image;

        public ForegroundSample(Bitmap image)
            : this(image, new Point(180, 180))
        {
        }

        public ForegroundSample(Bitmap image, Point location)
        {
            _image = image;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = location;
            ClientSize = image.Size;
            BackColor = Color.White;
            DoubleBuffered = true;
            TopMost = true;
            Text = "ScreenDict bench sample";
        }

        public void ShowAndActivate()
        {
            Show();
            BringToFront();
            Activate();
            Native.SetForegroundWindow(Handle);
            var deadline = Environment.TickCount + 1000;
            while (Environment.TickCount < deadline)
            {
                Application.DoEvents();
                Thread.Sleep(10);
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
        private bool _disposed;
        private bool _stopped;

        public string Exe { get; private set; }
        public string DataDir { get; private set; }
        public string TimingPath { get { return Path.Combine(DataDir, "timing.jsonl"); } }
        public bool Alive { get { return _process != null && !_process.HasExited; } }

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
            EventWaitHandle ready = null;
            try
            {
                driver._exit = new EventWaitHandle(false, EventResetMode.ManualReset, exitName);
                ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);

                var arguments = "--data-dir \"" + driver.DataDir + "\" --ready-event " + readyName + " --exit-event " + exitName;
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
        private const byte VkControl = 0x11;
        private const byte VkMenu = 0x12;
        private const byte VkShift = 0x10;
        private const byte VkD = 0x44;
        private const byte VkEscape = 0x1B;

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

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

        public static void HotkeyCtrlAltD(bool shift = false)
        {
            keybd_event(VkControl, 0, KeyDown, UIntPtr.Zero);
            keybd_event(VkMenu, 0, KeyDown, UIntPtr.Zero);
            if (shift) keybd_event(VkShift, 0, KeyDown, UIntPtr.Zero);
            Thread.Sleep(20);
            keybd_event(VkD, 0, KeyDown, UIntPtr.Zero);
            Thread.Sleep(50);
            keybd_event(VkD, 0, KeyUp, UIntPtr.Zero);
            if (shift) keybd_event(VkShift, 0, KeyUp, UIntPtr.Zero);
            keybd_event(VkMenu, 0, KeyUp, UIntPtr.Zero);
            keybd_event(VkControl, 0, KeyUp, UIntPtr.Zero);
        }

        public static void Escape()
        {
            Key(VkEscape);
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
    }
}