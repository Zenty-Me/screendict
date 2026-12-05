using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ScreenDict.Capture;
using ScreenDict.Core;
using ScreenDict.Net;
using ScreenDict.Ocr;
using ScreenDict.UI.Popup;
using ScreenDict.UI.Selection;

namespace ScreenDict.App
{
    /// <summary>
    /// Tray master control: hotkeys, capture -> select -> OCR -> lookup -> popup pipeline,
    /// timing records, vocab persistence queue and the review window.
    /// </summary>
    internal sealed class TrayContext : ApplicationContext
    {
        private readonly object _lazyGate = new object();
        private readonly string _dataDir;
        private readonly AppSettings _settings;
        private readonly SettingsFile _settingsFile;
        private readonly JsonStore _store;
        private readonly TimingLog _timing;
        private readonly StorageQueue _storage;
        private readonly HotkeyWindow _hotkey;
        private readonly MciAudioPlayer _mci;
        private readonly NotifyIcon _tray;
        private ToolStripMenuItem _captureItem;
        private ToolStripMenuItem _quickItem;
        private ToolStripMenuItem _dueItem;
        private ToolStripMenuItem _hotkeyItem;
        private ToolStripMenuItem _staleItem;

        private SelectionForm _selection;
        private PopupForm _popup;
        private InPlaceTranslationForm _overlay;
        private ReviewForm _review;
        private QuickLauncherForm _quickLauncher;
        private LookupCoordinator _coordinator;
        private IOcrService _ocr;
        private IHttpTransport _transport;
        private YoudaoAudioProvider _audioProvider;

        private ScreenFrame _frame;
        private CancellationTokenSource _activeCts;
        private readonly List<CancellationTokenSource> _supersededCts = new List<CancellationTokenSource>();
        private readonly ManualResetEvent _shutdownSignal = new ManualResetEvent(false);
        private CancellationTokenSource _audioCts;
        private PendingPaint _pending;
        private bool _menuBuilt;
        private string _currentRawContext = "";

        private bool _replacingSelection;
        private bool _mainHotkeyRegistered;
        private IntPtr _selectionSourceWindow;
        private double _captureMs;

        private bool _vocabReadOnly;
        private bool _settingsReadOnly;
        private bool _reviewOpenPending;
        private bool _ocrUnavailableNotified;
        private bool _shuttingDown;
        private int _lookupGen;

        private FileLookupCache _lookupCache;
        private Icon _extractedIcon;
        // Generation whose loading placeholder is on screen; -1 when none is.
        private int _loadingGeneration = -1;
        // Generation that already produced a card (result or error); -1 when none is.
        private int _settledGeneration = -1;
        private RetryContext _retry;
        private OverlayRetryContext _overlayRetry;

        public TrayContext(AppOptions options)
        {
            _dataDir = options.DataDir;
            try { Directory.CreateDirectory(_dataDir); }
            catch (Exception) { }

            _settingsFile = new SettingsFile(Path.Combine(_dataDir, "settings.json"));
            AppSettings settings;
            try { settings = _settingsFile.Load(); }
            catch (Exception) { settings = new AppSettings(); _settingsReadOnly = true; }
            _settings = settings ?? new AppSettings();

            _store = new JsonStore(Path.Combine(_dataDir, "vocab.json"), _settings.DailyNewLimit, _settings.DailyReviewLimit);
            try { _store.Load(); }
            catch (Exception) { _vocabReadOnly = true; }

            // One writer for every durable store: timing, settings and the lookup cache all post here.
            _storage = new StorageQueue();
            _timing = new TimingLog(Path.Combine(_dataDir, "timing.jsonl"), _storage.TryPost);
            _hotkey = new HotkeyWindow();
            _hotkey.HotkeyPressed += OnHotkeyPressed;
            _hotkey.CancelRequested += OnCancelRequested;
            _hotkey.GenerationCancelRequested += OnGenerationCancelRequested;
            _hotkey.MciNotified += OnMciNotify;
            _mci = new MciAudioPlayer(_hotkey.Handle);

            _tray = BuildTray();
            RegisterHotkeys();
        }

        // ---------------------------------------------------------------- lifecycle

        public void WatchExit(EventWaitHandle exitEvent)
        {
            if (exitEvent == null) return;
            var thread = new Thread(delegate()
            {
                int signalled;
                try { signalled = WaitHandle.WaitAny(new WaitHandle[] { _shutdownSignal, exitEvent }); }
                catch (Exception) { return; }
                if (signalled != 1) return;
                if (_shuttingDown) return;
                _hotkey.Post(Shutdown);
            });
            thread.IsBackground = true;
            thread.Name = "ScreenDict.ExitWatch";
            thread.Start();
        }

        /// <summary>Bench hook: every set of the review event opens the review window.</summary>
        public void WatchReview(EventWaitHandle reviewEvent)
        {
            if (reviewEvent == null) return;
            var thread = new Thread(delegate()
            {
                while (true)
                {
                    int signalled;
                    try { signalled = WaitHandle.WaitAny(new WaitHandle[] { _shutdownSignal, reviewEvent }); }
                    catch (Exception) { return; }
                    if (signalled != 1) return;
                    try { reviewEvent.Reset(); }
                    catch (Exception) { return; }
                    if (_shuttingDown) return;
                    _hotkey.Post(ShowReview);
                }
            });
            thread.IsBackground = true;
            thread.Name = "ScreenDict.ReviewWatch";
            thread.Start();
        }

        public void NotifyReady(EventWaitHandle readyEvent)
        {
            if (_shuttingDown) return;
            // A taken hotkey must not look like a working one to the startup probe.
            if (_mainHotkeyRegistered && readyEvent != null)
            {
                try { readyEvent.Set(); }
                catch (Exception) { }
            }

            if (_vocabReadOnly) ShowBalloon("词库文件已损坏，原文件已保留；本次以只读模式运行。");
            if (_settingsReadOnly) ShowBalloon("设置文件已损坏，已改用默认设置；原文件已保留。");

            // Building the tray menu costs ~45ms of GDI/menu work: keep it off the ready path.
            _hotkey.Post(BuildMenu);
            _hotkey.Post(WarmUp);
        }

        /// <summary>Creates the heavy components only after the app is announced ready.</summary>
        private void WarmUp()
        {
            if (_shuttingDown) return;
            try
            {
                EnsureSelectionForm();
                EnsurePopupForm();
                EnsureReviewForm();
                EnsureQuickLauncher();
            }
            catch (Exception) { }

            Task.Run(delegate
            {
                try { EnsureOcr(); }
                catch (Exception) { }
            });
        }

        public void Shutdown()
        {
            if (_shuttingDown) return;
            _shuttingDown = true;
            _lookupGen++;
            try { _shutdownSignal.Set(); }
            catch (Exception) { }

            CancelActiveLookup();
            try { if (_selection != null && _selection.IsSelecting) _selection.CancelSelection(); }
            catch (Exception) { }
            ReleaseFrame();
            _overlayRetry = null;
            try { if (_popup != null) _popup.Dismiss(); }
            catch (Exception) { }
            try { if (_overlay != null) _overlay.Dismiss(); }
            catch (Exception) { }
            try { if (_coordinator != null) _coordinator.CancelAll(); }
            catch (Exception) { }
            try { if (_audioCts != null) _audioCts.Cancel(); }
            catch (Exception) { }
            try { if (_mci != null) _mci.Dispose(); }
            catch (Exception) { }

            _hotkey.UnregisterAll();

            if (_quickLauncher != null) { try { _quickLauncher.Dispose(); } catch (Exception) { } _quickLauncher = null; }
            if (_review != null) { try { _review.Dispose(); } catch (Exception) { } _review = null; }
            if (_popup != null) { try { _popup.Dispose(); } catch (Exception) { } _popup = null; }
            if (_overlay != null) { try { _overlay.Dispose(); } catch (Exception) { } _overlay = null; }
            if (_selection != null) { try { _selection.Dispose(); } catch (Exception) { } _selection = null; }

            // drains every cache/settings/timing write already posted, then stops the writer thread
            if (_storage != null) _storage.Dispose();
            // Only releases the log's own signal: the posted writes were drained above.
            if (_timing != null) { try { _timing.Dispose(); } catch (Exception) { } }
            if (_transport != null) { try { _transport.Dispose(); } catch (Exception) { } _transport = null; }

            if (_tray != null)
            {
                try { _tray.Visible = false; } catch (Exception) { }
                ContextMenuStrip menu = _tray.ContextMenuStrip;
                if (menu != null)
                {
                    try { _tray.ContextMenuStrip = null; } catch (Exception) { }
                    try { Font font = menu.Font; menu.Dispose(); if (font != null) font.Dispose(); } catch (Exception) { }
                }
                try { _tray.Dispose(); } catch (Exception) { }
                // Only the icon extracted from our own executable is owned here.
                if (_extractedIcon != null) { try { _extractedIcon.Dispose(); } catch (Exception) { } _extractedIcon = null; }
            }
            try { _hotkey.Dispose(); } catch (Exception) { }

            try { _shutdownSignal.Dispose(); } catch (Exception) { }
            try { ExitThread(); } catch (Exception) { }
        }

