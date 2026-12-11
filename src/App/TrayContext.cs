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
using Microsoft.Win32;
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
        /// <summary>Which surface a lookup card belongs to; threaded through every callback.</summary>
        private enum ResultHost
        {
            CapturePopup,
            QuickLauncher
        }

        private readonly object _lazyGate = new object();
        private readonly AppOptions _options;
        private readonly string _dataDir;
        private readonly AppSettings _settings;
        private readonly SettingsFile _settingsFile;
        // Last settings snapshot written to disk; only the storage queue thread advances it, so every
        // queued mutation merges into the newest committed values instead of a stale full snapshot.
        private AppSettings _committedSettings;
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
        private ToolStripMenuItem _translationItem;
        private ToolStripMenuItem _staleItem;
        private ToolStripMenuItem _startupItem;
        private ToolStripMenuItem _usAudioItem;
        private ToolStripMenuItem _updateItem;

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
        private CancellationTokenSource _updateCts;
        private bool _updateInProgress;
        private PendingPaint _pending;
        private bool _menuBuilt;
        // Context per host: a launcher card and a capture card must never read each other's text.
        private string _popupRawContext = "";
        private string _launcherRawContext = "";
        // Source window sampled when the launcher opened; QuickLauncherForm keeps its own copy.
        private IntPtr _quickSourceWindow;
        private bool _startupTogglePending;
        // Monotonic per-toggle versions: a superseded click may neither apply nor revert its menu box.
        private int _staleCacheToggleVersion;
        private int _usAudioToggleVersion;

        private bool _replacingSelection;
        private bool _mainHotkeyRegistered;
        private IntPtr _selectionSourceWindow;
        private double _captureMs;

        private bool _vocabReadOnly;
        private bool _settingsReadOnly;
        private bool _reviewOpenPending;
        private bool _ocrUnavailableNotified;
        private bool _shuttingDown;
        private bool _readyReached;
        // One-shot idle hook that builds the popup's WPF island after the current UI queue drain.
        private EventHandler _popupWarmUpIdle;
        // UI work that arrived before the first Idle is announced, replayed once at WarmUp entrance.
        // Touched from the UI thread only: hotkey WndProc, tray events and the posted review request.
        private readonly Queue<Action> _preReadyActions = new Queue<Action>();
        private int _lookupGen;

        private FileLookupCache _lookupCache;
        private CancellationTokenSource _audioPrefetchCts;
        private Icon _extractedIcon;
        // Generation whose loading placeholder is on screen; -1 when none is.
        private int _loadingGeneration = -1;
        // Generation that already produced a card (result or error); -1 when none is.
        private int _settledGeneration = -1;
        private RetryContext _retry;
        private OverlayRetryContext _overlayRetry;

        public TrayContext(AppOptions options)
        {
            _options = options;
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

            _committedSettings = CloneSettings(_settings);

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

            // Announced ready: entrypoints that can also fire from the constructor now run directly.
            _readyReached = true;

            if (_vocabReadOnly) ShowBalloon("词库文件已损坏，原文件已保留；本次以只读模式运行。");
            if (_settingsReadOnly) ShowBalloon("设置文件已损坏，已改用默认设置；原文件已保留。");
            if (_options.CleanupUpdate) SelfUpdater.CleanupArtifactsAsync(Application.ExecutablePath);
            if (!string.IsNullOrEmpty(_options.UpdatedFromVersion))
            {
                string ver = UpdatePolicy.FormatVersion(UpdatePolicy.ReadAssemblyVersion(typeof(Program).Assembly));
                ShowBalloon("已更新至 v" + ver + "。");
            }

            // Building the tray menu costs ~45ms of GDI/menu work: keep it off the ready path.
            _hotkey.Post(BuildMenu);
            _hotkey.Post(WarmUp);

            // One reconciliation per start, whatever the ready probe did: the registry is the truth.
            PostStartupSelfHeal();
        }

        /// <summary>Creates the heavy components only after the app is announced ready.</summary>
        private void WarmUp()
        {
            if (_shuttingDown) return;
            DrainPreReadyActions();
            try
            {
                EnsureSelectionForm();
                EnsurePopupForm();
                EnsureReviewForm();
                EnsureQuickLauncher();
            }
            catch (Exception) { }

            // The popup's WPF island is built on a later idle turn: the current DrainUiQueue call
            // returns to the Win32 message loop first, so a Shutdown or hotkey posted earlier still
            // wins and the first lookup does not pay for assembly loading or layout.
            if (!_shuttingDown && _popupWarmUpIdle == null)
            {
                EventHandler onIdle = null;
                onIdle = delegate
                {
                    Application.Idle -= onIdle;
                    if (ReferenceEquals(_popupWarmUpIdle, onIdle)) _popupWarmUpIdle = null;
                    if (_shuttingDown) return;
                    PopupForm popup = _popup;
                    if (popup == null) return;
                    try { popup.WarmUp(); }
                    catch (Exception) { }
                };
                _popupWarmUpIdle = onIdle;
                Application.Idle += onIdle;
            }

            Task.Run(delegate
            {
                try { EnsureOcr(); }
                catch (Exception) { }
                try { EnsureLookupCache().Preload(); }
                catch (Exception) { }
                try { WarmUpTransport(); }
                catch (Exception) { }
            });
        }

        /// <summary>
        /// Replays the requests held while starting, in arrival order. Each one leaves the queue
        /// before it runs, so it executes at most once, and one failure cannot drop the others.
        /// </summary>
        private void DrainPreReadyActions()
        {
            while (_preReadyActions.Count > 0)
            {
                Action action = _preReadyActions.Dequeue();
                try { action(); }
                catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
            }
        }

        public void Shutdown()
        {
            if (_shuttingDown) return;
            _shuttingDown = true;
            // Exiting before the idle hook fired: unsubscribe it so no WPF work runs on the way out.
            if (_popupWarmUpIdle != null)
            {
                Application.Idle -= _popupWarmUpIdle;
                _popupWarmUpIdle = null;
            }
            // Exiting before WarmUp: requests that never ran are discarded, not executed on the way out.
            _preReadyActions.Clear();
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
            CancelAudioPrefetch();
            try { if (_updateCts != null) _updateCts.Cancel(); }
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

            // Always opens the review window, so the vocabulary tab stays reachable at 0 due.
            _dueItem = new ToolStripMenuItem("今日复习 / 词库");
            _dueItem.Click += delegate { ShowReview(); };
            menu.Items.Add(_dueItem);
            menu.Items.Add(new ToolStripSeparator());

            var settingsItem = new ToolStripMenuItem("设置");
            menu.Items.Add(settingsItem);

            // The checkmark mirrors the registry, never the click: enable can be refused by Windows.
            _startupItem = new ToolStripMenuItem("开机自启")
            {
                CheckOnClick = false,
                Checked = _settings.RunAtStartup
            };
            _startupItem.Click += delegate { ToggleRunAtStartup(); };
            settingsItem.DropDownItems.Add(_startupItem);

            _staleItem = new ToolStripMenuItem("允许使用缓存结果")
            {
                CheckOnClick = true,
                Checked = _settings.AllowStaleCache
            };
            _staleItem.Click += delegate { ApplyStaleCacheSetting(); };
            settingsItem.DropDownItems.Add(_staleItem);

            // Takes effect on the next playback; no restart needed.
            _usAudioItem = new ToolStripMenuItem("优先美式发音")
            {
                CheckOnClick = true,
                Checked = _settings.UsAudio
            };
            _usAudioItem.Click += delegate { ApplyUsAudioSetting(); };
            settingsItem.DropDownItems.Add(_usAudioItem);

            _hotkeyItem = new ToolStripMenuItem("快捷键设置…");
            _hotkeyItem.Click += delegate { EditHotkey(); };
            settingsItem.DropDownItems.Add(_hotkeyItem);

            _translationItem = new ToolStripMenuItem("翻译源设置…");
            _translationItem.Click += delegate { EditTranslationSettings(); };
            settingsItem.DropDownItems.Add(_translationItem);
            settingsItem.DropDownItems.Add(new ToolStripSeparator());

            var openDir = new ToolStripMenuItem("打开数据目录");
            openDir.Click += delegate
            {
                try { Process.Start(_dataDir); }
                catch (Exception) { }
            };
            settingsItem.DropDownItems.Add(openDir);

            _updateItem = new ToolStripMenuItem("检查更新…");
            _updateItem.Click += delegate { CheckForUpdates(); };
            menu.Items.Add(_updateItem);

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
        }

        /// <summary>
        /// Tray toggle for the stale fallback: applies to the next lookup. The live flag and the
        /// checkmark move only once the write committed, so memory never drifts from settings.json.
        /// </summary>
        private void ApplyStaleCacheSetting()
        {
            if (_staleItem == null) return;
            bool enabled = _staleItem.Checked;
            if (_settingsReadOnly)
            {
                _staleItem.Checked = _settings.AllowStaleCache;
                ShowBalloon("设置文件为只读，缓存偏好未保存。");
                return;
            }

            int version = ++_staleCacheToggleVersion;
            PostSettingsMutation(
                delegate(AppSettings candidate) { candidate.AllowStaleCache = enabled; },
                null,
                delegate(Exception failure)
                {
                    // Read on the storage thread: the last snapshot that actually reached disk.
                    PostStaleCacheToggleReceipt(version, _committedSettings.AllowStaleCache, failure);
                });
        }

        /// <summary>
        /// Tray toggle for the pronunciation accent: applies to the next playback. Same receipt
        /// rule as the stale-cache toggle.
        /// </summary>
        private void ApplyUsAudioSetting()
        {
            if (_usAudioItem == null) return;
            bool enabled = _usAudioItem.Checked;
            if (_settingsReadOnly)
            {
                _usAudioItem.Checked = _settings.UsAudio;
                ShowBalloon("设置文件为只读，发音偏好未保存。");
                return;
            }

            int version = ++_usAudioToggleVersion;
            PostSettingsMutation(
                delegate(AppSettings candidate) { candidate.UsAudio = enabled; },
                null,
                delegate(Exception failure)
                {
                    PostUsAudioToggleReceipt(version, _committedSettings.UsAudio, failure);
                });
        }

        // Receipts arrive on the storage thread; the checkmark and the live flag move on the UI
        // thread, and only for the latest click: a superseded toggle is silently dropped.
        // <paramref name="committed"/> is the value on disk, so a failed save reverts instead of
        // leaving the menu and the live setting ahead of settings.json.
        private void PostStaleCacheToggleReceipt(int version, bool committed, Exception failure)
        {
            try
            {
                _hotkey.Post(delegate
                {
                    if (_shuttingDown || version != _staleCacheToggleVersion) return;
                    _settings.AllowStaleCache = committed;
                    LookupCoordinator coordinator = _coordinator;
                    if (coordinator != null) coordinator.AllowStaleCache = committed;
                    if (_staleItem != null) _staleItem.Checked = committed;
                    if (failure != null) ShowBalloon("缓存设置保存失败：" + failure.Message + "；已恢复原设置。");
                });
            }
            catch (Exception) { }
        }

        private void PostUsAudioToggleReceipt(int version, bool committed, Exception failure)
        {
            try
            {
                _hotkey.Post(delegate
                {
                    if (_shuttingDown || version != _usAudioToggleVersion) return;
                    _settings.UsAudio = committed;
                    if (_usAudioItem != null) _usAudioItem.Checked = committed;
                    if (failure != null) ShowBalloon("发音偏好设置保存失败：" + failure.Message + "；已恢复原设置。");
                });
            }
            catch (Exception) { }
        }

        // ---------------------------------------------------------------- settings + startup

        /// <summary>
        /// Queues one settings change on the storage thread. The change is applied to the last
        /// committed snapshot, never to the live object, so a stale full snapshot cannot win.
        /// <paramref name="onCommitted"/> runs on that same thread right after the commit or the
        /// failure, so callers can hand results on in strict post order.
        /// </summary>
        private void PostSettingsMutation(Action<AppSettings> mutate, TaskCompletionSource<Exception> completion,
            Action<Exception> onCommitted = null)
        {
            if (_settingsReadOnly)
            {
                if (completion != null) completion.TrySetResult(null);
                if (onCommitted != null) onCommitted(null);
                return;
            }

            _storage.Post(delegate
            {
                AppSettings candidate = CloneSettings(_committedSettings);
                Exception failure = null;
                try
                {
                    mutate(candidate);
                    _settingsFile.Save(candidate);
                    _committedSettings = candidate;
                }
                catch (Exception ex) { failure = ex; }
                if (completion != null) completion.TrySetResult(failure);
                if (onCommitted != null) onCommitted(failure);
            });
        }

        private Task<Exception> PostSettingsMutationAsync(Action<AppSettings> mutate)
        {
            var completion = new TaskCompletionSource<Exception>();
            PostSettingsMutation(mutate, completion);
            return completion.Task;
        }

        /// <summary>
        /// One reconciliation per start, off the UI thread. Never creates the Run entry: a user
        /// who deleted it stays opted out, and a refused enable never looks like success.
        /// </summary>
        private void PostStartupSelfHeal()
        {
            _storage.Post(delegate
            {
                try
                {
                    StartupRegistration registration = new StartupRegistration(Registry.CurrentUser);
                    string expected = StartupPolicy.BuildCommand(Application.ExecutablePath, _options.StartupDataDir);
                    StartupAction action = registration.TryRepairExistingCommand(_settings.RunAtStartup, expected);
                    if (action == StartupAction.ReportUnknown)
                    {
                        // Unreadable approval marker: report it, but never guess at the registry or
                        // flip the saved preference on an unknown.
                        CrashLog.Write(_dataDir, new InvalidOperationException(
                            "startup self-heal: Windows approval marker unreadable, registry left untouched"));
                        return;
                    }
                    // An external delete or disable falls through to the same sync as ClearSetting.
                    if (action != StartupAction.ClearSetting) return;

                    if (_settings.RunAtStartup)
                    {
                        try
                        {
                            AppSettings candidate = CloneSettings(_committedSettings);
                            candidate.RunAtStartup = false;
                            _settingsFile.Save(candidate);
                            _committedSettings = candidate;
                        }
                        catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
                    }
                    // The Run entry is gone either way: the checkmark must not claim otherwise.
                    PostStartupCheck(false);
                }
                catch (Exception ex)
                {
                    // A registry or disk failure must never take the app down at startup.
                    CrashLog.Write(_dataDir, ex);
                }
            });
        }

        private void PostStartupCheck(bool enabled)
        {
            try
            {
                _hotkey.Post(delegate
                {
                    if (_shuttingDown) return;
                    _settings.RunAtStartup = enabled;
                    if (_startupItem != null) _startupItem.Checked = enabled;
                });
            }
            catch (Exception) { }
        }

        /// <summary>Tray toggle: the checkmark follows the registry, one operation at a time.</summary>
        private void ToggleRunAtStartup()
        {
            if (_shuttingDown || _startupTogglePending) return;
            if (_settingsReadOnly)
            {
                // The preference cannot be saved, so the registry must not drift from it either.
                ShowBalloon("设置文件已损坏或不可写，开机自启无法保存；请修复 settings.json 后再试。");
                return;
            }
            _startupTogglePending = true;
            bool enable = !(_startupItem != null && _startupItem.Checked);
            if (enable) EnableRunAtStartup(); else DisableRunAtStartup();
        }

        private void EnableRunAtStartup()
        {
            string expected = StartupPolicy.BuildCommand(Application.ExecutablePath, _options.StartupDataDir);
            _storage.Post(delegate
            {
                var registration = new StartupRegistration(Registry.CurrentUser);
                string message = null;
                bool persisted = false;
                try
                {
                    StartupApproval approval = registration.ReadApproval();
                    if (approval == StartupApproval.Disabled)
                    {
                        message = "请先在 Windows 设置 → 应用 → 启动中启用 ScreenDict";
                    }
                    else if (approval == StartupApproval.Unknown)
                    {
                        message = "无法确认 Windows 启动项的启用状态，请在本机「启动应用」设置中核对。";
                    }
                    else
                    {
                        StartupRunSnapshot previous = registration.TryReadRunSnapshot();
                        registration.WriteCommand(expected);
                        try
                        {
                            AppSettings candidate = CloneSettings(_committedSettings);
                            candidate.RunAtStartup = true;
                            _settingsFile.Save(candidate);
                            _committedSettings = candidate;
                            persisted = true;
                        }
                        catch (Exception ex)
                        {
                            bool restored = registration.RestoreRunSnapshot(previous, expected);
                            message = "开机自启设置保存失败：" + ex.Message + (restored ? "；已恢复原启动项。" : "；且未能恢复原启动项。");
                        }
                    }
                    // Windows can veto an enable through StartupApproved: the box follows reality,
                    // and an unreadable marker leaves it at the last known value.
                    bool? enabled = registration.IsEnabledInRegistry(expected);
                    if (approval == StartupApproval.Disabled) enabled = false;
                    FinishStartupToggle(enabled, persisted, message);
                    return;
                }
                catch (Exception ex)
                {
                    message = "开机自启设置失败：" + ex.Message;
                }
                FinishStartupToggle(ReadBackStartupState(registration, expected), false, message);
            });
        }

        private void DisableRunAtStartup()
        {
            string expected = StartupPolicy.BuildCommand(Application.ExecutablePath, _options.StartupDataDir);
            _storage.Post(delegate
            {
                var registration = new StartupRegistration(Registry.CurrentUser);
                string message = null;
                bool persisted = false;
                try
                {
                    StartupRunSnapshot previous = registration.TryReadRunSnapshot();
                    registration.RemoveCommand();
                    try
                    {
                        AppSettings candidate = CloneSettings(_committedSettings);
                        candidate.RunAtStartup = false;
                        _settingsFile.Save(candidate);
                        _committedSettings = candidate;
                        persisted = true;
                    }
                    catch (Exception ex)
                    {
                        // Only a still-missing value is put back: a concurrent user write wins.
                        registration.RestoreRunSnapshotAfterRemove(previous);
                        message = "开机自启设置保存失败：" + ex.Message;
                    }
                    FinishStartupToggle(registration.IsEnabledInRegistry(expected), persisted, message);
                    return;
                }
                catch (Exception ex)
                {
                    message = "开机自启设置失败：" + ex.Message;
                }
                FinishStartupToggle(ReadBackStartupState(registration, expected), false, message);
            });
        }

        /// <summary>Registry read-back for a failed toggle; null when even that read failed.</summary>
        private static bool? ReadBackStartupState(StartupRegistration registration, string expected)
        {
            try { return registration.IsEnabledInRegistry(expected); }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Paints the outcome on the UI thread. The checkmark mirrors the registry; null means the
        /// registry could not be read back, so the last known state is kept instead of guessing and
        /// the user is told to check Windows, unless a specific failure was already reported.
        /// The live setting is only touched when the file write itself committed.
        /// </summary>
        private void FinishStartupToggle(bool? enabled, bool persisted, string message)
        {
            try
            {
                _hotkey.Post(delegate
                {
                    _startupTogglePending = false;
                    if (_shuttingDown) return;
                    if (enabled != null)
                    {
                        if (persisted) _settings.RunAtStartup = enabled.Value;
                        if (_startupItem != null) _startupItem.Checked = enabled.Value;
                    }
                    if (message != null) ShowBalloon(message);
                    else if (enabled == null)
                        ShowBalloon("无法确认 Windows 启动项批准状态，请在 Windows 设置 → 应用 → 启动中核对。");
                });
            }
            catch (Exception) { _startupTogglePending = false; }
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

        private void EditTranslationSettings()
        {
            using (var dialog = new TranslationSettingsDialog(_settings, ApplyTranslationSettingsAsync))
            {
                try { dialog.ShowDialog(); }
                catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
            }
        }

        private async Task<string> ApplyTranslationSettingsAsync(TranslationSettingsDialog.TranslationSettingsDraft draft)
        {
            if (_settingsReadOnly)
                return "设置文件为只读，无法保存翻译源设置。";

            string provider = SettingsFile.NormalizeProvider(draft.Provider);
            string baseUrl = draft.BaseUrl ?? "";
            string apiKey = draft.ApiKey ?? "";
            string model = draft.Model ?? "";
            int timeoutMs = OpenAiSentenceProvider.ClampTimeout(draft.TimeoutMs);

            Exception saveError = await PostSettingsMutationAsync(delegate(AppSettings candidate)
            {
                candidate.TranslationProvider = provider;
                candidate.OpenAiBaseUrl = baseUrl;
                candidate.OpenAiApiKey = apiKey;
                candidate.OpenAiModel = model;
                candidate.OpenAiTimeoutMs = timeoutMs;
            });

            if (saveError != null)
                return "翻译源设置保存失败：" + saveError.Message;

            _settings.TranslationProvider = provider;
            _settings.OpenAiBaseUrl = baseUrl;
            _settings.OpenAiApiKey = apiKey;
            _settings.OpenAiModel = model;
            _settings.OpenAiTimeoutMs = timeoutMs;
            ResetCoordinator();
            return null;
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

            Exception saveError = await PostSettingsMutationAsync(delegate(AppSettings candidate)
            {
                candidate.HotkeyModifiers = capture.Modifiers;
                candidate.HotkeyVk = capture.VirtualKey;
                candidate.QuickHotkeyModifiers = quick.Modifiers;
                candidate.QuickHotkeyVk = quick.VirtualKey;
            });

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

        // ---------------------------------------------------------------- manual update

        private void CheckForUpdates()
        {
            if (_shuttingDown || _updateInProgress) return;
            _updateInProgress = true;
            SetUpdateMenuState("正在检查更新…", false);

            var cts = new CancellationTokenSource();
            _updateCts = cts;

            Task.Run(async delegate
            {
                UpdateCheckResult check = null;
                bool canceled = false;
                try
                {
                    var client = new GitHubReleaseClient(EnsureTransport());
                    check = await client.FetchLatestAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                }
                catch (Exception ex)
                {
                    check = new UpdateCheckResult { Ok = false, ErrorMessage = "检查更新失败：" + ex.Message };
                }

                try
                {
                    _hotkey.Post(delegate
                    {
                        if (_shuttingDown || canceled)
                        {
                            ResetUpdateFlow(cts);
                            return;
                        }
                        if (check == null || !check.Ok || check.Release == null)
                        {
                            ResetUpdateFlow(cts);
                            ShowBalloon(check != null && !string.IsNullOrEmpty(check.ErrorMessage)
                                ? check.ErrorMessage
                                : "检查更新失败，请稍后重试。");
                            return;
                        }

                        Version current = UpdatePolicy.ReadAssemblyVersion(typeof(Program).Assembly);
                        string currentText = UpdatePolicy.FormatVersion(current);
                        string latestText = UpdatePolicy.FormatVersion(check.Release.Version);

                        if (!UpdatePolicy.IsNewer(current, check.Release.Version))
                        {
                            ResetUpdateFlow(cts);
                            ShowBalloon("当前已是最新版本（v" + currentText + "）。");
                            return;
                        }

                        if (!check.Release.CanAutoUpdate)
                        {
                            PromptManualUpdate(
                                "发现新版本 v" + latestText + "（当前 v" + currentText + "）。\n\n" +
                                "该版本未提供完整校验信息，无法自动替换。\n是否打开 GitHub 发布页手动下载？",
                                check.Release.ReleaseUrl);
                            ResetUpdateFlow(cts);
                            return;
                        }

                        if (!SelfUpdater.CanWriteDirectory(Application.ExecutablePath))
                        {
                            PromptManualUpdate(
                                "发现新版本 v" + latestText + "（当前 v" + currentText + "）。\n\n" +
                                "当前程序目录不可写入，无法自动替换。\n是否打开 GitHub 发布页手动下载？",
                                check.Release.ReleaseUrl);
                            ResetUpdateFlow(cts);
                            return;
                        }

                        DialogResult choice = MessageBox.Show(
                            "发现新版本 v" + latestText + "（当前 v" + currentText + "）。\n\n" +
                            "是否立即下载并更新？更新完成后将自动重启 ScreenDict。",
                            "ScreenDict 更新",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Information);

                        if (_shuttingDown || choice != DialogResult.Yes)
                        {
                            ResetUpdateFlow(cts);
                            return;
                        }

                        StartUpdateDownload(cts, check.Release, currentText, latestText);
                    });
                }
                catch (Exception) { }
            });
        }

        private void StartUpdateDownload(CancellationTokenSource cts, ReleaseInfo release,
            string currentText, string latestText)
        {
            SetUpdateMenuState("正在下载更新…", false);
            ShowBalloon("正在下载 v" + latestText + "，完成后将自动重启…");
            string targetExe = Application.ExecutablePath;

            Task.Run(async delegate
            {
                string stagedPath = "";
                string errorMessage = "";
                bool canceled = false;
                try
                {
                    var client = new GitHubReleaseClient(EnsureTransport());
                    UpdateDownloadResult download = await client.DownloadAssetAsync(release, cts.Token).ConfigureAwait(false);
                    if (!download.Ok)
                    {
                        errorMessage = download.ErrorMessage;
                    }
                    else
                    {
                        string stageError;
                        if (!SelfUpdater.StageUpdate(targetExe, download.Bytes, out stagedPath, out stageError))
                            errorMessage = stageError;
                    }
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                }
                catch (Exception ex)
                {
                    errorMessage = "下载更新失败：" + ex.Message;
                }

                try
                {
                    _hotkey.Post(delegate
                    {
                        if (_shuttingDown || canceled)
                        {
                            SelfUpdater.DeleteQuietly(stagedPath);
                            ResetUpdateFlow(cts);
                            return;
                        }

                        if (!string.IsNullOrEmpty(errorMessage) || string.IsNullOrEmpty(stagedPath))
                        {
                            SelfUpdater.DeleteQuietly(stagedPath);
                            ResetUpdateFlow(cts);
                            ShowBalloon(string.IsNullOrEmpty(errorMessage) ? "下载更新失败，请稍后重试。" : errorMessage);
                            return;
                        }

                        string launchError;
                        if (!SelfUpdater.LaunchApplyUpdate(stagedPath, Process.GetCurrentProcess().Id,
                            targetExe, _options.StartupDataDir, currentText, out launchError))
                        {
                            SelfUpdater.DeleteQuietly(stagedPath);
                            ResetUpdateFlow(cts);
                            PromptManualUpdate(launchError + "\n\n是否打开 GitHub 发布页手动下载？", release.ReleaseUrl);
                            return;
                        }

                        Shutdown();
                    });
                }
                catch (Exception)
                {
                    SelfUpdater.DeleteQuietly(stagedPath);
                }
            });
        }

        private void SetUpdateMenuState(string text, bool enabled)
        {
            if (_updateItem == null) return;
            try
            {
                _updateItem.Text = text;
                _updateItem.Enabled = enabled;
            }
            catch (Exception) { }
        }

        private void ResetUpdateFlow(CancellationTokenSource cts)
        {
            if (ReferenceEquals(_updateCts, cts)) _updateCts = null;
            if (cts != null)
            {
                try { cts.Dispose(); }
                catch (Exception) { }
            }
            _updateInProgress = false;
            SetUpdateMenuState("检查更新…", true);
        }

        private static void PromptManualUpdate(string message, string releaseUrl)
        {
            DialogResult choice = MessageBox.Show(
                message,
                "ScreenDict 更新",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);
            if (choice == DialogResult.Yes)
                SelfUpdater.OpenReleasePage(releaseUrl);
        }

        // ---------------------------------------------------------------- capture + selection

        private void OnHotkeyPressed(int id)
        {
            if (_shuttingDown) return;
            if (!_readyReached)
            {
                // Hotkeys are registered in the constructor: hold the request for the WarmUp replay.
                _preReadyActions.Enqueue(delegate { OnHotkeyPressed(id); });
                return;
            }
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
            // A second Alt+Q while the box is up only re-activates it: the reset path below would
            // cancel the in-flight lookup and wipe the card the user is reading.
            if (_quickLauncher != null && _quickLauncher.Visible)
            {
                try { _quickLauncher.ShowFor(IntPtr.Zero, Point.Empty); }
                catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
                return;
            }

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

            // Remember the round's source window: ShowFor keeps its own copy only while it re-shows.
            if (_quickLauncher == null || !_quickLauncher.Visible) _quickSourceWindow = sourceWindow;

            try { EnsureQuickLauncher().ShowFor(sourceWindow, cursorPhysical); }
            catch (Exception ex) { CrashLog.Write(_dataDir, ex); }
        }

        // ---------------------------------------------------------------- quick launcher wiring

        /// <summary>Typing replaced the previous query: the in-flight round can never land on the new text.</summary>
        private void OnQuickInputInvalidated()
        {
            if (_shuttingDown) return;
            _lookupGen++;
            CancelActiveLookup();
            _retry = null;
            try { _hotkey.DisarmCancel(); }
            catch (Exception) { }
        }

        /// <summary>Launcher closed (Esc, focus loss): its round is abandoned, no card is painted.</summary>
        private void OnQuickCancelled()
        {
            if (_shuttingDown) return;
            _lookupGen++;
            CancelActiveLookup();
            _retry = null;
        }

        /// <summary>Launcher handed over trimmed text: starts a lookup generation of its own.</summary>
        private void OnQuickLookupRequested(string text, bool forceSentence)
        {
            if (_shuttingDown) return;
            string query = (text ?? "").Trim();
            if (query.Length == 0) return;

            // A newer request supersedes the old flight only after joining, exactly like a capture.
            _lookupGen++;
            int generation = _lookupGen;
            _retry = null;
            SupersedeActiveLookup();

            QuickLauncherForm launcher = EnsureQuickLauncher();
            LookupCardRenderer card = launcher.Card;
            card.Reset(generation);
            bool instantHit = _coordinator != null && _coordinator.IsCached(query, forceSentence);
            if (!instantHit)
            {
                card.SetLoading("正在查询…");
                launcher.RefreshCard(generation, false);
            }

            var cts = new CancellationTokenSource();
            _activeCts = cts;

            QuickLookup(generation, query, forceSentence, Rectangle.Empty, _quickSourceWindow, cts);
        }

        private async void QuickLookup(int generation, string text, bool forceSentence, Rectangle anchor,
            IntPtr sourceWindow, CancellationTokenSource cts)
        {
            try
            {
                // Same coordinator pipeline as the OCR path; the launcher text needs no OCR.
                await RunLookupAsync(generation, ResultHost.QuickLauncher, text, forceSentence, false,
                    anchor, sourceWindow, 0, 0, Stopwatch.GetTimestamp(), cts.Token, true);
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
            try { frame = VirtualScreenCapture.CaptureScreenAtPoint(Cursor.Position); }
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
            ToolbarLuminance luminance = default(ToolbarLuminance);
            try
            {
                cropScreenRect = Rectangle.Intersect(e.PhysicalRect, frame.VirtualBounds);
                crop = VirtualScreenCapture.CropPhysical(frame, e.PhysicalRect);
                // Sampled while the frame is alive: the toolbar sits outside the crop, so the
                // overlay must pick its border against the neighbouring pixels, not the crop.
                Point center = new Point(cropScreenRect.X + cropScreenRect.Width / 2,
                    cropScreenRect.Y + cropScreenRect.Height / 2);
                MonitorMetrics monitor = GetMonitorMetrics(center);
                int toolbarHeightPx = Math.Max(1, (int)Math.Round(ToolbarSampling.ToolbarHeightLogical * monitor.Dpi / 96.0));
                try
                {
                    luminance = ToolbarSampling.SampleAdjacent(frame.Bitmap, frame.VirtualBounds,
                        monitor.Bounds, cropScreenRect, toolbarHeightPx);
                }
                catch (Exception) { luminance = default(ToolbarLuminance); }
            }
            catch (Exception) { crop = null; }
            finally { frame.Dispose(); }

            if (crop == null) return;

            var cts = new CancellationTokenSource();
            _activeCts = cts;
            _hotkey.ArmCancel(_selectionSourceWindow, generation);
            RunPipeline(generation, crop, cropScreenRect, cts, captureMs, e.ConfirmTimestamp, e.ForceSentence,
                e.PhysicalRect, _selectionSourceWindow, luminance);
        }

        // ---------------------------------------------------------------- pipeline

        private async void RunPipeline(int generation, Bitmap crop, Rectangle cropScreenRect, CancellationTokenSource cts,
            double captureMs, long confirmTimestamp, bool forceSentence, Rectangle anchor, IntPtr sourceWindow,
            ToolbarLuminance luminance)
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
                StartLoadingHint(generation, ResultHost.CapturePopup, ct, anchor, sourceWindow, confirmTimestamp);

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
                        await RunLookupAsync(generation, ResultHost.CapturePopup, rawText, false, false, anchor, sourceWindow, captureMs, ocrMs,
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

                OcrTextRegion[] blocks = ParagraphLayout.Group(layout, owned.Size, owned);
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
                    overlay.ShowCapture(generation, transfer, cropScreenRect, sourceWindow, blocks, luminance);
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
                Host = ResultHost.CapturePopup,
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
            ShowResult(generation, ResultHost.CapturePopup, ocrRecord, ocrError, rawText, null, LookupIntent.Empty,
                anchor, confirmTimestamp, sourceWindow);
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
        /// request. The caller owns the loading hint. Routing (word / word→sentence fallback /
        /// sentence) lives in RoutedLookup so both hosts paint the exact same result.
        /// </summary>
        private async Task RunLookupAsync(int generation, ResultHost host, string rawText, bool forceSentence,
            bool wordFallback, Rectangle anchor, IntPtr sourceWindow, double captureMs, double ocrMs,
            long confirmTimestamp, CancellationToken ct, bool useCache)
        {
            LookupIntent intent = TextRules.Classify(rawText, forceSentence);

            // The task is built before the previous flight is superseded: a synchronous LRU hit
            // still joins the same-key flight instead of starting a second request.
            Task<RoutedCardResult> lookup = null;
            try
            {
                lookup = RoutedLookup.RunAsync(EnsureCoordinator(), rawText, intent, wordFallback, ct, useCache,
                    delegate { return IsLookupCurrent(generation, host, ct); });
            }
            catch (Exception) { }

            // The hand-over is done: the superseded generations may now stop waiting.
            CancelSupersededLookups(false);

            RoutedCardResult result = null;
            if (lookup != null)
            {
                try { result = await lookup; }
                catch (OperationCanceledException) { DropResult(generation); return; }
                catch (Exception) { }
            }

            if (!IsLookupCurrent(generation, host, ct)) { DropResult(generation); return; }

            ErrorCode error = result == null ? ErrorCode.Network : result.Error;
            if (result != null && error == ErrorCode.None)
            {
                if (result.Intent == LookupIntent.Sentence)
                {
                    if (string.IsNullOrEmpty(result.Translation)) error = ErrorCode.Parse;
                }
                else if (result.Word == null || string.IsNullOrWhiteSpace(result.Word.Word)) error = ErrorCode.Parse;
            }

            var record = new TimingRecord
            {
                Ts = DateTime.UtcNow,
                Kind = intent == LookupIntent.Sentence ? "sentence" : "word",
                // Launcher text is what the user is typing or pasting: never persist it as a log line.
                Text = host == ResultHost.QuickLauncher ? "" : (rawText ?? ""),
                Chars = rawText == null ? 0 : rawText.Length,
                Capture = captureMs,
                Ocr = ocrMs,
                Net = result == null ? 0 : result.NetMs,
                Decode = result == null ? 0 : result.DecodeMs,
                Ok = error == ErrorCode.None,
                Source = result == null || result.Source == null ? "" : result.Source,
                Error = error
            };

            ShowResult(generation, host, record, error, rawText, result, intent, anchor, confirmTimestamp, sourceWindow);
        }

        /// <summary>A result may only paint over the generation and host that asked for it.</summary>
        private bool IsLookupCurrent(int generation, ResultHost host, CancellationToken ct)
        {
            if (generation != _lookupGen || ct.IsCancellationRequested || _shuttingDown) return false;
            return host != ResultHost.QuickLauncher || _quickLauncher != null;
        }

        /// <summary>
        /// Shows "正在查询…" only when the whole round is still pending 120 ms after the selection
        /// was confirmed (crop + OCR included), so a memory cache hit or a fast lookup never flashes
        /// a placeholder. Generation, cancellation and the settled marker drop it once the round is over.
        /// </summary>
        private async void StartLoadingHint(int generation, ResultHost host, CancellationToken ct, Rectangle anchor,
            IntPtr sourceWindow, long confirmTimestamp)
        {
            // The launcher paints its own loading card synchronously before the lookup starts.
            if (host == ResultHost.QuickLauncher) return;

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

        private void ShowResult(int generation, ResultHost host, TimingRecord record, ErrorCode error, string rawText,
            RoutedCardResult result, LookupIntent requestedIntent, Rectangle anchor, long confirmTimestamp,
            IntPtr sourceWindow)
        {
            // A lost result falls back to the leg that was asked for, so a retry never downgrades
            // a sentence round to a word round.
            LookupIntent intent = result == null ? requestedIntent : result.Intent;
            bool isSentence = intent == LookupIntent.Sentence;
            bool wordFallback = result != null && result.WordFallback;
            WordEntry entry = result == null ? null : result.Word;
            string sentence = result == null ? null : result.Translation;

            _hotkey.DisarmCancel();
            _settledGeneration = generation;
            // A loading card of this same generation is already on screen; remembering that before
            // the marker is cleared keeps BeginLookup from resetting its (possibly dragged) position.
            bool hadLoading = _loadingGeneration == generation;
            _loadingGeneration = -1;
            SetRawContext(host, rawText ?? "");
            // Only a retryable failure keeps enough context for the inline "重试" button.
            _retry = IsRetryableError(error) && !string.IsNullOrEmpty(rawText)
                ? new RetryContext
                {
                    Text = rawText,
                    Intent = intent,
                    WordFallback = wordFallback,
                    Host = host,
                    Anchor = anchor,
                    SourceWindow = sourceWindow
                }
                : null;
            _pending = new PendingPaint
            {
                Record = record,
                Host = host,
                Generation = generation,
                RenderStart = Stopwatch.GetTimestamp(),
                ConfirmTimestamp = confirmTimestamp
            };

            try
            {
                if (host == ResultHost.QuickLauncher)
                {
                    ShowLauncherCard(generation, record.Source, error, rawText, entry, sentence, isSentence, wordFallback);
                    return;
                }

                PopupForm popup = EnsurePopupForm();
                // Every card of this round anchors at the selection / launcher bounds of its own generation.
                // A loading card of this same generation already began it; beginning it again would reset
                // the position the user dragged the card to mid-round.
                if (!hadLoading) popup.BeginLookup(generation, anchor, sourceWindow);

                if (error != ErrorCode.None)
                {
                    // All wording comes from PopupForm.ErrorText: one mapping, one wording.
                    popup.ShowError(error, "", rawText ?? "", anchor, sourceWindow, _retry != null);
                }
                else if (isSentence)
                {
                    popup.ShowSentence(rawText ?? "", sentence ?? "", anchor, record.Source, sourceWindow,
                        false, wordFallback);
                }
                else
                {
                    popup.ShowWord(entry, rawText ?? "", anchor, IsWordSaved(entry), record.Source, sourceWindow);
                    if (popup.Visible && entry != null) PrefetchAudio(entry.Word);
                }

                // The popup drops the result when the user moved to another window meanwhile.
                if (!popup.Visible) _pending = null;
            }
            catch (Exception ex)
            {
                _pending = null;
                CrashLog.Write(_dataDir, ex);
            }
        }

        /// <summary>The launcher paints into its own card; the card only reports a paint, never a load.</summary>
        private void ShowLauncherCard(int generation, string source, ErrorCode error, string rawText,
            WordEntry entry, string sentence, bool isSentence, bool wordFallback)
        {
            QuickLauncherForm launcher = _quickLauncher;
            if (launcher == null) { _pending = null; return; }

            LookupCardRenderer card = launcher.Card;
            if (error != ErrorCode.None)
            {
                card.SetError(error, "", rawText ?? "", _retry != null);
            }
            else if (isSentence)
            {
                card.SetSentence(rawText ?? "", sentence ?? "", source ?? "", false, wordFallback);
            }
            else
            {
                card.SetWord(entry, rawText ?? "", IsWordSaved(entry), source ?? "", false);
                if (entry != null) PrefetchAudio(entry.Word);
            }
            launcher.RefreshCard(generation, true);
        }

        private bool IsWordSaved(WordEntry entry)
        {
            if (entry == null) return false;
            try { return _store.Get(entry.Word) != null; }
            catch (Exception) { return false; }
        }

        /// <summary>`重试` on an error card: a new generation replays the saved text, mode and anchor.</summary>
        private void OnCardRetryRequested(ResultHost host)
        {
            if (_shuttingDown) return;
            // Capture and clear at once: a second click must not queue another generation.
            RetryContext retry = _retry;
            _retry = null;
            if (retry == null || string.IsNullOrEmpty(retry.Text) || retry.Host != host) return;

            if (host == ResultHost.QuickLauncher)
            {
                // The launcher still owns its input: keep the card quiet instead of dismissing it.
                QuickLauncherForm launcher = _quickLauncher;
                if (launcher == null) return;
                _lookupGen++;
                int launcherGeneration = _lookupGen;
                SupersedeActiveLookup();
                launcher.Card.Reset(launcherGeneration);
                launcher.Card.SetLoading("正在重试…");
                launcher.RefreshCard(launcherGeneration, false);
                var launcherCts = new CancellationTokenSource();
                _activeCts = launcherCts;
                RetryLookup(launcherGeneration, retry, launcherCts);
                return;
            }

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
                StartLoadingHint(generation, retry.Host, cts.Token, retry.Anchor, retry.SourceWindow, started);
                // A launcher retry stays client-side cached; an explicit capture retry bypasses it.
                await RunLookupAsync(generation, retry.Host, retry.Text,
                    retry.Intent == LookupIntent.Sentence, retry.WordFallback, retry.Anchor, retry.SourceWindow,
                    0, 0, started, cts.Token, retry.Host == ResultHost.QuickLauncher);
            }
            catch (Exception ex)
            {
                _pending = null;
                CrashLog.Write(_dataDir, ex);
            }
        }

        private void OnCardFirstPainted(ResultHost host, long paintedTimestamp)
        {
            PendingPaint pending = _pending;
            _pending = null;
            if (pending == null) return;
            if (pending.Generation != _lookupGen || pending.Host != host) return;

            TimingRecord record = pending.Record;
            record.Render = TimingLog.ElapsedMs(pending.RenderStart, paintedTimestamp);
            record.Total = record.Capture + TimingLog.ElapsedMs(pending.ConfirmTimestamp, paintedTimestamp);
            if (!_shuttingDown) _timing.Append(record);
        }

        private void OnOverlayFirstResultPainted(object sender, long paintedTimestamp)
        {
            PendingPaint pending = _pending;
            if (pending == null || pending.Host != ResultHost.CapturePopup) return;
            _pending = null;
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

        // ---------------------------------------------------------------- card actions

        /// <summary>Save button of whichever card owns the round; the host decides where to paint.</summary>
        private void OnCardSaveRequested(ResultHost host)
        {
            WordEntry entry = CardWordFor(host);
            if (entry == null || string.IsNullOrEmpty(entry.Word)) return;

            if (_vocabReadOnly)
            {
                SetCardStatus(host, "词库文件损坏，已进入只读模式，无法保存。");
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
                Context = RawContextFor(host) // the OCR text of this lookup, never a dictionary example
            };

            _storage.Post(delegate
            {
                try
                {
                    _store.UpsertAndSave(item);
                    _hotkey.Post(delegate
                    {
                        if (_shuttingDown) return;
                        if (IsCardShowingWord(host, savedKey, savedGeneration)) SetCardSaved(host, true);
                        RefreshDue();
                    });
                }
                catch (Exception ex)
                {
                    string message = ex.Message;
                    _hotkey.Post(delegate
                    {
                        if (_shuttingDown) return;
                        if (IsCardShowingWord(host, savedKey, savedGeneration))
                            SetCardStatus(host, "保存失败: " + message);
                    });
                }
            });
        }

        private WordEntry CardWordFor(ResultHost host)
        {
            if (host == ResultHost.QuickLauncher)
                return _quickLauncher == null ? null : _quickLauncher.Card.CurrentWord;
            return _popup == null ? null : _popup.CurrentWord;
        }

        private string RawContextFor(ResultHost host)
        {
            return host == ResultHost.QuickLauncher ? _launcherRawContext : _popupRawContext;
        }

        private void SetRawContext(ResultHost host, string text)
        {
            if (host == ResultHost.QuickLauncher) _launcherRawContext = text ?? "";
            else _popupRawContext = text ?? "";
        }

        /// <summary>True only while the card still shows the same word in the same generation.</summary>
        private bool IsCardShowingWord(ResultHost host, string key, int generation)
        {
            if (generation != _lookupGen || string.IsNullOrEmpty(key)) return false;
            WordEntry word = CardWordFor(host);
            if (word == null) return false;
            if (host == ResultHost.QuickLauncher)
            {
                QuickLauncherForm launcher = _quickLauncher;
                if (launcher == null || !launcher.Visible || launcher.Card.IsLoading) return false;
            }
            else
            {
                PopupForm popup = _popup;
                if (popup == null || !popup.Visible) return false;
            }
            return string.Equals(TextRules.NormalizeWordKey(word.Word), key, StringComparison.Ordinal);
        }

        private void SetCardSaved(ResultHost host, bool saved)
        {
            if (host == ResultHost.QuickLauncher)
            {
                QuickLauncherForm launcher = _quickLauncher;
                if (launcher == null) return;
                launcher.SetSavedState(saved);
                return;
            }
            if (_popup != null) _popup.SetSavedState(saved);
        }

        private void SetCardStatus(ResultHost host, string message)
        {
            if (host == ResultHost.QuickLauncher)
            {
                QuickLauncherForm launcher = _quickLauncher;
                if (launcher == null) return;
                launcher.SetStatusMessage(message);
                return;
            }
            if (_popup != null) _popup.SetStatusMessage(message);
        }

        private void OnCardAudioRequested(ResultHost host)
        {
            WordEntry entry = CardWordFor(host);
            if (entry == null) return;
            // Bind the status to the card that asked for the audio.
            PlayCardAudio(entry.Word, host, _lookupGen);
        }

        private void OnReviewAudioRequested(object sender, string word)
        {
            PlayAudio(word, true, 0, ResultHost.CapturePopup);
        }

        private void PlayCardAudio(string word, ResultHost host, int generation)
        {
            PlayAudio(word, false, generation, host);
        }

        private void PlayAudio(string word, bool fromReview, int generation, ResultHost host)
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
                        PostAudioStatus("发音暂不可用", fromReview, generation, key, host);
                        return;
                    }
                    if (ct.IsCancellationRequested) return;
                    string path = result.Value;
                    // MCI aliases are owned by the thread that opened them: play on the UI thread.
                    _hotkey.Post(delegate
                    {
                        if (_shuttingDown || ct.IsCancellationRequested) return;
                        if (!player.Play(path)) PostAudioStatus("发音暂不可用", fromReview, generation, key, host);
                    });
                }
                catch (Exception)
                {
                    PostAudioStatus("发音暂不可用", fromReview, generation, key, host);
                }
            });
        }

        private void PostAudioStatus(string message, bool fromReview, int generation, string key, ResultHost host)
        {
            _hotkey.Post(delegate
            {
                if (_shuttingDown) return;
                if (fromReview)
                {
                    if (_review != null && _review.Visible) _review.SetAudioStatus(message);
                    return;
                }
                if (IsCardShowingWord(host, key, generation)) SetCardStatus(host, message);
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

        private void PrefetchAudio(string word)
        {
            if (_shuttingDown || string.IsNullOrEmpty(word)) return;
            CancelAudioPrefetch();
            var cts = new CancellationTokenSource();
            _audioPrefetchCts = cts;
            YoudaoAudioProvider provider = EnsureAudioProvider();
            bool us = _settings.UsAudio;
            CancellationToken ct = cts.Token;
            Task.Run(async delegate
            {
                try { await provider.FetchAsync(word, us, ct).ConfigureAwait(false); }
                catch (Exception) { }
            });
        }

        private void CancelAudioPrefetch()
        {
            CancellationTokenSource cts = _audioPrefetchCts;
            _audioPrefetchCts = null;
            if (cts == null) return;
            try { cts.Cancel(); }
            catch (Exception) { }
        }

        private void WarmUpTransport()
        {
            if (_shuttingDown) return;
            IHttpTransport transport = EnsureTransport();
            using (var cts = new CancellationTokenSource(2000))
            {
                try
                {
                    transport.SendAsync("HEAD", "https://dict.youdao.com/", null, null, null, 1500, 2000, cts.Token)
                        .GetAwaiter().GetResult();
                }
                catch (Exception) { }
            }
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
            if (!_readyReached)
            {
                // Tray double-click and the review watch thread can fire before the first Idle.
                _preReadyActions.Enqueue(ShowReview);
                return;
            }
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

            // The live flag flips only after the queued write committed. The receipt is posted from
            // the single storage thread, so concurrent toggles reach the form in FIFO order and its
            // request/result pairing cannot be reordered.
            PostSettingsMutation(
                delegate(AppSettings candidate) { candidate.ReviewAutoAudio = enabled; },
                null,
                delegate(Exception failure)
                {
                    PostAudioSettingResult(failure == null, failure == null ? null : failure.Message,
                        failure == null, enabled);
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
                AllowStaleCache = source.AllowStaleCache,
                RunAtStartup = source.RunAtStartup,
                QuickLauncherX = source.QuickLauncherX,
                QuickLauncherY = source.QuickLauncherY,
                TranslationProvider = source.TranslationProvider,
                OpenAiBaseUrl = source.OpenAiBaseUrl,
                OpenAiApiKey = source.OpenAiApiKey,
                OpenAiModel = source.OpenAiModel,
                OpenAiTimeoutMs = source.OpenAiTimeoutMs
            };
        }

        private void PostAudioSettingResult(bool ok, string error)
        {
            PostAudioSettingResult(ok, error, false, false);
        }

        /// <summary>
        /// Paints one audio-preference receipt on the UI thread together with the live flag when the
        /// write committed.
        /// </summary>
        private void PostAudioSettingResult(bool ok, string error, bool committed, bool enabled)
        {
            _hotkey.Post(delegate
            {
                if (_shuttingDown) return;
                if (committed) _settings.ReviewAutoAudio = enabled;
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
                    created.SaveRequested += delegate { OnCardSaveRequested(ResultHost.CapturePopup); };
                    created.AudioRequested += delegate { OnCardAudioRequested(ResultHost.CapturePopup); };
                    created.Dismissed += OnPopupDismissed;
                    created.FirstResultPainted += delegate(object s, long ts) { OnCardFirstPainted(ResultHost.CapturePopup, ts); };
                    created.RetryRequested += delegate { OnCardRetryRequested(ResultHost.CapturePopup); };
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
                    created.FirstResultPainted += OnOverlayFirstResultPainted;
                    _overlay = created;
                }
                return _overlay;
            }
        }

        private void OnQuickLocationCommitted(Point location)
        {
            if (_shuttingDown) return;
            if (_settings.QuickLauncherX == location.X && _settings.QuickLauncherY == location.Y) return;
            _settings.QuickLauncherX = location.X;
            _settings.QuickLauncherY = location.Y;
            PostSettingsMutation(delegate(AppSettings candidate)
            {
                candidate.QuickLauncherX = location.X;
                candidate.QuickLauncherY = location.Y;
            }, null);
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
                    if (_settings.QuickLauncherX.HasValue && _settings.QuickLauncherY.HasValue)
                    {
                        created.SetSavedLocation(new Point(
                            _settings.QuickLauncherX.Value,
                            _settings.QuickLauncherY.Value));
                    }
                    created.InputInvalidated += OnQuickInputInvalidated;
                    created.LookupRequested += OnQuickLookupRequested;
                    created.IsCachedQuery = delegate(string q) { return _coordinator != null && _coordinator.IsCached(q, false); };
                    created.Cancelled += OnQuickCancelled;
                    created.LocationCommitted += OnQuickLocationCommitted;
                    created.SaveRequested += delegate { OnCardSaveRequested(ResultHost.QuickLauncher); };
                    created.AudioRequested += delegate { OnCardAudioRequested(ResultHost.QuickLauncher); };
                    created.RetryRequested += delegate { OnCardRetryRequested(ResultHost.QuickLauncher); };
                    created.FirstResultPainted += delegate(object s, long ts) { OnCardFirstPainted(ResultHost.QuickLauncher, ts); };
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
                        BuildSentenceProvider(transport),
                        EnsureLookupCache(),
                        cacheCapacity: 200);
                    _coordinator.AllowStaleCache = _settings.AllowStaleCache;
                }
                return _coordinator;
            }
        }

        private void ResetCoordinator()
        {
            LookupCoordinator previous;
            lock (_lazyGate)
            {
                previous = _coordinator;
                _coordinator = null;
            }
            if (previous != null)
            {
                try { previous.CancelAll(); }
                catch (Exception) { }
            }
        }

        private ICaptureSentenceProvider BuildSentenceProvider(IHttpTransport transport)
        {
            string provider = SettingsFile.NormalizeProvider(_settings.TranslationProvider);
            if (provider == "openai")
            {
                return new OpenAiSentenceProvider(
                    transport,
                    _settings.OpenAiBaseUrl,
                    _settings.OpenAiApiKey,
                    _settings.OpenAiModel,
                    _settings.OpenAiTimeoutMs);
            }

            var youdao = new YoudaoSentenceProvider(transport,
                delegate { return _settings.OutfoxSearchUserId; },
                OnUserIdChanged);
            if (provider == "youdao")
                return youdao;

            return new FallbackSentenceProvider(
                new GoogleTranslateProvider(transport),
                youdao,
                cacheId: "google");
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

            PostSettingsMutation(delegate(AppSettings candidate) { candidate.OutfoxSearchUserId = userId ?? ""; }, null);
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
            public LookupIntent Intent;
            public bool WordFallback;
            public ResultHost Host;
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
            public ResultHost Host;
            public int Generation;
            public long RenderStart;
            public long ConfirmTimestamp;
        }

        /// <summary>Monitor bounds and effective DPI at one physical point.</summary>
        private struct MonitorMetrics
        {
            public Rectangle Bounds;
            public int Dpi;
        }

        /// <summary>
        /// Full monitor rect and the effective DPI for the point. PopupNative exposes only the work
        /// area and the DPI of our own window, both wrong for a crop on another display.
        /// </summary>
        private static MonitorMetrics GetMonitorMetrics(Point physical)
        {
            var metrics = new MonitorMetrics { Dpi = 96 };
            try
            {
                NativeMethods.POINT point;
                point.X = physical.X;
                point.Y = physical.Y;
                IntPtr monitor = NativeMethods.MonitorFromPoint(point, NativeMethods.MONITOR_DEFAULTTONEAREST);
                if (monitor == IntPtr.Zero) return metrics;

                var info = new NativeMethods.MONITORINFO();
                info.cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFO));
                if (NativeMethods.GetMonitorInfo(monitor, ref info))
                    metrics.Bounds = Rectangle.FromLTRB(info.rcMonitor.Left, info.rcMonitor.Top,
                        info.rcMonitor.Right, info.rcMonitor.Bottom);

                // Shcore: older systems fall back to 96 and the toolbar height stays logical.
                uint dx;
                uint dy;
                if (NativeMethods.GetDpiForMonitor(monitor, 0, out dx, out dy) == 0 && dx >= 48 && dx <= 960)
                    metrics.Dpi = (int)dx;
            }
            catch (Exception) { }
            return metrics;
        }

        private static class NativeMethods
        {
            public const int MONITOR_DEFAULTTONEAREST = 2;

            [StructLayout(LayoutKind.Sequential)]
            public struct POINT
            {
                public int X;
                public int Y;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct RECT
            {
                public int Left;
                public int Top;
                public int Right;
                public int Bottom;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct MONITORINFO
            {
                public int cbSize;
                public RECT rcMonitor;
                public RECT rcWork;
                public int dwFlags;
            }

            [DllImport("user32.dll")]
            public static extern IntPtr GetForegroundWindow();

            [DllImport("user32.dll")]
            public static extern IntPtr MonitorFromPoint(POINT pt, int flags);

            [DllImport("user32.dll", CharSet = CharSet.Auto)]
            public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

            [DllImport("shcore.dll")]
            public static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);
        }
    }
}