using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ScreenDict.Core;

namespace ScreenDict.UI.Popup
{
    /// <summary>
    /// Non-activating lookup / translation popup. It never takes foreground:
    /// clicks and shortcuts are handled while the source application keeps focus.
    /// The card itself is drawn by <see cref="LookupCardRenderer"/>; this form only owns the
    /// window, placement, hooks and input routing.
    /// </summary>
    public sealed class PopupForm : Form
    {
        private readonly LookupCardRenderer _card = new LookupCardRenderer(CardHost.CapturePopup);
        private readonly HashSet<int> _consumedKeys = new HashSet<int>();

        private Rectangle _anchor;
        private Rectangle _workArea;
        private int _dpi = 96;
        private int _lastMeasuredDpi;
        private float _scale = 1f;
        private int _clientWidth = 400;
        private int _totalHeight;
        private bool _probe;

        // The WPF card is created on first show and is referenced only through a plain adapter:
        // constructing the form must not load any WPF assembly.
        private Control _wpfHost;
        private IPopupCardView _view;
        private int _reportedGeneration = -1;

        private int _lookupGeneration;
        private bool _userDragged;
        private bool _hasManualLocation;
        private Point _manualLocation;
        private bool _dragging;
        private PopupNative.POINT _dragCursorOrigin;
        private Point _dragWindowOrigin;

        private const int AnchorGapPx = 8;

        private IntPtr _sourceForeground;
        private IntPtr _kbHook;
        private IntPtr _mouseHook;
        private PopupNative.LowLevelProc _kbProc;
        private PopupNative.LowLevelProc _mouseProc;
        private bool _swallowingEsc;
        private Timer _escTimer;
        private Timer _statusTimer;

        public PopupForm()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = PopupTheme.Background;
            ForeColor = PopupTheme.TextPrimary;
            Text = "ScreenDict";
        }

        /// <summary>The shared card renderer; the launcher hosts the same renderer with its own chrome.</summary>
        internal LookupCardRenderer Card
        {
            get { return _card; }
        }

        public event EventHandler SaveRequested;

        public event EventHandler AudioRequested;

        public event EventHandler Dismissed;

        public event EventHandler<long> FirstResultPainted;

        /// <summary>Raised by the error card's retry button; the app starts a new lookup generation.</summary>
        public event EventHandler RetryRequested;

        public bool IsExpanded
        {
            get { return _card.Expanded; }
        }

        public bool IsSaved
        {
            get { return _card.Saved; }
        }

        public WordEntry CurrentWord
        {
            get { return _card.CurrentWord; }
        }

        public void ShowWord(WordEntry entry, string rawContext, Rectangle anchorPhysicalRect, bool alreadySaved,
            string sourceBadge = "", IntPtr sourceWindow = default(IntPtr))
        {
            ShowWord(entry, rawContext, anchorPhysicalRect, alreadySaved, sourceBadge, sourceWindow, false);
        }

        public void ShowWord(WordEntry entry, string rawContext, Rectangle anchorPhysicalRect, bool alreadySaved,
            string sourceBadge, IntPtr sourceWindow, bool isStale)
        {
            _card.Reset(_lookupGeneration);
            _card.SetWord(entry, rawContext, alreadySaved, sourceBadge, isStale);
            ShowInternal(anchorPhysicalRect, sourceWindow);
        }

        /// <summary>Point-anchored overload: <paramref name="inVocab"/> is the saved-to-vocab flag.</summary>
        public void ShowWord(WordEntry entry, Point anchor, bool inVocab)
        {
            ShowWord(entry, anchor, inVocab, false);
        }

        public void ShowWord(WordEntry entry, Point anchor, bool inVocab, bool isStale)
        {
            ShowWord(entry, "", AtPoint(anchor), inVocab, "", IntPtr.Zero, isStale);
        }

        public void ShowSentence(string originalText, string translatedText, Rectangle anchorPhysicalRect,
            string sourceBadge = "", IntPtr sourceWindow = default(IntPtr))
        {
            ShowSentence(originalText, translatedText, anchorPhysicalRect, sourceBadge, sourceWindow, false);
        }

        public void ShowSentence(string originalText, string translatedText, Rectangle anchorPhysicalRect,
            string sourceBadge, IntPtr sourceWindow, bool isStale)
        {
            ShowSentence(originalText, translatedText, anchorPhysicalRect, sourceBadge, sourceWindow, isStale, false);
        }

        public void ShowSentence(string originalText, string translatedText, Rectangle anchorPhysicalRect,
            string sourceBadge, IntPtr sourceWindow, bool isStale, bool wordFallback)
        {
            _card.Reset(_lookupGeneration);
            _card.SetSentence(originalText, translatedText, sourceBadge, isStale, wordFallback);
            ShowInternal(anchorPhysicalRect, sourceWindow);
        }

        public void ShowSentence(string source, string translation, Point anchor)
        {
            ShowSentence(source, translation, anchor, false);
        }

        public void ShowSentence(string source, string translation, Point anchor, bool isStale)
        {
            ShowSentence(source, translation, AtPoint(anchor), "", IntPtr.Zero, isStale);
        }

        public void ShowError(ErrorCode error, string message, string originalText, Rectangle anchorPhysicalRect,
            IntPtr sourceWindow = default(IntPtr))
        {
            ShowError(error, message, originalText, anchorPhysicalRect, sourceWindow, false);
        }