        protected override void Dispose(bool disposing)
        {
            try { Shutdown(); }
            finally { base.Dispose(disposing); }
        }

        // ---------------------------------------------------------------- tray + hotkeys

        private NotifyIcon BuildTray()
        {
            var tray = new NotifyIcon();
            tray.Icon = LoadTrayIcon();
            tray.Text = "ScreenDict";
            tray.Visible = true;
            tray.DoubleClick += delegate { ShowReview(); };
            return tray;
        }

        /// <summary>Uses the executable icon so the tray matches the shortcut; disposed on exit.</summary>
        private Icon LoadTrayIcon()
        {
            try
            {
                Icon icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (icon != null)
                {
                    _extractedIcon = icon;
                    return icon;
                }
            }
            catch (Exception) { }
            return SystemIcons.Application;
        }

        private void BuildMenu()
        {
            if (_shuttingDown || _tray == null || _menuBuilt) return;
            _menuBuilt = true;

            var menu = new ContextMenuStrip();
            menu.Font = new Font("Segoe UI", 9f);

            _captureItem = new ToolStripMenuItem("截屏翻译");
            _captureItem.Click += delegate { BeginSelection(false); };
            menu.Items.Add(_captureItem);

            _quickItem = new ToolStripMenuItem("快捷查词");
            _quickItem.Click += delegate { OpenQuickLauncher(); };
            menu.Items.Add(_quickItem);
            menu.Items.Add(new ToolStripSeparator());

            // Always opens the review window, so the vocabulary tab stays reachable at 0 due.
            _dueItem = new ToolStripMenuItem("今日复习 / 词库");
            _dueItem.Click += delegate { ShowReview(); };
            menu.Items.Add(_dueItem);
            menu.Items.Add(new ToolStripSeparator());

            _hotkeyItem = new ToolStripMenuItem("快捷键设置…");
            _hotkeyItem.Click += delegate { EditHotkey(); };
            menu.Items.Add(_hotkeyItem);

            _staleItem = new ToolStripMenuItem("允许使用缓存结果")
            {
                CheckOnClick = true,
                Checked = _settings.AllowStaleCache
            };
            _staleItem.Click += delegate { ApplyStaleCacheSetting(); };
            menu.Items.Add(_staleItem);
            menu.Items.Add(new ToolStripSeparator());

            var openDir = new ToolStripMenuItem("打开数据目录");
            openDir.Click += delegate
            {
                try { Process.Start(_dataDir); }
                catch (Exception) { }
            };
            menu.Items.Add(openDir);

            var quit = new ToolStripMenuItem("退出");
            quit.Click += delegate { Shutdown(); };
            menu.Items.Add(quit);

            _tray.ContextMenuStrip = menu;
            UpdateHotkeyCaption();
            RefreshDue();
        }

        private void UpdateHotkeyCaption()
        {
            var capture = new HotkeyChord(_settings.HotkeyModifiers, _settings.HotkeyVk);
            var quick = new HotkeyChord(_settings.QuickHotkeyModifiers, _settings.QuickHotkeyVk);
            if (_captureItem != null) _captureItem.Text = "截屏翻译 (" + capture.Format() + ")";
            if (_quickItem != null) _quickItem.Text = "快捷查词 (" + quick.Format() + ")";
            if (_hotkeyItem != null)
                _hotkeyItem.Text = "快捷键设置…  (" + capture.Format() + " / " + quick.Format() + ")";
        }

        /// <summary>Tray toggle for the stale fallback: persists at once, applies to the next lookup.</summary>
        private void ApplyStaleCacheSetting()
        {
            if (_staleItem == null) return;
            _settings.AllowStaleCache = _staleItem.Checked;
            LookupCoordinator coordinator = _coordinator;
            if (coordinator != null) coordinator.AllowStaleCache = _settings.AllowStaleCache;
            if (_settingsReadOnly) return;
            _storage.Post(delegate
            {
                try { _settingsFile.Save(_settings); }
                catch (Exception) { }
            });
        }

        private void RegisterHotkeys()
        {
            _hotkey.UnregisterAll();

            var capture = new HotkeyChord(_settings.HotkeyModifiers, _settings.HotkeyVk);
            var quick = new HotkeyChord(_settings.QuickHotkeyModifiers, _settings.QuickHotkeyVk);
            if (!capture.IsValid) capture = new HotkeyChord(HotkeyWindow.ModAlt, (int)Keys.Z);
            if (!quick.IsValid) quick = new HotkeyChord(HotkeyWindow.ModAlt, (int)Keys.Q);

            int error;
            _mainHotkeyRegistered = _hotkey.TryRegisterLogical(HotkeyWindow.LogicalCapture, capture, out error);
            if (!_mainHotkeyRegistered) ShowHotkeyFailure("截屏翻译", capture, error);

            // Secondary chord = capture + Shift, used as "force sentence translation".
            bool forceSentenceRegistered = false;
            if ((capture.Modifiers & HotkeyWindow.ModShift) == 0)
            {
                HotkeyChord derived = capture.WithShift();
                forceSentenceRegistered = _hotkey.TryRegisterLogical(HotkeyWindow.LogicalForceSentence, derived, out error);
                if (!forceSentenceRegistered) ShowHotkeyFailure("强制整句", derived, error);
            }

            if (!_hotkey.TryRegisterLogical(HotkeyWindow.LogicalQuick, quick, out error))
            {
                // 1409 also comes back when our own capture chord already owns this chord (e.g. an
                // upgraded user whose capture was Alt+Q, now the default quick hotkey).
                string internalRole = null;
                if (error == HotkeyWindow.ErrorHotkeyTaken)
                {
                    if (_mainHotkeyRegistered && quick.Equals(capture)) internalRole = "截屏";
                    else if (forceSentenceRegistered && quick.Equals(capture.WithShift())) internalRole = "强制整句";
                }
                if (internalRole != null)
                    ShowBalloon("快捷查词快捷键 " + quick.Format() + " 与" + internalRole
                        + "快捷键冲突，已暂停快捷查词，请在托盘菜单「快捷键设置…」中修改。");
                else
                    ShowHotkeyFailure("快捷查词", quick, error);
            }
        }

        private void ShowHotkeyFailure(string label, HotkeyChord chord, int error)
        {
            if (error == HotkeyWindow.ErrorHotkeyTaken)
            {
                ShowBalloon(label + "快捷键 " + chord.Format() + " 已被其他程序占用，请在托盘菜单「快捷键设置…」中更换。");
                return;
            }
            ShowBalloon(label + "快捷键 " + chord.Format() + " 注册失败（错误码 "
                + error.ToString(CultureInfo.InvariantCulture) + "），请在托盘菜单「快捷键设置…」中更换。");
        }

        private void EditHotkey()
        {
            var capture = new HotkeyChord(_settings.HotkeyModifiers, _settings.HotkeyVk);
            var quick = new HotkeyChord(_settings.QuickHotkeyModifiers, _settings.QuickHotkeyVk);
            using (var dialog = new HotkeyDialog(capture, quick, ApplyHotkeysAsync, _hotkey))
            {
                try { dialog.ShowDialog(); }
                catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
            }
        }

        /// <summary>
        /// Transactional apply for the dialog: stage on the hotkey window, persist, then commit; any
        /// failure discards the staged registrations and leaves both hotkeys and settings untouched.
        /// </summary>
        private async Task<HotkeyApplyResult> ApplyHotkeysAsync(HotkeyChord capture, HotkeyChord quick)
        {
            HotkeyApplyResult staged = _hotkey.TryStage(capture, quick);
            if (staged == null || !staged.Applied)
                return staged ?? HotkeyApplyResult.Fail("快捷键注册失败，请重试。");

            if (_settingsReadOnly)
            {
                _hotkey.DiscardStaged();
                return HotkeyApplyResult.Fail("设置文件为只读，无法保存快捷键，已保留原快捷键。");
            }

            int oldCaptureModifiers = _settings.HotkeyModifiers;
            int oldCaptureKey = _settings.HotkeyVk;
            int oldQuickModifiers = _settings.QuickHotkeyModifiers;
            int oldQuickKey = _settings.QuickHotkeyVk;
            _settings.HotkeyModifiers = capture.Modifiers;
            _settings.HotkeyVk = capture.VirtualKey;
            _settings.QuickHotkeyModifiers = quick.Modifiers;
            _settings.QuickHotkeyVk = quick.VirtualKey;

            var saved = new TaskCompletionSource<Exception>();
            _storage.Post(delegate
            {
                Exception failure = null;
                try { _settingsFile.Save(_settings); }
                catch (Exception ex) { failure = ex; }
                saved.TrySetResult(failure);
            });

            Exception saveError;
            try { saveError = await saved.Task; }
            catch (Exception ex) { saveError = ex; }

            if (saveError != null)
            {
                _settings.HotkeyModifiers = oldCaptureModifiers;
                _settings.HotkeyVk = oldCaptureKey;
                _settings.QuickHotkeyModifiers = oldQuickModifiers;
                _settings.QuickHotkeyVk = oldQuickKey;
                _hotkey.DiscardStaged();
                return HotkeyApplyResult.Fail("快捷键设置保存失败：" + saveError.Message + "；已恢复原快捷键。");
            }

            _hotkey.CommitStaged();
            UpdateHotkeyCaption();
            // The staged warning (derived Shift chord taken) must reach the dialog.
            return HotkeyApplyResult.Ok(staged.Warning ?? "");
        }

        private void RefreshDue()
        {
            int due = 0;
            try { due = _store.CountDue(DateTime.Now); }
            catch (Exception) { }

            if (_dueItem != null) _dueItem.Text = "今日复习 / 词库 (" + due.ToString(CultureInfo.InvariantCulture) + ")";
            if (_tray != null)
            {
                string text = "ScreenDict · 到期 " + due.ToString(CultureInfo.InvariantCulture);
                try { _tray.Text = text.Length > 63 ? text.Substring(0, 63) : text; }
                catch (Exception) { }
            }
        }

        private void ShowBalloon(string message)
        {
            if (_tray == null || !_tray.Visible) return;
            try { _tray.ShowBalloonTip(4000, "ScreenDict", message, ToolTipIcon.Info); }
            catch (Exception) { }
        }

        // ---------------------------------------------------------------- capture + selection

        private void OnHotkeyPressed(int id)
        {
            if (_shuttingDown) return;
            switch (id)
            {
                case HotkeyWindow.LogicalQuick:
                    OpenQuickLauncher();
                    return;
                case HotkeyWindow.LogicalForceSentence:
                    BeginSelection(true);
                    return;
                default:
                    BeginSelection(false);
                    return;
            }
        }

        /// <summary>Quick look-up box: samples the foreign source window and physical cursor, then opens the launcher.</summary>
        private void OpenQuickLauncher()
        {
            // A capture overlay or stale card is abandoned: the launcher owns the next round. The
            // overlay is closed before its frame is released, exactly like a hotkey replacement.
            try { if (_selection != null && _selection.IsSelecting) _selection.CancelSelection(); }
            catch (Exception) { }
            ReleaseFrame();

            // A slow lookup of the previous round is abandoned too: Dismiss() raises no Dismissed
            // event, so its generation would otherwise keep running and pop back up over the
            // launcher while the user types, or after the launcher was cancelled.
            _lookupGen++;
            CancelActiveLookup();
            _loadingGeneration = -1;
            try { _hotkey.DisarmCancel(); }
            catch (Exception) { }

            try { if (_popup != null && _popup.Visible) _popup.Dismiss(); }
            catch (Exception) { }
            DismissOverlaySilently();

            IntPtr sourceWindow = PopupNative.GetForegroundWindow();
            if (sourceWindow == IntPtr.Zero) sourceWindow = NativeMethods.GetForegroundWindow();
            if (IsOverlayWindow(sourceWindow)) sourceWindow = IntPtr.Zero;
            Point cursorPhysical = Cursor.Position;

            try { EnsureQuickLauncher().ShowFor(sourceWindow, cursorPhysical); }
            catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
        }

        /// <summary>Launcher handed over trimmed text: starts a lookup generation of its own.</summary>
        private void OnQuickSubmitted(string text, bool forceSentence, Rectangle launcherBounds, IntPtr sourceWindow)
        {
            if (_shuttingDown) return;
            string query = (text ?? "").Trim();
            if (query.Length == 0) return;

            _lookupGen++;
            int generation = _lookupGen;
            CancelActiveLookup();
            ReleaseFrame();

            var cts = new CancellationTokenSource();
            _activeCts = cts;

            PopupForm popup = EnsurePopupForm();
            popup.BeginLookup(generation, launcherBounds, sourceWindow);
            popup.ShowLoading(launcherBounds, sourceWindow);
            _loadingGeneration = generation;
            // Esc cancels this generation only while the source window still owns the foreground.
            _hotkey.ArmCancel(sourceWindow, generation);

            QuickLookup(generation, query, forceSentence, launcherBounds, sourceWindow, cts);
        }

        private async void QuickLookup(int generation, string text, bool forceSentence, Rectangle anchor,
            IntPtr sourceWindow, CancellationTokenSource cts)
        {
            try
            {
                // Same coordinator pipeline as the OCR path; the launcher text needs no OCR.
                bool isSentence = TextRules.IsSentence(text, forceSentence);
                await RunLookupAsync(generation, text, isSentence, anchor, sourceWindow, 0, 0,
                    Stopwatch.GetTimestamp(), cts.Token, true);
            }
            catch (Exception ex)
            {
                _pending = null;
                // A round that dies outside the pipeline must not leave the pre-show Esc hook armed.
                if (generation == _lookupGen) _hotkey.DisarmCancel();
                CrashLog.Write(_dataDir, ex);
            }
        }

        /// <summary>Esc-scoped cancel: dismisses the matching loading placeholder and supersedes the generation.</summary>
        private void OnGenerationCancelRequested(int generation)
        {
            if (_shuttingDown || generation != _lookupGen) return;
            _lookupGen++;
            CancelActiveLookup();
            try { if (_popup != null && _popup.Visible) _popup.Dismiss(); }
            catch (Exception) { }
            DismissOverlaySilently();
        }

        private void OnCancelRequested()
        {
            if (_shuttingDown) return;
            _lookupGen++;
            CancelActiveLookup();
            try { if (_popup != null && _popup.Visible) _popup.Dismiss(); }
            catch (Exception) { }
            DismissOverlaySilently();
        }

        private void BeginSelection(bool forceSentence)
        {
            // The quick launcher owns the foreground while visible; a capture round replaces it.
            try { if (_quickLauncher != null) _quickLauncher.DismissSilently(); }
            catch (Exception) { }

            // Item 8: capture timing starts at hotkey handling, not at the screen grab.
            long captureStart = Stopwatch.GetTimestamp();
            // Item 6: remember which window the user was looking at before our overlay covers it.
            SampleSourceWindow();

            _lookupGen++;
            int gen = _lookupGen;
            // Item 5: an in-flight request for the same word must survive, so the old generation is
            // only superseded here; the coordinator is asked to cancel it once OCR has a key.
            SupersedeActiveLookup();

            bool hadOverlay = false;
            try
            {
                if (_selection != null && _selection.IsSelecting)
                {
                    // Item 4: cancelling the old overlay must not bump _lookupGen and abort this round.
                    _replacingSelection = true;
                    try { _selection.CancelSelection(); }
                    finally { _replacingSelection = false; }
                    hadOverlay = true;
                }
            }
            catch (Exception) { }
            ReleaseFrame();
            try { if (_popup != null && _popup.Visible) { _popup.Dismiss(); hadOverlay = true; } }
            catch (Exception) { }
            // The in-place overlay of the previous round covers its own crop: it must be gone too.
            if (DismissOverlaySilently()) hadOverlay = true;

            // Make sure a just-dismissed overlay/popup is really gone before the screen is grabbed.
            if (hadOverlay)
            {
                Application.DoEvents();
                if (_shuttingDown || gen != _lookupGen) return;
            }

            ScreenFrame frame;
            try { frame = VirtualScreenCapture.CaptureVirtualScreen(); }
            catch (Exception ex)
            {
                CancelSupersededLookups(true);
                ShowBalloon("截屏失败: " + ex.Message);
                return;
            }
            if (frame == null)
            {
                CancelSupersededLookups(true);
                ShowBalloon("截屏失败");
                return;
            }

            _frame = frame;
            _captureMs = TimingLog.ElapsedMs(captureStart, Stopwatch.GetTimestamp());
            SelectionForm form = EnsureSelectionForm();
            try
            {
                form.BeginSelection(frame.Bitmap, frame.VirtualBounds, forceSentence,
                    delegate(Point p) { return VirtualScreenCapture.GetWindowRectAtPoint(p, form.Handle); });
            }
            catch (Exception ex)
            {
                ReleaseFrame();
                ShowBalloon("框选窗口启动失败: " + ex.Message);
            }
        }