        public void ShowError(ErrorCode error, string message, string originalText, Rectangle anchorPhysicalRect,
            IntPtr sourceWindow, bool canRetry)
        {
            _card.Reset(_lookupGeneration);
            _card.SetError(error, message, originalText, canRetry);
            ShowInternal(anchorPhysicalRect, sourceWindow);
        }

        public void ShowError(ErrorCode error, string message, Point anchor)
        {
            ShowError(error, message, anchor, false);
        }

        public void ShowError(ErrorCode error, string message, Point anchor, bool canRetry)
        {
            ShowError(error, message, "", AtPoint(anchor), IntPtr.Zero, canRetry);
        }

        /// <summary>
        /// Lightweight placeholder shown while OCR/network work is still running. It never raises
        /// <see cref="FirstResultPainted"/>, so timing only records the card that actually carries a result.
        /// </summary>
        public void ShowLoading(Rectangle anchorPhysicalRect, IntPtr sourceWindow = default(IntPtr))
        {
            ShowLoadingCore(anchorPhysicalRect, sourceWindow, "正在查询…");
        }

        public void ShowLoading(Point anchor, string message = "正在查询…")
        {
            ShowLoadingCore(AtPoint(anchor), IntPtr.Zero,
                string.IsNullOrEmpty(message) ? "正在查询…" : message);
        }

        private void ShowLoadingCore(Rectangle anchor, IntPtr sourceWindow, string message)
        {
            _card.Reset(_lookupGeneration);
            _card.SetLoading(message);
            ShowInternal(anchor, sourceWindow);
        }

        private static Rectangle AtPoint(Point point)
        {
            return new Rectangle(point.X, point.Y, 0, 0);
        }