        /// <summary>
        /// Samples the foreground window as the popup's source. A repeated hotkey fires while one of
        /// our own windows is in front, which must keep the previously sampled foreign window.
        /// </summary>
        private void SampleSourceWindow()
        {
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            if (foreground == IntPtr.Zero) { _selectionSourceWindow = IntPtr.Zero; return; }
            // The review window is a normal interactive window and stays a valid source; only the
            // transient overlays below must never become one.
            if (!IsOverlayWindow(foreground)) { _selectionSourceWindow = foreground; return; }
            // A previous round's window is stale by then, so no source check applies (0 = unchecked).
            if (_popup == null || _popup.Handle != foreground) _selectionSourceWindow = IntPtr.Zero;
        }

        private bool IsOverlayWindow(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return false;
            if (_selection != null && _selection.Handle == handle) return true;
            if (_popup != null && _popup.Handle == handle) return true;
            if (_overlay != null && _overlay.Handle == handle) return true;
            if (_quickLauncher != null && _quickLauncher.Handle == handle) return true;
            if (_hotkey != null && _hotkey.Handle == handle) return true;
            return false;
        }

        private void OnSelectionCancelled(object sender, EventArgs e)
        {
            if (_shuttingDown) return;
            if (_replacingSelection) return; // the new round owns this cancellation
            _lookupGen++;
            ReleaseFrame();
            CancelActiveLookup();
        }

        private void OnSelectionCompleted(object sender, SelectionCompletedEventArgs e)
        {
            if (_shuttingDown || e == null) return;

            int generation = _lookupGen;
            ScreenFrame frame = _frame;
            _frame = null;
            if (frame == null) return;

            double captureMs = _captureMs;
            Bitmap crop = null;
            // Same intersection as CropPhysical: the crop's own origin on the virtual desktop, so the
            // in-place overlay can put it back at the exact physical position (negative origins too).
            Rectangle cropScreenRect = Rectangle.Empty;
            try
            {
                cropScreenRect = Rectangle.Intersect(e.PhysicalRect, frame.VirtualBounds);
                crop = VirtualScreenCapture.CropPhysical(frame, e.PhysicalRect);
            }
            catch (Exception) { crop = null; }
            finally { frame.Dispose(); }

            if (crop == null) return;

            var cts = new CancellationTokenSource();
            _activeCts = cts;
            _hotkey.ArmCancel(_selectionSourceWindow, generation);
            RunPipeline(generation, crop, cropScreenRect, cts, captureMs, e.ConfirmTimestamp, e.ForceSentence,
                e.PhysicalRect, _selectionSourceWindow);
        }

        // ---------------------------------------------------------------- pipeline

        private async void RunPipeline(int generation, Bitmap crop, Rectangle cropScreenRect, CancellationTokenSource cts,
            double captureMs, long confirmTimestamp, bool forceSentence, Rectangle anchor, IntPtr sourceWindow)
        {
            CancellationToken ct = cts.Token;
            // The bitmap is released here unless the overlay takes it over below.
            Bitmap owned = crop;

            try
            {
                double ocrMs = 0;
                ErrorCode ocrError = ErrorCode.None;
                OcrLayout layout = null;

                // Starts with the pipeline, not after OCR: the user waits for both stages.
                StartLoadingHint(generation, ct, anchor, sourceWindow, confirmTimestamp);

                try
                {
                    IOcrService service = null;
                    try { service = await Task.Run(new Func<IOcrService>(EnsureOcr)); }
                    catch (Exception) { service = null; }

                    if (service == null)
                    {
                        ocrError = ErrorCode.OcrUnavailable;
                    }
                    else
                    {
                        long ocrStart = Stopwatch.GetTimestamp();
                        ILayoutOcrService layoutService = service as ILayoutOcrService;
                        if (layoutService != null)
                        {
                            LookupResult<OcrLayout> result = await layoutService.RecognizeLayoutAsync(owned, ct);
                            ocrMs = TimingLog.ElapsedMs(ocrStart, Stopwatch.GetTimestamp());
                            if (result == null) ocrError = ErrorCode.OcrUnavailable;
                            else
                            {
                                ocrError = result.Error;
                                layout = result.Value;
                            }
                        }
                        else
                        {
                            // Text-only service: grouping degrades to one block over the whole crop.
                            LookupResult<string> result = await service.RecognizeAsync(owned, ct);
                            ocrMs = TimingLog.ElapsedMs(ocrStart, Stopwatch.GetTimestamp());
                            if (result == null) ocrError = ErrorCode.OcrUnavailable;
                            else
                            {
                                ocrError = result.Error;
                                layout = new OcrLayout(result.Value, new OcrTextRegion[0]);
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    if (generation == _lookupGen) CancelSupersededLookups(true);
                    DropResult(generation);
                    return;
                }
                catch (Exception) { ocrError = ErrorCode.OcrUnavailable; }

                if (generation != _lookupGen || ct.IsCancellationRequested) { DropResult(generation); return; }
                if (layout == null) layout = new OcrLayout("", new OcrTextRegion[0]);

                string rawText = layout.Text ?? "";
                if (ocrError != ErrorCode.None || string.IsNullOrWhiteSpace(rawText))
                {
                    ShowOcrError(generation, ocrError, captureMs, ocrMs, rawText, anchor, confirmTimestamp, sourceWindow);
                    return;
                }

                // A single look-up word keeps the compact dictionary card; everything else is
                // translated in place over the crop it came from.
                if (TextRules.IsCaptureDictionaryWord(rawText, forceSentence))
                {
                    try
                    {
                        await RunLookupAsync(generation, rawText, false, anchor, sourceWindow, captureMs, ocrMs,
                            confirmTimestamp, ct, true);
                    }
                    catch (Exception ex)
                    {
                        // RunPipeline is async void: a leak here would end the process.
                        _pending = null;
                        CrashLog.Write(_dataDir, ex);
                    }
                    return;
                }

                OcrTextRegion[] blocks = ParagraphLayout.Group(layout, owned.Size);
                if (blocks == null || blocks.Length == 0)
                {
                    ShowOcrError(generation, ErrorCode.OcrEmpty, captureMs, ocrMs, rawText, anchor, confirmTimestamp,
                        sourceWindow);
                    return;
                }

                // The in-place overlay replaces the loading card: hide it silently and make a queued
                // 120 ms hint return before it paints.
                try { if (_popup != null && _popup.Visible) _popup.Dismiss(); }
                catch (Exception) { }
                try { _hotkey.DisarmCancel(); }
                catch (Exception) { }
                _settledGeneration = generation;
                _loadingGeneration = -1;

                string[] blockTexts = new string[blocks.Length];
                for (int i = 0; i < blocks.Length; i++) blockTexts[i] = blocks[i].Text ?? "";

                // This continuation runs on the UI thread, which is where the form must be touched.
                try
                {
                    InPlaceTranslationForm overlay = EnsureOverlay();
                    Bitmap transfer = owned;
                    owned = null; // The overlay owns the bitmap from here on; never dispose it twice.
                    overlay.ShowCapture(generation, transfer, cropScreenRect, sourceWindow, blocks);
                }
                catch (Exception ex)
                {
                    if (owned != null) { try { owned.Dispose(); } catch (Exception) { } owned = null; }
                    _pending = null;
                    CrashLog.Write(_dataDir, ex);
                    DropResult(generation);
                    return;
                }

                var retry = new OverlayRetryContext
                {
                    Blocks = blocks,
                    BlockTexts = blockTexts,
                    Text = rawText,
                    ScreenRect = cropScreenRect,
                    SourceWindow = sourceWindow,
                    CaptureMs = captureMs,
                    OcrMs = ocrMs,
                    ConfirmTimestamp = confirmTimestamp,
                    Generation = generation
                };
                _overlayRetry = retry;

                try
                {
                    await TranslateOverlayAsync(generation, retry, ct, true);
                }
                catch (Exception ex)
                {
                    _pending = null;
                    CrashLog.Write(_dataDir, ex);
                }
            }
            finally
            {
                // The overlay took the bitmap over on the in-place path; every other path releases it here.
                if (owned != null)
                {
                    try { owned.Dispose(); }
                    catch (Exception) { }
                }
            }
        }

        /// <summary>
        /// One in-place paragraph attempt. The caller owns the generation and the crop; a manual retry
        /// replays the stored blocks without another OCR pass.
        /// </summary>
        private async Task TranslateOverlayAsync(int generation, OverlayRetryContext retry, CancellationToken ct,
            bool useCache)
        {
            LookupResult<string[]> result = null;
            Task<LookupResult<string[]>> task = null;
            try { task = EnsureCoordinator().TranslateBlocksAsync(retry.BlockTexts, ct, useCache); }
            catch (Exception) { task = null; }

            // The hand-over is done: the superseded generations may now stop waiting.
            CancelSupersededLookups(false);

            try
            {
                if (task != null) result = await task;
            }
            catch (OperationCanceledException) { DropResult(generation); return; }
            catch (Exception) { result = null; }

            // Stale generation: drop the result and the error alike, never touch the window.
            if (generation != _lookupGen || ct.IsCancellationRequested) { DropResult(generation); return; }

            ShowOverlayResult(generation, retry, result);
        }

        /// <summary>Paints one overlay attempt and records its timing on the first painted frame.</summary>
        private void ShowOverlayResult(int generation, OverlayRetryContext retry, LookupResult<string[]> result)
        {
            InPlaceTranslationForm overlay = _overlay;
            if (overlay == null || retry == null) return;

            ErrorCode error = result == null ? ErrorCode.Network : result.Error;
            string[] translations = result == null ? null : result.Value;
            string source = result == null ? "" : (result.Source ?? "");
            double netMs = result == null ? 0 : result.NetMs;
            double decodeMs = result == null ? 0 : result.DecodeMs;

            if (error == ErrorCode.None && (translations == null || translations.Length != retry.Blocks.Length))
                error = ErrorCode.Parse;

            string text = retry.Text ?? "";
            var record = new TimingRecord
            {
                Ts = DateTime.UtcNow,
                Kind = "sentence",
                Text = text,
                Chars = text.Length,
                Capture = retry.CaptureMs,
                Ocr = retry.OcrMs,
                Net = netMs,
                Decode = decodeMs,
                Ok = error == ErrorCode.None,
                Source = source,
                Error = error
            };

            _hotkey.DisarmCancel();
            _settledGeneration = generation;
            _loadingGeneration = -1;
            _pending = new PendingPaint
            {
                Record = record,
                Generation = generation,
                RenderStart = Stopwatch.GetTimestamp(),
                ConfirmTimestamp = retry.ConfirmTimestamp
            };

            try
            {
                if (error == ErrorCode.None) overlay.ShowTranslation(generation, translations, source);
                else overlay.ShowFailure(generation, error, IsRetryableError(error));
            }
            catch (Exception ex)
            {
                _pending = null;
                CrashLog.Write(_dataDir, ex);
            }

            // A dismissed overlay must not leave a pending record behind.
            if (!overlay.Visible) _pending = null;
        }

        /// <summary>
        /// One surface for every round that produced nothing to translate: no key can be handed
        /// over, so the old attempts are dropped and the popup states the failure.
        /// </summary>
        private void ShowOcrError(int generation, ErrorCode error, double captureMs, double ocrMs, string rawText,
            Rectangle anchor, long confirmTimestamp, IntPtr sourceWindow)
        {
            CancelSupersededLookups(true);
            ErrorCode ocrError = error == ErrorCode.None ? ErrorCode.OcrEmpty : error;
            if (ocrError == ErrorCode.OcrUnavailable && !_ocrUnavailableNotified)
            {
                _ocrUnavailableNotified = true;
                ShowBalloon("OCR 语言包不可用，请在 Windows 设置中安装英文识别语言。");
            }

            var ocrRecord = new TimingRecord
            {
                Ts = DateTime.UtcNow,
                Kind = "ocr",
                Text = rawText,
                Chars = rawText.Length,
                Capture = captureMs,
                Ocr = ocrMs,
                Ok = false,
                Error = ocrError
            };
            ShowResult(generation, ocrRecord, ocrError, rawText, null, null, anchor, false, confirmTimestamp, sourceWindow);
        }

        /// <summary>Hides the overlay without its Dismissed event; true when it was visible.</summary>
        private bool DismissOverlaySilently()
        {
            _overlayRetry = null;
            InPlaceTranslationForm overlay = _overlay;
            if (overlay == null || !overlay.Visible) return false;
            try { overlay.Dismiss(); }
            catch (Exception) { }
            return true;
        }

        private void OnOverlayDismissed(object sender, EventArgs e)
        {
            _pending = null;
            OverlayRetryContext retry = _overlayRetry;
            _overlayRetry = null;
            if (_shuttingDown || retry == null) return;
            if (retry.Generation != _lookupGen) return;

            // Esc or the close button: the round is over, so a late result must not repaint.
            _lookupGen++;
            CancelActiveLookup();
        }

        private void OnOverlayRetryRequested(object sender, EventArgs e)
        {
            if (_shuttingDown) return;

            OverlayRetryContext retry = _overlayRetry;
            InPlaceTranslationForm overlay = _overlay;
            // One retry per attempt: the button disables itself, and a stale click of a superseded
            // round must not queue another generation.
            if (retry == null || overlay == null || retry.InFlight) return;
            if (retry.Generation != _lookupGen) return;

            retry.InFlight = true;
            _lookupGen++;
            int generation = _lookupGen;
            CancelActiveLookup();
            ReleaseFrame();

            // Capture and OCR do not run again: this attempt only costs the network round.
            retry.Generation = generation;
            retry.CaptureMs = 0;
            retry.OcrMs = 0;
            retry.ConfirmTimestamp = Stopwatch.GetTimestamp();
            try { overlay.BeginRetry(generation); }
            catch (Exception ex) { CrashLog.Write(_dataDir, ex); }

            var cts = new CancellationTokenSource();
            _activeCts = cts;
            _hotkey.ArmCancel(retry.SourceWindow, generation);
            RetryOverlay(generation, retry, cts);
        }

        private async void RetryOverlay(int generation, OverlayRetryContext retry, CancellationTokenSource cts)
        {
            try
            {
                await TranslateOverlayAsync(generation, retry, cts.Token, false);
            }
            catch (Exception ex)
            {
                _pending = null;
                CrashLog.Write(_dataDir, ex);
            }
            finally
            {
                retry.InFlight = false;
            }
        }

        /// <summary>
        /// Lookup stage shared by a fresh round (after OCR) and a manual retry: one single-flight
        /// request. The caller owns the loading hint.
        /// </summary>
        private async Task RunLookupAsync(int generation, string rawText, bool isSentence, Rectangle anchor,
            IntPtr sourceWindow, double captureMs, double ocrMs, long confirmTimestamp, CancellationToken ct,
            bool useCache)
        {
            ErrorCode error = ErrorCode.None;
            string source = "";
            double netMs = 0;
            double decodeMs = 0;
            WordEntry entry = null;
            string sentence = null;

            Task<LookupResult<string>> sentenceTask = null;
            Task<LookupResult<WordEntry>> wordTask = null;
            try
            {
                LookupCoordinator coordinator = EnsureCoordinator();
                // Starting the new request joins the same-key flight (subscribers 1 -> 2) or
                // cancels the old one for a different key, before the old token is cancelled.
                if (isSentence) sentenceTask = coordinator.TranslateSentenceAsync(rawText, ct, useCache);
                else wordTask = coordinator.LookupWordAsync(rawText, ct, useCache);
            }
            catch (Exception) { error = ErrorCode.Network; }

            // The hand-over is done: the superseded generations may now stop waiting.
            CancelSupersededLookups(false);

            try
            {
                if (sentenceTask != null)
                {
                    LookupResult<string> result = await sentenceTask;
                    if (result != null)
                    {
                        error = result.Error;
                        source = result.Source;
                        netMs = result.NetMs;
                        decodeMs = result.DecodeMs;
                        sentence = result.Value;
                    }
                    else error = ErrorCode.Parse;
                }
                else if (wordTask != null)
                {
                    LookupResult<WordEntry> result = await wordTask;
                    if (result != null)
                    {
                        error = result.Error;
                        source = result.Source;
                        netMs = result.NetMs;
                        decodeMs = result.DecodeMs;
                        entry = result.Value;
                    }
                    else error = ErrorCode.Parse;
                }
                else error = ErrorCode.Network;
            }
            catch (OperationCanceledException) { DropResult(generation); return; }
            catch (Exception) { error = ErrorCode.Network; }

            // Stale generation: drop result and error alike.
            if (generation != _lookupGen || ct.IsCancellationRequested) { DropResult(generation); return; }

            if (error == ErrorCode.None)
            {
                if (isSentence) { if (string.IsNullOrEmpty(sentence)) error = ErrorCode.Parse; }
                else if (entry == null || string.IsNullOrWhiteSpace(entry.Word)) error = ErrorCode.Parse;
            }

            var record = new TimingRecord
            {
                Ts = DateTime.UtcNow,
                Kind = isSentence ? "sentence" : "word",
                Text = rawText,
                Chars = rawText.Length,
                Capture = captureMs,
                Ocr = ocrMs,
                Net = netMs,
                Decode = decodeMs,
                Ok = error == ErrorCode.None,
                Source = source ?? "",
                Error = error
            };

            ShowResult(generation, record, error, rawText, entry, sentence, anchor, isSentence, confirmTimestamp, sourceWindow);
        }

        /// <summary>
        /// Shows "正在查询…" only when the whole round is still pending 120 ms after the selection
        /// was confirmed (crop + OCR included), so a memory cache hit or a fast lookup never flashes
        /// a placeholder. Generation, cancellation and the settled marker drop it once the round is over.
        /// </summary>
        private async void StartLoadingHint(int generation, CancellationToken ct, Rectangle anchor,
            IntPtr sourceWindow, long confirmTimestamp)
        {
            // Measured from the confirm click, not from this call: OCR may already have spent the budget.
            double elapsed = TimingLog.ElapsedMs(confirmTimestamp, Stopwatch.GetTimestamp());
            if (elapsed < 120)
            {
                int remaining = (int)Math.Ceiling(120 - elapsed);
                if (remaining < 1) remaining = 1;
                try { await Task.Delay(remaining, ct).ConfigureAwait(false); }
                catch (Exception) { return; }
            }

            _hotkey.Post(delegate
            {
                if (_shuttingDown || generation != _lookupGen || ct.IsCancellationRequested) return;
                if (generation == _settledGeneration) return; // card already on screen or pending

                // The user switched to another window meanwhile. The popup would silently hide
                // and let the lookup run on, so a late result could still pop up after the user
                // came back to the source window. Kill the round here instead.
                if (!IsSourceForeground(sourceWindow))
                {
                    _lookupGen++;
                    CancelActiveLookup();
                    return;
                }

                _loadingGeneration = generation;
                try
                {
                    PopupForm popup = EnsurePopupForm();
                    popup.BeginLookup(generation, anchor, sourceWindow);
                    popup.ShowLoading(anchor, sourceWindow);
                }
                catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
            });
        }

        /// <summary>
        /// True while the sampled source window (or the popup itself) still owns the foreground; a
        /// zero source means the round was never bound to a window. Must match PopupForm.ShowInternal:
        /// other in-process windows such as review or settings would otherwise hide the loading card
        /// silently and let the lookup run on, so a late result could still pop up.
        /// </summary>
        private bool IsSourceForeground(IntPtr sourceWindow)
        {
            if (sourceWindow == IntPtr.Zero) return true;
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            if (foreground == IntPtr.Zero || foreground == sourceWindow) return true;
            return _popup != null && _popup.IsHandleCreated && foreground == _popup.Handle;
        }

        // A round that ends without a card must not leave the pre-show Esc hook installed.
        private void DropResult(int generation)
        {
            if (generation != _lookupGen) return;
            _settledGeneration = generation;
            _loadingGeneration = -1;
            _hotkey.DisarmCancel();
        }

        private void ShowResult(int generation, TimingRecord record, ErrorCode error, string rawText,
            WordEntry entry, string sentence, Rectangle anchor, bool isSentence, long confirmTimestamp,
            IntPtr sourceWindow)
        {
            PopupForm popup = EnsurePopupForm();
            // Every card of this round anchors at the selection / launcher bounds of its own generation.
            // A loading card of this same generation already began it; beginning it again would reset
            // the position the user dragged the card to mid-round.
            if (_loadingGeneration != generation) popup.BeginLookup(generation, anchor, sourceWindow);

            _hotkey.DisarmCancel();
            _settledGeneration = generation;
            _loadingGeneration = -1;
            _currentRawContext = rawText ?? "";
            // Only a retryable failure keeps enough context for the inline "重试" button.
            _retry = IsRetryableError(error) && !string.IsNullOrEmpty(_currentRawContext)
                ? new RetryContext
                {
                    Text = _currentRawContext,
                    IsSentence = isSentence,
                    Anchor = anchor,
                    SourceWindow = sourceWindow
                }
                : null;
            _pending = new PendingPaint
            {
                Record = record,
                Generation = generation,
                RenderStart = Stopwatch.GetTimestamp(),
                ConfirmTimestamp = confirmTimestamp
            };

            try
            {
                if (error != ErrorCode.None)
                {
                    // All wording comes from PopupForm.ErrorText: one mapping, one wording.
                    popup.ShowError(error, "", _currentRawContext, anchor, sourceWindow, _retry != null);
                }
                else if (isSentence)
                {
                    popup.ShowSentence(_currentRawContext, sentence ?? "", anchor, record.Source, sourceWindow);
                }
                else
                {
                    bool alreadySaved = false;
                    try { alreadySaved = _store.Get(entry.Word) != null; }
                    catch (Exception) { }
                    popup.ShowWord(entry, _currentRawContext, anchor, alreadySaved, record.Source, sourceWindow);
                }
            }
            catch (Exception ex)
            {
                _pending = null;
                CrashLog.Write(_dataDir, ex);
            }

            // The popup drops the result when the user moved to another window meanwhile.
            if (!popup.Visible) _pending = null;
        }

        /// <summary>`重试` on an error card: a new generation replays the saved text, mode and anchor.</summary>
        private void OnRetryRequested(object sender, EventArgs e)
        {
            if (_shuttingDown) return;
            // Capture and clear at once: a second click must not queue another generation.
            RetryContext retry = _retry;
            _retry = null;
            if (retry == null || string.IsNullOrEmpty(retry.Text)) return;

            // The popup is WS_EX_NOACTIVATE, so the foreground is the user's current window, not the
            // one the failed round was bound to. Rebind the retry to it, otherwise the 120 ms
            // foreground check in StartLoadingHint silently cancels this explicit attempt.
            IntPtr foreground = PopupNative.GetForegroundWindow();
            if (foreground == IntPtr.Zero) foreground = NativeMethods.GetForegroundWindow();
            if (foreground != IntPtr.Zero && !IsOverlayWindow(foreground)) retry.SourceWindow = foreground;

            // Clear the old error card silently (no Dismissed event), so nothing can abort the
            // retry generation that is about to start; the loading hint or the new card replaces it.
            try { if (_popup != null && _popup.Visible) _popup.Dismiss(); }
            catch (Exception) { }

            _lookupGen++;
            int generation = _lookupGen;
            CancelActiveLookup();
            ReleaseFrame();

            var cts = new CancellationTokenSource();
            _activeCts = cts;
            _hotkey.ArmCancel(retry.SourceWindow, generation);
            RetryLookup(generation, retry, cts);
        }

        private async void RetryLookup(int generation, RetryContext retry, CancellationTokenSource cts)
        {
            try
            {
                // Capture and OCR do not run again, so they cost nothing on this attempt.
                long started = Stopwatch.GetTimestamp();
                StartLoadingHint(generation, cts.Token, retry.Anchor, retry.SourceWindow, started);
                await RunLookupAsync(generation, retry.Text, retry.IsSentence, retry.Anchor, retry.SourceWindow,
                    0, 0, started, cts.Token, false);
            }
            catch (Exception ex)
            {
                _pending = null;
                CrashLog.Write(_dataDir, ex);
            }
        }

        private void OnFirstResultPainted(object sender, long paintedTimestamp)
        {
            PendingPaint pending = _pending;
            _pending = null;
            if (pending == null) return;
            if (pending.Generation != _lookupGen) return;

            TimingRecord record = pending.Record;
            record.Render = TimingLog.ElapsedMs(pending.RenderStart, paintedTimestamp);
            record.Total = record.Capture + TimingLog.ElapsedMs(pending.ConfirmTimestamp, paintedTimestamp);
            if (!_shuttingDown) _timing.Append(record);
        }

        // ---------------------------------------------------------------- popup actions

        private void OnPopupDismissed(object sender, EventArgs e)
        {
            _pending = null;
            if (_loadingGeneration != _lookupGen) return;
            // The placeholder was closed (Esc, click away or source window lost): the late result
            // must not reopen the popup.
            _loadingGeneration = -1;
            _lookupGen++;
            CancelActiveLookup();
        }

        private void OnSaveRequested(object sender, EventArgs e)
        {
            PopupForm popup = _popup;
            if (popup == null) return;
            WordEntry entry = popup.CurrentWord;
            if (entry == null || string.IsNullOrEmpty(entry.Word)) return;

            if (_vocabReadOnly)
            {
                popup.SetStatusMessage("词库文件损坏，已进入只读模式，无法保存。");
                return;
            }

            string key = TextRules.NormalizeWordKey(entry.Word);
            if (string.IsNullOrEmpty(key)) key = entry.Word;
            // A receipt that arrives after another lookup must not paint that newer card.
            int savedGeneration = _lookupGen;
            string savedKey = key;

            var item = new VocabItem
            {
                Word = key,
                Phone = !string.IsNullOrEmpty(entry.UsPhone) ? entry.UsPhone : entry.UkPhone,
                Definitions = entry.Definitions,
                Context = _currentRawContext // the OCR text of this lookup, never a dictionary example
            };

            _storage.Post(delegate
            {
                try
                {
                    _store.UpsertAndSave(item);
                    _hotkey.Post(delegate
                    {
                        if (_shuttingDown) return;
                        if (IsPopupShowingWord(savedKey, savedGeneration)) _popup.SetSavedState(true);
                        RefreshDue();
                    });
                }
                catch (Exception ex)
                {
                    string message = ex.Message;
                    _hotkey.Post(delegate
                    {
                        if (_shuttingDown) return;
                        if (IsPopupShowingWord(savedKey, savedGeneration)) _popup.SetStatusMessage("保存失败: " + message);
                    });
                }
            });
        }

        /// <summary>True only while the popup still shows the same word in the same generation.</summary>
        private bool IsPopupShowingWord(string key, int generation)
        {
            PopupForm current = _popup;
            if (current == null || !current.Visible || generation != _lookupGen) return false;
            if (string.IsNullOrEmpty(key)) return false;
            WordEntry word = current.CurrentWord;
            if (word == null) return false;
            return string.Equals(TextRules.NormalizeWordKey(word.Word), key, StringComparison.Ordinal);
        }

        private void OnPopupAudioRequested(object sender, EventArgs e)
        {
            WordEntry entry = _popup != null ? _popup.CurrentWord : null;
            if (entry == null) return;
            // Bind the status to the card that asked for the audio.
            PlayAudio(entry.Word, false, _lookupGen);
        }

        private void OnReviewAudioRequested(object sender, string word)
        {
            PlayAudio(word, true, 0);
        }

        private void PlayAudio(string word, bool fromReview, int generation)
        {
            if (_shuttingDown || string.IsNullOrEmpty(word)) return;
            string key = TextRules.NormalizeWordKey(word);
            if (string.IsNullOrEmpty(key)) key = word;

            CancelAudio();
            var cts = new CancellationTokenSource();
            _audioCts = cts;
            CancellationToken ct = cts.Token;
            YoudaoAudioProvider provider = EnsureAudioProvider();
            bool us = _settings.UsAudio;
            MciAudioPlayer player = _mci;

            Task.Run(async delegate
            {
                try
                {
                    LookupResult<string> result = await provider.FetchAsync(word, us, ct);
                    if (result == null || result.Error != ErrorCode.None || string.IsNullOrEmpty(result.Value))
                    {
                        PostAudioStatus("发音暂不可用", fromReview, generation, key);
                        return;
                    }
                    if (ct.IsCancellationRequested) return;
                    string path = result.Value;
                    // MCI aliases are owned by the thread that opened them: play on the UI thread.
                    _hotkey.Post(delegate
                    {
                        if (_shuttingDown || ct.IsCancellationRequested) return;
                        if (!player.Play(path)) PostAudioStatus("发音暂不可用", fromReview, generation, key);
                    });
                }
                catch (Exception)
                {
                    PostAudioStatus("发音暂不可用", fromReview, generation, key);
                }
            });
        }

        private void PostAudioStatus(string message, bool fromReview, int generation, string key)
        {
            _hotkey.Post(delegate
            {
                if (_shuttingDown) return;
                if (fromReview)
                {
                    if (_review != null && _review.Visible) _review.SetAudioStatus(message);
                    return;
                }
                if (IsPopupShowingWord(key, generation)) _popup.SetStatusMessage(message);
            });
        }

        private void CancelAudio()
        {
            CancellationTokenSource cts = _audioCts;
            _audioCts = null;
            if (cts == null) return;
            try { cts.Cancel(); }
            catch (Exception) { }
        }

        private void OnMciNotify(int status, int deviceId)
        {
            try { _mci.HandleNotify(status, deviceId); }
            catch (Exception) { }
        }

        // ---------------------------------------------------------------- review

        private void ShowReview()
        {
            if (_shuttingDown) return;
            if (_reviewOpenPending) return;

            ReviewForm form = _review;
            if (form != null && form.Visible)
            {
                try { form.Activate(); }
                catch (Exception) { }
                return;
            }

            _reviewOpenPending = true;
            // The snapshot must run after every queued grade/undo/delete/auto-audio write: read on
            // the UI thread it would show stale data while a save is still in flight.
            _storage.Post(delegate
            {
                // The vocabulary tab must be reachable even on a day with nothing due, so the session
                // always opens and carries every saved word as well.
                DateTime now = DateTime.Now;
                VocabItem[] due;
                VocabItem[] all;
                int newUsed;
                int reviewUsed;
                try
                {
                    due = _store.Due(now, 200);
                    all = _store.All();
                    _store.GetDailyUsed(now, out newUsed, out reviewUsed);
                }
                catch (Exception)
                {
                    due = new VocabItem[0];
                    all = new VocabItem[0];
                    newUsed = 0;
                    reviewUsed = 0;
                }

                var usage = new DailyUsage(now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    newUsed, reviewUsed);
                int newLimit = _settings.DailyNewLimit;
                int reviewLimit = _settings.DailyReviewLimit;
                bool autoAudio = _settings.ReviewAutoAudio;

                _hotkey.Post(delegate
                {
                    _reviewOpenPending = false;
                    if (_shuttingDown) return;
                    try
                    {
                        ReviewForm opened = EnsureReviewForm();
                        if (opened.Visible)
                        {
                            opened.Activate();
                            return;
                        }
                        opened.ShowSession(due, all, usage, newLimit, reviewLimit, autoAudio,
                            ReviewSchedule.Preview);
                    }
                    catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
                });
            });
        }

        private void OnGradeSubmitted(object sender, ReviewGradeEventArgs e)
        {
            if (_shuttingDown || e == null) return;

            if (_vocabReadOnly)
            {
                PostGradeResult(null, "词库文件损坏，只读模式无法保存。");
                return;
            }

            string word = e.Word;
            int quality = e.Quality;
            bool countQuota = e.CountQuota;

            _storage.Post(delegate
            {
                GradeReceipt receipt = null;
                string error = null;
                try { receipt = _store.GradeAndSave(word, quality, DateTime.Now, countQuota); }
                catch (Exception ex) { error = ex.Message; }
                PostGradeResult(receipt, error);
            });
        }

        private void PostGradeResult(GradeReceipt receipt, string error)
        {
            _hotkey.Post(delegate
            {
                if (_shuttingDown) return;
                ReviewForm form = _review;
                if (form == null || form.IsDisposed) return;
                try { form.OnGradePersisted(receipt, error); }
                catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
                RefreshDue();
            });
        }

        private void OnUndoRequested(GradeSnapshot snapshot)
        {
            if (_shuttingDown || snapshot == null) return;

            if (_vocabReadOnly)
            {
                PostUndoResult(false, "词库文件损坏，只读模式无法保存。");
                return;
            }

            _storage.Post(delegate
            {
                bool ok = false;
                string error = null;
                try { _store.RestoreSnapshot(snapshot); ok = true; }
                catch (Exception ex) { error = ex.Message; }
                PostUndoResult(ok, error);
            });
        }

        private void PostUndoResult(bool ok, string error)
        {
            _hotkey.Post(delegate
            {
                if (_shuttingDown) return;
                ReviewForm form = _review;
                if (form == null || form.IsDisposed) return;
                try { form.OnUndoPersisted(ok, error); }
                catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
                RefreshDue();
            });
        }

        private void OnDeleteRequested(string word)
        {
            if (_shuttingDown || string.IsNullOrEmpty(word)) return;

            if (_vocabReadOnly)
            {
                PostDeleteResult(word, false, "词库文件损坏，只读模式无法保存。");
                return;
            }

            _storage.Post(delegate
            {
                bool ok = false;
                string error = null;
                try { ok = _store.DeleteAndSave(word); }
                catch (Exception ex) { error = ex.Message; }
                PostDeleteResult(word, ok, error);
            });
        }

        private void PostDeleteResult(string word, bool ok, string error)
        {
            _hotkey.Post(delegate
            {
                if (_shuttingDown) return;
                ReviewForm form = _review;
                if (form == null || form.IsDisposed) return;
                try { form.OnDeletePersisted(word, ok, error); }
                catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
                RefreshDue();
            });
        }

        private void OnReviewAutoAudioChanged(bool enabled)
        {
            if (_shuttingDown) return;
            if (_settingsReadOnly)
            {
                PostAudioSettingResult(false, "设置文件为只读，发音偏好未保存。");
                return;
            }

            _storage.Post(delegate
            {
                // The live settings object is only touched after the file write succeeded, so a
                // failed save can never be shown back as the chosen preference.
                AppSettings candidate = CloneSettings(_settings);
                candidate.ReviewAutoAudio = enabled;
                bool ok = true;
                string error = null;
                try { _settingsFile.Save(candidate); }
                catch (Exception ex) { ok = false; error = ex.Message; }
                if (ok) _settings.ReviewAutoAudio = enabled;
                PostAudioSettingResult(ok, error);
            });
        }

        private static AppSettings CloneSettings(AppSettings source)
        {
            return new AppSettings
            {
                HotkeyModifiers = source.HotkeyModifiers,
                HotkeyVk = source.HotkeyVk,
                QuickHotkeyModifiers = source.QuickHotkeyModifiers,
                QuickHotkeyVk = source.QuickHotkeyVk,
                ReviewAutoAudio = source.ReviewAutoAudio,
                DailyNewLimit = source.DailyNewLimit,
                DailyReviewLimit = source.DailyReviewLimit,
                UsAudio = source.UsAudio,
                OutfoxSearchUserId = source.OutfoxSearchUserId,
                AllowStaleCache = source.AllowStaleCache
            };
        }

        private void PostAudioSettingResult(bool ok, string error)
        {
            _hotkey.Post(delegate
            {
                if (_shuttingDown) return;
                ReviewForm form = _review;
                if (form == null || form.IsDisposed) return;
                try { form.OnAudioSettingPersisted(ok, error); }
                catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
            });
        }

        // ---------------------------------------------------------------- lazy graph

        private SelectionForm EnsureSelectionForm()
        {
            SelectionForm form = _selection;
            if (form != null) return form;
            lock (_lazyGate)
            {
                if (_selection == null)
                {
                    var created = new SelectionForm();
                    created.SelectionCompleted += OnSelectionCompleted;
                    created.SelectionCancelled += OnSelectionCancelled;
                    _selection = created;
                }
                return _selection;
            }
        }

        private PopupForm EnsurePopupForm()
        {
            PopupForm form = _popup;
            if (form != null) return form;
            lock (_lazyGate)
            {
                if (_popup == null)
                {
                    var created = new PopupForm();
                    created.SaveRequested += OnSaveRequested;
                    created.AudioRequested += OnPopupAudioRequested;
                    created.Dismissed += OnPopupDismissed;
                    created.FirstResultPainted += OnFirstResultPainted;
                    created.RetryRequested += OnRetryRequested;
                    _popup = created;
                }
                return _popup;
            }
        }

        private InPlaceTranslationForm EnsureOverlay()
        {
            InPlaceTranslationForm form = _overlay;
            if (form != null) return form;
            lock (_lazyGate)
            {
                if (_overlay == null)
                {
                    var created = new InPlaceTranslationForm();
                    created.Dismissed += OnOverlayDismissed;
                    created.RetryRequested += OnOverlayRetryRequested;
                    created.FirstResultPainted += OnFirstResultPainted;
                    _overlay = created;
                }
                return _overlay;
            }
        }

        private QuickLauncherForm EnsureQuickLauncher()
        {
            QuickLauncherForm form = _quickLauncher;
            if (form != null) return form;
            lock (_lazyGate)
            {
                if (_quickLauncher == null)
                {
                    var created = new QuickLauncherForm();
                    created.Submitted += OnQuickSubmitted;
                    _quickLauncher = created;
                }
                return _quickLauncher;
            }
        }

        private ReviewForm EnsureReviewForm()
        {
            ReviewForm form = _review;
            if (form != null) return form;
            lock (_lazyGate)
            {
                if (_review == null)
                {
                    var created = new ReviewForm();
                    created.GradeSubmitted += OnGradeSubmitted;
                    created.AudioRequested += OnReviewAudioRequested;
                    created.UndoRequested += OnUndoRequested;
                    created.DeleteRequested += OnDeleteRequested;
                    created.AutoAudioChanged += OnReviewAutoAudioChanged;
                    _review = created;
                }
                return _review;
            }
        }

        private IOcrService EnsureOcr()
        {
            lock (_lazyGate)
            {
                if (_ocr == null) _ocr = new WindowsOcrService();
                return _ocr;
            }
        }

        private IHttpTransport EnsureTransport()
        {
            lock (_lazyGate)
            {
                if (_transport == null) _transport = new WinHttpTransport();
                return _transport;
            }
        }

        private LookupCoordinator EnsureCoordinator()
        {
            lock (_lazyGate)
            {
                if (_coordinator == null)
                {
                    IHttpTransport transport = EnsureTransport();
                    _coordinator = new LookupCoordinator(
                        new YoudaoWordProvider(transport),
                        new YoudaoSentenceProvider(transport,
                            delegate { return _settings.OutfoxSearchUserId; },
                            OnUserIdChanged),
                        EnsureLookupCache(),
                        cacheCapacity: 200);
                    _coordinator.AllowStaleCache = _settings.AllowStaleCache;
                }
                return _coordinator;
            }
        }

        /// <summary>Lazy on purpose: startup must not touch the cache file or start its writer.</summary>
        private FileLookupCache EnsureLookupCache()
        {
            if (_lookupCache == null)
            {
                // Same single-writer queue as settings and timing: never two writers on one file.
                _lookupCache = new FileLookupCache(Path.Combine(_dataDir, "lookup-cache.json"), _storage.TryPost);
            }
            return _lookupCache;
        }

        private YoudaoAudioProvider EnsureAudioProvider()
        {
            lock (_lazyGate)
            {
                if (_audioProvider == null) _audioProvider = new YoudaoAudioProvider(EnsureTransport());
                return _audioProvider;
            }
        }

        private void OnUserIdChanged(string userId)
        {
            _settings.OutfoxSearchUserId = userId ?? "";
            if (_settingsReadOnly || _shuttingDown) return;

            _storage.Post(delegate
            {
                try { _settingsFile.Save(_settings); }
                catch (Exception) { }
            });
        }

        // ---------------------------------------------------------------- helpers

        private void CancelActiveLookup()
        {
            CancellationTokenSource cts = _activeCts;
            _activeCts = null;
            _pending = null;
            _loadingGeneration = -1;
            if (cts != null)
            {
                // Cancelled, not disposed: an await may still be registering on the token.
                try { cts.Cancel(); }
                catch (Exception) { }
            }
            CancelSupersededLookups(true);
            try { _hotkey.DisarmCancel(); }
            catch (Exception) { }
        }

        /// <summary>
        /// Hands the in-flight request of the previous round over without cancelling it yet: the
        /// coordinator can still attach the new lookup to the same flight while OCR runs.
        /// </summary>
        private void SupersedeActiveLookup()
        {
            CancellationTokenSource cts = _activeCts;
            _activeCts = null;
            _pending = null;
            _loadingGeneration = -1;
            if (cts != null) _supersededCts.Add(cts);
            try { _hotkey.DisarmCancel(); }
            catch (Exception) { }
        }

        /// <summary>
        /// Cancels the tokens of superseded rounds. With <paramref name="cancelCoordinator"/> false the
        /// coordinator keeps running: the current round already joined (or replaced) the flight.
        /// </summary>
        private void CancelSupersededLookups(bool cancelCoordinator)
        {
            if (_supersededCts.Count > 0)
            {
                CancellationTokenSource[] pending = _supersededCts.ToArray();
                _supersededCts.Clear();
                for (int i = 0; i < pending.Length; i++)
                {
                    try { pending[i].Cancel(); }
                    catch (Exception) { }
                }
            }

            if (!cancelCoordinator) return;
            try { if (_coordinator != null) _coordinator.CancelAll(); }
            catch (Exception) { }
        }

        private void ReleaseFrame()
        {
            ScreenFrame frame = _frame;
            _frame = null;
            if (frame == null) return;
            try { frame.Dispose(); }
            catch (Exception) { }
        }

        /// <summary>Only failures that a second attempt can plausibly fix offer the retry button.</summary>
        private static bool IsRetryableError(ErrorCode error)
        {
            switch (error)
            {
                case ErrorCode.Network:
                case ErrorCode.Timeout:
                case ErrorCode.RateLimited:
                case ErrorCode.HttpRejected:
                case ErrorCode.KeyPoisoned:
                    return true;
                default:
                    return false;
            }
        }

        private sealed class RetryContext
        {
            public string Text;
            public bool IsSentence;
            public Rectangle Anchor;
            public IntPtr SourceWindow;
        }

        private sealed class OverlayRetryContext
        {
            public OcrTextRegion[] Blocks;
            public string[] BlockTexts;
            public string Text;
            public Rectangle ScreenRect;
            public IntPtr SourceWindow;
            public double CaptureMs;
            public double OcrMs;
            public long ConfirmTimestamp;
            public int Generation;
            public bool InFlight;
        }

        private sealed class PendingPaint
        {
            public TimingRecord Record;
            public int Generation;
            public long RenderStart;
            public long ConfirmTimestamp;
        }

        private static class NativeMethods
        {
            [DllImport("user32.dll")]
            public static extern IntPtr GetForegroundWindow();
        }
    }
}