        public void SetSavedState(bool saved)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<bool>(SetSavedState), saved);
                return;
            }
            _card.SetSavedState(saved);
            SyncChrome();
        }

        public void SetStatusMessage(string message)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(SetStatusMessage), message);
                return;
            }
            if (_statusTimer != null) _statusTimer.Stop();
            _card.SetStatusMessage(message);
            SyncChrome();
        }

        /// <summary>Short-lived feedback (copy result) that fades back to the shortcut hints.</summary>
        private void SetTransientStatus(string message)
        {
            _card.SetStatusMessage(message);
            if (_statusTimer == null)
            {
                _statusTimer = new Timer();
                _statusTimer.Interval = 1800;
                _statusTimer.Tick += OnStatusTimeout;
            }
            _statusTimer.Stop();
            _statusTimer.Start();
            SyncChrome();
        }

        private void OnStatusTimeout(object sender, EventArgs e)
        {
            _statusTimer.Stop();
            _card.SetStatusMessage("");
            SyncChrome();
        }

        /// <summary>
        /// Pushes saved state / footer text into the WPF tree without re-arming the paint report:
        /// a status change must not steal the first-paint timing of the result being shown.
        /// </summary>
        private void SyncChrome()
        {
            if (_view == null || !Visible) return;
            EnsureWorkArea();
            Reflow();
            PlaceWindow(true);
        }

        /// <summary>Hides the popup without raising Dismissed (used by the app itself).</summary>
        public void Dismiss()
        {
            HideInternal(false);
        }

        /// <summary>
        /// Starts a new lookup round: the next card anchors at <paramref name="anchorPhysical"/> and the
        /// popup forgets where the user dragged the previous round's popup to.
        /// </summary>
        public void BeginLookup(int generation, Rectangle anchorPhysical, IntPtr sourceWindow)
        {
            EndDrag(true);
            _lookupGeneration = generation;
            _anchor = anchorPhysical;
            _sourceForeground = sourceWindow == Handle ? IntPtr.Zero : sourceWindow;
            _userDragged = false;
            _hasManualLocation = false;
            _manualLocation = Point.Empty;
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                return cp;
            }
        }

        private void ShowInternal(Rectangle anchor, IntPtr sourceWindow)
        {
            StopEscSwallow(false);
            EndDrag(true);

            _anchor = anchor;
            if (_anchor.Width <= 0 && _anchor.Height <= 0)
            {
                PopupNative.POINT cursor;
                if (PopupNative.GetCursorPos(out cursor)) _anchor = new Rectangle(cursor.X, cursor.Y, 0, 0);
            }

            // Bind the card to the window the round was started in, never to whatever happens to be
            // in front when the result arrives: a late result must not start swallowing the keys of
            // an app the user switched to meanwhile. An unbound round (zero source) keeps passing
            // every key through; only the popup itself falls back to owning the keyboard.
            IntPtr boundSource = sourceWindow == Handle ? IntPtr.Zero : sourceWindow;

            if (!IsHandleCreated)
            {
                _probe = true;
                try
                {
                    CreateHandle();
                }
                finally
                {
                    _probe = false;
                }
            }

            EnsureCardView();
            // Build the new content before measuring: the WPF card is its own source of truth for
            // the window size, and a final card arms its first-paint report for this generation.
            _view.Refresh(_lookupGeneration, !_card.IsLoading);

            if (!_hasManualLocation) ProbeMonitor();
            _dpi = PopupNative.GetDpiForWindowSafe(Handle);
            _scale = Math.Max(0.5f, _dpi / 96f);
            Reflow();
            PlaceWindow(false);

            bool wasVisible = Visible;
            if (!wasVisible) Show();
            PlaceWindow(true);
            if (!wasVisible && (_view == null || MeasureDpi() != _lastMeasuredDpi))
            {
                // The island only knows its composition scale once the window is up, so re-measure
                // on the next message turn only when the real scale differs from the probed DPI.
                BeginInvoke((Action)RelayoutAfterShow);
            }
            InstallHooks(boundSource);
            // One entrance per appearance; an update to an already visible card must not re-fade.
            if (!wasVisible) _view.Enter();
        }

        /// <summary>
        /// Builds the WPF island ahead of the first lookup: window handle, card view, theme and one
        /// hidden layout pass. Must run on the UI thread. The window stays hidden, no hooks are
        /// installed and no first-paint report is armed; the card is left in its empty state.
        /// </summary>
        internal void WarmUp()
        {
            if (IsDisposed || _view != null) return;

            if (!IsHandleCreated)
            {
                _probe = true;
                try
                {
                    CreateHandle();
                }
                finally
                {
                    _probe = false;
                }
            }

            EnsureCardView();

            // A throwaway loading card jits the layout path; the renderer is reset right after so
            // the first real show starts from the same empty state as before.
            _card.SetLoading("正在查询…");
            _view.Refresh(_lookupGeneration, false);
            _view.MeasurePixels(96, 400, 1200);
            _card.Reset(_lookupGeneration);
            // The probe card is thrown away: stop its spinner and drop the warmed visuals.
            _view.ClearVisual();
        }

        private void EnsureCardView()
        {
            if (_view != null) return;
            _view = CreateCardView();
            _view.ActionRequested += OnCardActionRequested;
            _view.ResultRendered += OnCardResultRendered;
            _wpfHost = _view.Host;
            Controls.Add(_wpfHost);
            // Force the ElementHost HWND now: while the form is hidden CreateControl alone does not
            // create the child HwndSource, so PresentationSource would be null and the first measure
            // would fall back to 96 DPI on a scaled monitor. Reading Handle creates it without
            // showing or activating the window.
            IntPtr connected = _wpfHost.Handle;
        }

        /// <summary>Re-measures the first frame with the island's real composition scale.</summary>
        private void RelayoutAfterShow()
        {
            if (IsDisposed || !Visible) return;
            if (_view != null && MeasureDpi() == _lastMeasuredDpi) return;
            Reflow();
            PlaceWindow(true);
        }

        /// <summary>
        /// Settles a visible card after a DPI change. The island takes its new composition scale
        /// only after the form handled WM_DPICHANGED, so re-measure at the target DPI: a card that
        /// shrank keeps its old pixel width otherwise, because the first frame was measured at the
        /// island's stale scale.
        /// </summary>
        private void RelayoutAfterDpiChange(int dpi)
        {
            if (IsDisposed || !Visible || _dragging || dpi != _dpi) return;
            // Measure from where the window actually is: the anchor may sit on the monitor the
            // card just left, and anchoring to it would drag a non-manual card back there.
            Reflow(new Point(Left + _clientWidth / 2, Top + _totalHeight / 2), dpi);
            PlaceWindow(true);
        }

        /// <summary>
        /// Separate frame so the JIT keeps WPF types out of every other method until the card is
        /// actually needed; constructing or merely starting the app never loads WPF.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private IPopupCardView CreateCardView()
        {
            return new PopupCardView(_card);
        }

        private void OnCardResultRendered(int generation, long timestamp)
        {
            // A late render from a superseded round must not complete the newer one.
            if (generation != _lookupGeneration || generation == _reportedGeneration) return;
            _reportedGeneration = generation;
            EventHandler<long> handler = FirstResultPainted;
            if (handler != null) handler(this, timestamp);
        }

        private void ProbeMonitor()
        {
            if (_anchor.Width <= 0 && _anchor.Height <= 0) return;
            int x = _anchor.Left + _anchor.Width / 2;
            int y = _anchor.Top + _anchor.Height / 2;
            _probe = true;
            try
            {
                PopupNative.SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0,
                    PopupNative.SWP_NOSIZE | PopupNative.SWP_NOZORDER | PopupNative.SWP_NOACTIVATE);
            }
            finally
            {
                _probe = false;
            }
        }

        private void Reflow()
        {
            Reflow(PlacementCenter());
        }

        private void Reflow(Point center)
        {
            Reflow(center, MeasureDpi());
        }

        /// <summary>
        /// Measures the card at <paramref name="dpi"/>. A DPI change passes the monitor's target
        /// DPI explicitly: <see cref="MeasureDpi"/> still sees the island's previous scale until
        /// the island has processed the same change, and measuring at that stale scale would keep
        /// a shrinking card at its old pixel size.
        /// </summary>
        private void Reflow(Point center, int dpi)
        {
            _lastMeasuredDpi = dpi;
            _scale = Math.Max(0.5f, _dpi / 96f);

            Rectangle work = PopupNative.GetWorkArea(center);
            if (work.Width <= 0 || work.Height <= 0)
            {
                work = Screen.FromPoint(center).WorkingArea;
            }
            _workArea = work;

            int available = Math.Max(S(200), work.Width - S(16));
            Size size = _view == null
                ? Size.Empty
                : _view.MeasurePixels(dpi, available, work.Height - S(24));
            _clientWidth = size.Width;
            _totalHeight = size.Height;
        }

        /// <summary>
        /// The WPF island renders at its own composition scale. Measuring against the larger of that
        /// and the window DPI keeps a mid-transition mixed-DPI island from clipping the card.
        /// </summary>
        private int MeasureDpi()
        {
            int dpi = _dpi;
            if (_view != null)
            {
                int render = _view.RenderDpi;
                if (render > dpi) dpi = render;
            }
            return dpi;
        }

        /// <summary>Monitor probe point: the dragged position wins over the capture anchor.</summary>
        private Point PlacementCenter()
        {
            if (_hasManualLocation)
            {
                return new Point(_manualLocation.X + _clientWidth / 2, _manualLocation.Y + _totalHeight / 2);
            }
            return _anchor.Width <= 0 && _anchor.Height <= 0
                ? _anchor.Location
                : new Point(_anchor.Left + _anchor.Width / 2, _anchor.Top + _anchor.Height / 2);
        }

        private void PlaceWindow(bool show)
        {
            if (!IsHandleCreated) return;
            Rectangle work = _workArea;
            if (work.Width <= 0 || work.Height <= 0)
            {
                work = PopupNative.GetWorkArea(PlacementCenter());
            }
            if (work.Width <= 0 || work.Height <= 0)
            {
                work = Screen.FromPoint(PlacementCenter()).WorkingArea;
            }

            int x;
            int y;
            if (_hasManualLocation)
            {
                // A dragged popup keeps its top-left corner for the rest of the lookup generation.
                x = _manualLocation.X;
                y = _manualLocation.Y;
            }
            else
            {
                Point origin = AnchorOrigin();
                x = origin.X;
                y = origin.Y;
            }

            Point clamped = ClampToWork(work, x, y, _clientWidth, _totalHeight);
            if (_hasManualLocation) _manualLocation = clamped;

            uint flags = PopupNative.SWP_NOACTIVATE | (show ? PopupNative.SWP_SHOWWINDOW : 0);
            PopupNative.SetWindowPos(Handle, PopupNative.HWND_TOPMOST, clamped.X, clamped.Y,
                _clientWidth, _totalHeight, flags);
        }

        /// <summary>Unclamped top-left for anchor placement: below the selection, else above it.</summary>
        private Point AnchorOrigin()
        {
            int x = _anchor.Left + (_anchor.Width - _clientWidth) / 2;
            int y = _anchor.Bottom + AnchorGapPx;
            if (y + _totalHeight > _workArea.Bottom)
            {
                int above = _anchor.Top - _totalHeight - AnchorGapPx;
                y = above >= _workArea.Top ? above : _workArea.Bottom - _totalHeight;
            }
            return new Point(x, y);
        }

        private static Point ClampToWork(Rectangle work, int x, int y, int width, int height)
        {
            int maxX = work.Right - width;
            if (maxX < work.Left) maxX = work.Left;
            if (x > maxX) x = maxX;
            if (x < work.Left) x = work.Left;

            int maxY = work.Bottom - height;
            if (maxY < work.Top) maxY = work.Top;
            if (y > maxY) y = maxY;
            if (y < work.Top) y = work.Top;

            return new Point(x, y);
        }

        internal static string ErrorText(ErrorCode code)
        {
            switch (code)
            {
                case ErrorCode.Network:
                    return "网络连接失败，请检查网络后重试";
                case ErrorCode.Timeout:
                    return "请求超时，请重试";
                case ErrorCode.Parse:
                    return "返回数据解析失败";
                case ErrorCode.NotFound:
                    return "未找到该词";
                case ErrorCode.RateLimited:
                    return "请求过于频繁，请稍后再试";
                case ErrorCode.OcrEmpty:
                    return "未识别到文字，请重新框选";
                case ErrorCode.OcrUnavailable:
                    return "系统 OCR 不可用";
                case ErrorCode.AudioUnavailable:
                    return "发音暂不可用";
                case ErrorCode.KeyPoisoned:
                    return "翻译服务密钥异常，请稍后重试";
                case ErrorCode.HttpRejected:
                    return "翻译服务拒绝了请求";
                case ErrorCode.AuthFailed:
                    return "API 密钥无效或无权限，请检查翻译设置";
                case ErrorCode.ConfigInvalid:
                    return "自定义翻译源配置不完整，请填写接口地址和模型";
                default:
                    return "服务暂时不可用，请重试";
            }
        }

        private bool CanCopy
        {
            get { return _card.GetCopyText().Length > 0; }
        }

        private void CopyCurrentContent()
        {
            string text = _card.GetCopyText();
            if (text.Length == 0) return;
            try
            {
                Clipboard.SetText(text);
                SetTransientStatus("已复制");
            }
            catch (ExternalException)
            {
                SetTransientStatus("剪贴板被占用，复制失败");
            }
        }

        private void ScrollBy(int delta)
        {
            // Scrolling needs a connected island; before the first show there is nothing to scroll.
            if (_view != null) _view.ScrollBy(delta);
        }

        /// <summary>Scrollability comes from the card that is actually laid out right now.</summary>
        private bool CanScroll
        {
            get { return _view != null && _view.CanScroll; }
        }

        private void SetExpanded(bool expanded)
        {
            if (!_card.SetExpanded(expanded)) return;
            if (_view != null)
            {
                // Rebuild the body for the new state; the paint report stays armed, but the card
                // already reported this generation so the refresh cannot duplicate it.
                _view.Refresh(_lookupGeneration, !_card.IsLoading);
            }
            EnsureWorkArea();
            Reflow();
            PlaceWindow(Visible);
        }

        private void EnsureWorkArea()
        {
            if (_workArea.Width > 0 && _workArea.Height > 0) return;
            Point center = _anchor.Width <= 0 && _anchor.Height <= 0
                ? _anchor.Location
                : new Point(_anchor.Left + _anchor.Width / 2, _anchor.Top + _anchor.Height / 2);
            _workArea = PopupNative.GetWorkArea(center);
        }

        private int S(int logical)
        {
            int value = (int)Math.Round(logical * _scale);
            return value < 1 ? 1 : value;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Win11: DWM draws the rounded corners and shadow itself. On Win10 this is a no-op
            // and the WPF card's own border stays crisp (no 1-bit region clipping).
            WpfChrome.TryApplyCorners(Handle);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UninstallHooks();
            base.OnHandleDestroyed(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideInternal(true);
                return;
            }
            base.OnFormClosing(e);
        }

        /// <summary>
        /// Routes presses raised by the WPF card. The card keeps keyboard focus away from this form,
        /// so input arrives through WPF events instead of WinForms mouse messages.
        /// </summary>
        private void OnCardActionRequested(CardHit hit)
        {
            switch (hit)
            {
                case CardHit.Header:
                    BeginDrag();
                    return;
                case CardHit.Close:
                    // Works from any foreground window: the card never takes focus.
                    HideInternal(true);
                    return;
                case CardHit.Copy:
                    if (CanCopy) CopyCurrentContent();
                    return;
                case CardHit.Retry:
                    if (_card.RetrySubmitted) return;
                    // One shot: a double click must not queue a second retry generation.
                    _card.MarkRetrySubmitted();
                    RaiseRetryRequested();
                    return;
                case CardHit.Save:
                    RaiseSaveRequested();
                    return;
                case CardHit.Audio:
                    RaiseAudioRequested();
                    return;
                case CardHit.Expand:
                    SetExpanded(!_card.Expanded);
                    return;
            }
        }

        private void BeginDrag()
        {
            PopupNative.POINT cursor;
            if (!PopupNative.GetCursorPos(out cursor)) return;
            _dragCursorOrigin = cursor;
            _dragWindowOrigin = new Point(Left, Top);
            _dragging = true;
            // Passive capture: WM_MOUSEMOVE/WM_LBUTTONUP come back here without activating the form.
            Capture = true;
        }

        /// <summary>Moves the window from physical cursor deltas; the form never activates.</summary>
        private void MoveDrag()
        {
            PopupNative.POINT cursor;
            if (!PopupNative.GetCursorPos(out cursor)) return;
            int x = _dragWindowOrigin.X + (cursor.X - _dragCursorOrigin.X);
            int y = _dragWindowOrigin.Y + (cursor.Y - _dragCursorOrigin.Y);
            if (x == Left && y == Top) return;

            _userDragged = true;
            _hasManualLocation = true;
            _manualLocation = new Point(x, y);
            PopupNative.SetWindowPos(Handle, PopupNative.HWND_TOPMOST, x, y, 0, 0,
                PopupNative.SWP_NOSIZE | PopupNative.SWP_NOACTIVATE);
        }

        /// <summary>
        /// Single exit from a drag. <paramref name="releaseCapture"/> stays false when the capture was
        /// already lost (or is being released by the caller) so re-clearing cannot recurse.
        /// </summary>
        private void EndDrag(bool releaseCapture = true)
        {
            bool wasDragging = _dragging;
            _dragging = false;
            if (releaseCapture && Capture) Capture = false;
            if (!wasDragging) return;

            // Persist the final top-left only when the window actually moved (not a stray click,
            // and not a capture loss during a Show that re-anchors the card).
            var now = new Point(Left, Top);
            if (now != _dragWindowOrigin)
            {
                _userDragged = true;
                _hasManualLocation = true;
                _manualLocation = now;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                MoveDrag();
                return;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging) EndDrag(true);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            // Only a lost capture ends the drag; acquiring capture also raises this event.
            if (_dragging && !Capture) EndDrag(false);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == PopupNative.WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)PopupNative.MA_NOACTIVATE;
                return;
            }

            if (m.Msg == PopupNative.WM_DPICHANGED)
            {
                // The probe move only asks which monitor the anchor sits on; it is not a real DPI change.
                if (_probe) return;
                // Fully owned: WinForms would re-apply its own centered bounds after this message,
                // which snaps a dragged card away from the suggested rectangle.
                HandleDpiChanged(m.WParam, m.LParam);
                return;
            }

            if (m.Msg == PopupNative.WM_KEYDOWN || m.Msg == PopupNative.WM_SYSKEYDOWN)
            {
                if (HandleShortcut(m.WParam.ToInt32())) return;
            }

            // Wheel input is forwarded once by the low-level mouse hook (the WPF child owns every
            // pixel of the client area, so a second form-level handler would double-scroll).

            if (m.Msg == WM_CANCELMODE && _dragging)
            {
                // Something else took the mouse (dialog, menu, another window's capture).
                EndDrag(true);
            }

            if (m.Msg == PopupNative.WM_ERASEBKGND)
            {
                m.Result = (IntPtr)1;
                return;
            }

            base.WndProc(ref m);
        }

        private void HandleDpiChanged(IntPtr wParam, IntPtr lParam)
        {
            int dpi = (int)((long)wParam & 0xFFFF);
            if (dpi <= 0) dpi = PopupNative.GetDpiForWindowSafe(Handle);

            var suggested = (PopupNative.RECT)Marshal.PtrToStructure(lParam, typeof(PopupNative.RECT));
            var suggestedCenter = new Point(suggested.Left + (suggested.Right - suggested.Left) / 2,
                suggested.Top + (suggested.Bottom - suggested.Top) / 2);

            _dpi = dpi;
            _scale = Math.Max(0.5f, _dpi / 96f);
            Reflow(suggestedCenter, dpi);

            bool manual = _dragging || _userDragged || _hasManualLocation;
            int x;
            int y;
            if (manual)
            {
                // Keep the user's placement on the new monitor, clamped unless mid-drag.
                x = suggested.Left;
                y = suggested.Top;
                if (!_dragging)
                {
                    Point clamped = ClampToWork(_workArea, x, y, _clientWidth, _totalHeight);
                    x = clamped.X;
                    y = clamped.Y;
                }
                _userDragged = true;
                _hasManualLocation = true;
                _manualLocation = new Point(x, y);
            }
            else
            {
                Point origin = AnchorOrigin();
                Point clamped = ClampToWork(_workArea, origin.X, origin.Y, _clientWidth, _totalHeight);
                x = clamped.X;
                y = clamped.Y;
            }

            PopupNative.SetWindowPos(Handle, PopupNative.HWND_TOPMOST, x, y, _clientWidth, _totalHeight,
                PopupNative.SWP_NOACTIVATE);

            if (_dragging)
            {
                // Re-sample the drag origin so crossing mixed-DPI monitors does not jump.
                PopupNative.POINT cursor;
                if (PopupNative.GetCursorPos(out cursor)) _dragCursorOrigin = cursor;
                _dragWindowOrigin = new Point(x, y);
            }
            else if (Visible)
            {
                // The island still reports the old scale here; settle the frame once it lands.
                BeginInvoke(new Action<int>(RelayoutAfterDpiChange), dpi);
            }
        }

        private bool HandleShortcut(int key)
        {
            switch (key)
            {
                case PopupNative.VK_ESCAPE:
                    // The loading placeholder never owns Esc: HotkeyWindow's cancel hook does.
                    if (_card.IsLoading) return false;
                    HideInternal(true);
                    return true;
                case PopupNative.VK_S:
                    if (!_card.IsWord) return false;
                    RaiseSaveRequested();
                    return true;
                case PopupNative.VK_P:
                    if (!_card.IsWord) return false;
                    RaiseAudioRequested();
                    return true;
                case PopupNative.VK_C:
                    if (!CanCopy) return false;
                    CopyCurrentContent();
                    return true;
                case PopupNative.VK_RETURN:
                case PopupNative.VK_RIGHT:
                    if (!_card.IsWord || _card.Expanded) return false;
                    SetExpanded(true);
                    return true;
                case PopupNative.VK_LEFT:
                    if (!_card.IsWord || !_card.Expanded) return false;
                    SetExpanded(false);
                    return true;
                case PopupNative.VK_UP:
                    if (!CanScroll) return false;
                    ScrollBy(-S(40));
                    return true;
                case PopupNative.VK_DOWN:
                    if (!CanScroll) return false;
                    ScrollBy(S(40));
                    return true;
                default:
                    return false;
            }
        }

        private void RaiseSaveRequested()
        {
            EventHandler handler = SaveRequested;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private void RaiseAudioRequested()
        {
            EventHandler handler = AudioRequested;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private void RaiseRetryRequested()
        {
            EventHandler handler = RetryRequested;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private void RaiseDismissed()
        {
            EventHandler handler = Dismissed;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private void HideInternal(bool userInitiated)
        {
            // While the rest of an Esc press is still being swallowed, only the leftover
            // VK_ESCAPE messages need the keyboard hook; everything else is torn down.
            UninstallHooks(_swallowingEsc);
            EndDrag(true);
            bool wasVisible = Visible;
            if (_view != null)
            {
                if (_card.IsLoading)
                {
                    // A hidden loading card: drop its stopped spinner tree so the next identical
                    // ShowLoading rebuilds a running spinner instead of reusing the frozen one.
                    _view.ClearVisual();
                }
                else
                {
                    _view.CancelPendingPaint();
                }
            }
            if (IsHandleCreated) Hide();
            if (wasVisible && userInitiated) RaiseDismissed();
        }

        private void InstallHooks(IntPtr sourceForeground)
        {
            UninstallHooks();
            _sourceForeground = sourceForeground == Handle ? IntPtr.Zero : sourceForeground;
            if (!Visible) return;

            IntPtr module = PopupNative.GetModuleHandle(null);
            _kbProc = KeyboardHookProc;
            _mouseProc = MouseHookProc;
            _kbHook = PopupNative.SetWindowsHookEx(PopupNative.WH_KEYBOARD_LL, _kbProc, module, 0);
            _mouseHook = PopupNative.SetWindowsHookEx(PopupNative.WH_MOUSE_LL, _mouseProc, module, 0);
        }

        private void UninstallHooks(bool keepKeyboardHook = false)
        {
            if (!keepKeyboardHook)
            {
                if (_kbHook != IntPtr.Zero)
                {
                    PopupNative.UnhookWindowsHookEx(_kbHook);
                    _kbHook = IntPtr.Zero;
                }
                _kbProc = null;
            }
            if (_mouseHook != IntPtr.Zero)
            {
                PopupNative.UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
            _mouseProc = null;
            _consumedKeys.Clear();
        }

        private IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode < 0) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);

            int message = wParam.ToInt32();
            bool down = message == PopupNative.WM_KEYDOWN || message == PopupNative.WM_SYSKEYDOWN;
            bool up = message == PopupNative.WM_KEYUP || message == PopupNative.WM_SYSKEYUP;
            if (!down && !up) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);

            var info = (PopupNative.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam,
                typeof(PopupNative.KBDLLHOOKSTRUCT));
            int key = info.vkCode;

            if (_swallowingEsc)
            {
                // The popup is hidden already, but the rest of this Esc press must not reach the
                // background app: swallow VK_ESCAPE until it comes up, or the safety timer fires.
                if (key != PopupNative.VK_ESCAPE)
                {
                    return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);
                }
                if (up) PostStopEscSwallow();
                return (IntPtr)1;
            }

            if (!Visible) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);

            if (up)
            {
                if (_consumedKeys.Remove(key)) return (IntPtr)1;
                return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);
            }

            // Intercept only while our own card sits in the window that spawned it; anything else
            // (another app in front, loading placeholder) must receive every key untouched.
            if (!IsShortcutContext() || HasModifier())
            {
                return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);
            }

            if (key == PopupNative.VK_ESCAPE)
            {
                // Hide from the posted action, but keep the keyboard hook installed so key
                // repeat and the matching key up of this press are swallowed as well.
                BeginEscSwallow();
                PostKeyAction(key);
                return (IntPtr)1;
            }

            bool repeat = _consumedKeys.Contains(key);
            if (repeat && key != PopupNative.VK_UP && key != PopupNative.VK_DOWN)
            {
                return (IntPtr)1;
            }
            if (!ShouldHandleKey(key))
            {
                return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);
            }

            _consumedKeys.Add(key);
            PostKeyAction(key);
            return (IntPtr)1;
        }

        /// <summary>
        /// True when keys belong to this card: visible, not the loading placeholder (HotkeyWindow
        /// owns Esc there), and our source window or the popup itself still has foreground.
        /// </summary>
        private bool IsShortcutContext()
        {
            if (!Visible || _card.IsLoading) return false;
            IntPtr fg = PopupNative.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            return fg == Handle || (fg == _sourceForeground && _sourceForeground != IntPtr.Zero);
        }

        private void BeginEscSwallow()
        {
            _swallowingEsc = true;
            if (_escTimer == null)
            {
                _escTimer = new Timer();
                _escTimer.Tick += OnEscSwallowTimeout;
            }
            _escTimer.Interval = 800;
            _escTimer.Stop();
            _escTimer.Start();
        }

        /// <summary>Clears the Esc-swallow state; unhooks the keyboard hook unless a reinstall follows.</summary>
        private void StopEscSwallow(bool unhookKeyboard)
        {
            _swallowingEsc = false;
            if (_escTimer != null) _escTimer.Stop();
            if (!unhookKeyboard || _kbHook == IntPtr.Zero) return;

            PopupNative.UnhookWindowsHookEx(_kbHook);
            _kbHook = IntPtr.Zero;
            _kbProc = null;
        }

        private void OnEscSwallowTimeout(object sender, EventArgs e)
        {
            StopEscSwallow(true);
        }

        private void PostStopEscSwallow()
        {
            if (!IsHandleCreated || IsDisposed)
            {
                StopEscSwallow(true);
                return;
            }
            try
            {
                BeginInvoke(new Action(delegate { StopEscSwallow(true); }));
            }
            catch (InvalidOperationException)
            {
                StopEscSwallow(true);
            }
        }

        private bool ShouldHandleKey(int key)
        {
            switch (key)
            {
                case PopupNative.VK_ESCAPE:
                    return !_card.IsLoading;
                case PopupNative.VK_S:
                case PopupNative.VK_P:
                    return _card.IsWord;
                case PopupNative.VK_C:
                    return CanCopy;
                case PopupNative.VK_RETURN:
                case PopupNative.VK_RIGHT:
                    return _card.IsWord && !_card.Expanded;
                case PopupNative.VK_LEFT:
                    return _card.IsWord && _card.Expanded;
                case PopupNative.VK_UP:
                case PopupNative.VK_DOWN:
                    return CanScroll;
                default:
                    return false;
            }
        }

        private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && Visible && _dragging)
            {
                // The WPF child owns every mouse message inside the client area, so the drag is
                // driven from the low-level hook instead of WinForms capture.
                int dragMessage = wParam.ToInt32();
                if (dragMessage == PopupNative.WM_MOUSEMOVE)
                {
                    PostDragMove();
                    return PopupNative.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                }
                if (dragMessage == WM_LBUTTONUP)
                {
                    PostDragEnd();
                    return PopupNative.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                }
            }

            if (nCode >= 0 && Visible && wParam.ToInt32() == PopupNative.WM_MOUSEWHEEL)
            {
                PopupNative.MSLLHOOKSTRUCT info = (PopupNative.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam,
                    typeof(PopupNative.MSLLHOOKSTRUCT));
                var point = new Point(info.pt.X, info.pt.Y);
                if (Bounds.Contains(point) && CanScroll)
                {
                    int delta = (short)((info.mouseData >> 16) & 0xFFFF);
                    if (delta != 0)
                    {
                        PostScroll(delta > 0 ? -S(40) : S(40));
                        return (IntPtr)1;
                    }
                }
            }
            return PopupNative.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_CANCELMODE = 0x001F;

        private void PostDragMove()
        {
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke(new Action(MoveDrag));
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void PostDragEnd()
        {
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() => EndDrag(true)));
            }
            catch (InvalidOperationException)
            {
            }
        }

        private static bool HasModifier()
        {
            return IsDown(PopupNative.VK_CONTROL) || IsDown(PopupNative.VK_MENU) ||
                   IsDown(PopupNative.VK_SHIFT) ||
                   IsDown(PopupNative.VK_LWIN) || IsDown(PopupNative.VK_RWIN);
        }

        private static bool IsDown(int key)
        {
            return (PopupNative.GetKeyState(key) & 0x8000) != 0;
        }

        private void PostScroll(int delta)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke(new Action<int>(ScrollBy), delta);
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void PostKeyAction(int key)
        {
            if (!IsHandleCreated || IsDisposed) return;
            int generation = _lookupGeneration;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    // A newer lookup or a foreground change since the hook fired means the key is stale.
                    if (generation != _lookupGeneration) return;
                    if (!IsShortcutContext()) return;
                    HandleShortcut(key);
                }));
            }
            catch (InvalidOperationException)
            {
            }
        }

        /// <summary>
        /// Everything the form needs from the WPF card, expressed without WPF types so the form's
        /// own signatures stay plain WinForms.
        /// </summary>
        private interface IPopupCardView : IDisposable
        {
            Control Host { get; }
            int RenderDpi { get; }
            bool CanScroll { get; }
            event Action<CardHit> ActionRequested;
            event Action<int, long> ResultRendered;
            void Refresh(int generation, bool finalResult);
            System.Drawing.Size MeasurePixels(int dpi, int widthPx, int maxHeightPx);
            bool ScrollBy(int deltaPx);
            void CancelPendingPaint();
            void ClearVisual();
            void Enter();
        }

        private sealed class PopupCardView : IPopupCardView
        {
            private readonly WpfLookupCard _card;
            private readonly Control _host;

            internal PopupCardView(LookupCardRenderer renderer)
            {
                _card = new WpfLookupCard(renderer);
                _card.ActionRequested += delegate(CardHit hit)
                {
                    Action<CardHit> handler = ActionRequested;
                    if (handler != null) handler(hit);
                };
                _card.ResultRendered += delegate(int generation, long timestamp)
                {
                    Action<int, long> handler = ResultRendered;
                    if (handler != null) handler(generation, timestamp);
                };
                _host = WpfChrome.CreateHost(_card, true);
            }

            public Control Host
            {
                get { return _host; }
            }

            public int RenderDpi
            {
                get
                {
                    System.Windows.PresentationSource source =
                        System.Windows.PresentationSource.FromVisual(_card);
                    if (source == null || source.CompositionTarget == null) return 96;
                    double scale = source.CompositionTarget.TransformToDevice.M11;
                    return scale > 0 ? (int)Math.Round(scale * 96d) : 96;
                }
            }

            public bool CanScroll
            {
                get { return _card.CanScroll; }
            }

            public event Action<CardHit> ActionRequested;
            public event Action<int, long> ResultRendered;

            public void Refresh(int generation, bool finalResult)
            {
                _card.Refresh(generation, finalResult);
            }

            public System.Drawing.Size MeasurePixels(int dpi, int widthPx, int maxHeightPx)
            {
                return _card.MeasurePixels(dpi, widthPx, maxHeightPx);
            }

            public bool ScrollBy(int deltaPx)
            {
                return _card.ScrollBy(deltaPx);
            }

            public void CancelPendingPaint()
            {
                _card.CancelPendingPaint();
            }

            public void ClearVisual()
            {
                _card.ClearVisual();
            }

            public void Enter()
            {
                WpfMotion.Enter(_card);
            }

            public void Dispose()
            {
                // The card is disposed with the view; its events cannot be cleared from outside.
                _card.Dispose();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopEscSwallow(true);
                if (_escTimer != null)
                {
                    _escTimer.Stop();
                    _escTimer.Tick -= OnEscSwallowTimeout;
                    _escTimer.Dispose();
                    _escTimer = null;
                }
                UninstallHooks();
                if (_statusTimer != null)
                {
                    _statusTimer.Stop();
                    _statusTimer.Tick -= OnStatusTimeout;
                    _statusTimer.Dispose();
                    _statusTimer = null;
                }
                if (_view != null)
                {
                    // Tear the island down before its content: the host removes its HwndSource hook
                    // and drops the child, so no WPF callback can reach the disposed card.
                    if (_wpfHost != null)
                    {
                        Controls.Remove(_wpfHost);
                        _wpfHost.Dispose();
                    }
                    _view.Dispose();
                    _view = null;
                    _wpfHost = null;
                }
                _card.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}