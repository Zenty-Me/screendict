using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ScreenDict.Core;

namespace ScreenDict.UI.Popup
{
    /// <summary>
    /// Activating single-overlay launcher: a Spotlight-style porcelain header with the shared
    /// lookup card below it. The header chrome is a WPF island loaded on first show; the query
    /// box stays a native edit control, a sibling of the island, so typing, IME composition and
    /// WM_CHAR keep behaving like a plain Win32 window. This form owns the window, placement,
    /// keyboard routing and the card state facade.
    /// </summary>
    public sealed class QuickLauncherForm : Form
    {
        private const string InputPlaceholder = "输入单词或句子";
        // The key hints live in the WPF row: the native edit clips its placeholder instead of
        // ellipsizing it, so the long sentence never fits there at any DPI.
        private const string HintEmpty = "Enter 查询 · Shift+Enter 整句";
        private const string HintShort = "继续输入，或按 Enter 直接查询";
        private const string HintRight = "Esc 取消";
        private const string UiFamily = "Microsoft YaHei UI";

        private const int LogicalWidth = 520;
        private const int LogicalMargin = 12;
        private const int LogicalHintHeight = 20;

        private const int DebounceMs = 180;
        private const int StatusMs = 1800;
        private const int WM_CANCELMODE = 0x001F;

        /// <summary>
        /// Single-line borderless edit control that paints its own placeholder (the native cue
        /// banner hides while focused), forwards the wheel to the card, and reports IME
        /// composition so Enter never submits a half-composed query.
        /// </summary>
        private sealed class InputControl : TextBox
        {
            private const int WmPaint = 0x000F;
            private const int WmInputLangChange = 0x0051;
            private const int WmChar = 0x0102;
            private const int WmImeStartComposition = 0x010D;
            private const int WmImeEndComposition = 0x010E;
            private const int WmImeComposition = 0x010F;
            private const int WmMouseWheel = 0x020A;
            private const int WmImeNotify = 0x0282;
            private const int ImnSetConversionMode = 0x0006;
            private const int ImnSetOpenStatus = 0x0008;
            private const int GcsCompStr = 0x0008;
            private const int GcsResultStr = 0x0800;

            public string Placeholder = "";
            public Color PlaceholderColor = Color.Gray;

            /// <summary>Wheel delta while the pointer is over the edit box; the card owns scrolling.</summary>
            public Action<int> WheelScrolled;

            /// <summary>Raised with true after composition starts and false after it ends.</summary>
            public Action<bool> ComposingChanged;

            /// <summary>Raised when Enter reaches WM_CHAR (not consumed by an active IME composition).</summary>
            public Action<bool> EnterPressed;

            /// <summary>Raised when Esc reaches WM_CHAR (not consumed by an active IME composition).</summary>
            public Action EscapePressed;

            public bool Composing { get; private set; }

            private string _pendingCompText = "";
            private bool _receivedResult;
            private bool _imeSwitched;

            public void ResetImeState()
            {
                Composing = false;
                _pendingCompText = "";
                _receivedResult = false;
                _imeSwitched = false;
            }

            public bool IsComposing()
            {
                if (Composing) return true;
                if (!IsHandleCreated) return false;
                IntPtr himc = ImmGetContext(Handle);
                if (himc == IntPtr.Zero) return false;
                try
                {
                    return ImmGetCompositionStringW(himc, GcsCompStr, null, 0) > 0;
                }
                finally
                {
                    ImmReleaseContext(Handle, himc);
                }
            }

            private string ReadCompositionString(int index)
            {
                if (!IsHandleCreated) return "";
                IntPtr himc = ImmGetContext(Handle);
                if (himc == IntPtr.Zero) return "";
                try
                {
                    int bytes = ImmGetCompositionStringW(himc, index, null, 0);
                    if (bytes <= 0) return "";
                    var buf = new byte[bytes];
                    int read = ImmGetCompositionStringW(himc, index, buf, bytes);
                    if (read <= 0) return "";
                    return System.Text.Encoding.Unicode.GetString(buf, 0, read);
                }
                finally
                {
                    ImmReleaseContext(Handle, himc);
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WmImeStartComposition)
                {
                    Composing = true;
                    _pendingCompText = "";
                    _receivedResult = false;
                    _imeSwitched = false;
                    base.WndProc(ref m);
                    if (ComposingChanged != null) ComposingChanged(true);
                    return;
                }

                if (m.Msg == WmImeComposition)
                {
                    int flags = (int)m.LParam;
                    if ((flags & GcsResultStr) != 0)
                    {
                        _receivedResult = true;
                        _pendingCompText = "";
                    }
                    if ((flags & GcsCompStr) != 0)
                    {
                        string comp = ReadCompositionString(GcsCompStr);
                        if (!string.IsNullOrEmpty(comp))
                        {
                            _pendingCompText = comp;
                            _receivedResult = false;
                        }
                        else if (!_imeSwitched)
                        {
                            _pendingCompText = "";
                        }
                    }
                    else if (flags == 0 && !_imeSwitched)
                    {
                        _pendingCompText = "";
                    }
                    base.WndProc(ref m);
                    return;
                }

                if (m.Msg == WmImeNotify)
                {
                    int cmd = (int)m.WParam;
                    if ((cmd == ImnSetConversionMode || cmd == ImnSetOpenStatus) &&
                        (Composing || _pendingCompText.Length > 0))
                    {
                        _imeSwitched = true;
                    }
                    base.WndProc(ref m);
                    return;
                }

                if (m.Msg == WmInputLangChange)
                {
                    if (Composing || _pendingCompText.Length > 0) _imeSwitched = true;
                    base.WndProc(ref m);
                    return;
                }

                if (m.Msg == WmImeEndComposition)
                {
                    base.WndProc(ref m);
                    string recover = (_imeSwitched && !_receivedResult) ? _pendingCompText : "";
                    Composing = false;
                    _pendingCompText = "";
                    _receivedResult = false;
                    _imeSwitched = false;
                    // Some Chinese IMEs (e.g. Sogou) cancel composition on Shift without GCS_RESULTSTR.
                    if (recover.Length > 0) SelectedText = recover;
                    if (ComposingChanged != null) ComposingChanged(false);
                    return;
                }

                if (m.Msg == WmChar)
                {
                    int ch = (int)m.WParam;
                    if (ch == '\r')
                    {
                        if (!IsComposing() && (Control.ModifierKeys & (Keys.Control | Keys.Alt)) == 0)
                        {
                            if (EnterPressed != null) EnterPressed((Control.ModifierKeys & Keys.Shift) != 0);
                        }
                        return;
                    }
                    if (ch == 0x1B)
                    {
                        if (!IsComposing() && (Control.ModifierKeys & (Keys.Control | Keys.Alt | Keys.Shift)) == 0)
                        {
                            if (EscapePressed != null) EscapePressed();
                        }
                        return;
                    }
                }

                if (m.Msg == WmMouseWheel && WheelScrolled != null)
                {
                    WheelScrolled((short)((long)m.WParam >> 16));
                    return;
                }

                base.WndProc(ref m);
                if (m.Msg != WmPaint || Text.Length != 0 || Placeholder.Length == 0) return;

                // Skip unpainted/late-teardown states: a zero-sized or fontless control would
                // make GDI+ reject the call with ArgumentException.
                Size size = ClientSize;
                Font font = Font;
                if (size.Width < 3 || size.Height < 3 || font == null || IsDisposed) return;

                using (Graphics g = Graphics.FromHwnd(Handle))
                {
                    TextRenderer.DrawText(g, Placeholder, font,
                        new Rectangle(1, 0, size.Width - 2, size.Height), PlaceholderColor,
                        Color.Transparent,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
                        TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                        TextFormatFlags.NoPrefix);
                }
            }
        }

        private readonly InputControl _input;
        private readonly LookupCardRenderer _card = new LookupCardRenderer(CardHost.QuickLauncher);
        private readonly Timer _debounce = new Timer();

        private IQuickLauncherView _view;
        private Timer _statusTimer;
        private IntPtr _sourceWindow = IntPtr.Zero;
        private bool _closing;
        private bool _probe;
        private bool _suppressTextChange;
        private bool _cardVisible;
        private bool _dragging;
        private bool _hasManualLocation;
        private Point _manualLocation;
        private PopupNative.POINT _dragCursorOrigin;
        private Point _dragWindowOrigin;
        private int _dpi = 96;
        private float _scale = 1f;
        private int _top;
        private Rectangle _workArea;
        private Rectangle _inputSlot;

        private Font _inputFont;

        public QuickLauncherForm()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            KeyPreview = true;
            BackColor = PopupTheme.Background;
            ForeColor = PopupTheme.TextPrimary;
            Text = "ScreenDict";

            _input = new InputControl();
            _input.BorderStyle = BorderStyle.None;
            _input.Placeholder = InputPlaceholder;
            _input.PlaceholderColor = PopupTheme.Hint;
            _input.BackColor = Color.White;
            _input.ForeColor = PopupTheme.TextPrimary;
            _input.TextChanged += OnInputTextChanged;
            _input.WheelScrolled = HandleWheel;
            _input.ComposingChanged = OnComposingChanged;
            _input.EnterPressed = Submit;
            _input.EscapePressed = CloseExplicit;
            Controls.Add(_input);

            _debounce.Interval = DebounceMs;
            _debounce.Tick += OnDebounceTick;
        }

        /// <summary>Raised when the user edits the query; the app cancels any in-flight lookup.</summary>
        public event Action InputInvalidated;

        /// <summary>(trimmed query, forceSentence) — raised by Enter, Shift+Enter and the debounce timer.</summary>
        public event Action<string, bool> LookupRequested;

        /// <summary>User-initiated hide (Esc, close button, light dismiss).</summary>
        public event Action Cancelled;

        public event EventHandler SaveRequested;

        public event EventHandler AudioRequested;

        public event EventHandler RetryRequested;

        public event EventHandler<long> FirstResultPainted;

        /// <summary>Optional predicate: true when the query is already in memory cache and needs no debounce.</summary>
        public Func<string, bool> IsCachedQuery;

        /// <summary>Raised once a drag settles on a new physical top-left screen coordinate.</summary>
        public event Action<Point> LocationCommitted;

        /// <summary>Restores a persisted manual location, or clears it when null.</summary>
        public void SetSavedLocation(Point? location)
        {
            if (location.HasValue)
            {
                _hasManualLocation = true;
                _manualLocation = location.Value;
            }
            else
            {
                _hasManualLocation = false;
                _manualLocation = Point.Empty;
            }
        }

        /// <summary>The shared card renderer; the app fills it and asks for a repaint.</summary>
        internal LookupCardRenderer Card
        {
            get { return _card; }
        }

        /// <summary>
        /// Shows the launcher near <paramref name="cursorPhysical"/>. Calling it while already
        /// visible keeps the original source window and the current query/card intact.
        /// </summary>
        public void ShowFor(IntPtr sourceWindow, Point cursorPhysical)
        {
            if (IsDisposed) return;

            if (Visible)
            {
                Activate();
                _input.Focus();
                _input.SelectAll();
                return;
            }

            _sourceWindow = sourceWindow;
            if (IsHandleCreated && _sourceWindow == Handle) _sourceWindow = IntPtr.Zero;

            _closing = false;
            _suppressTextChange = true;
            _input.Text = "";
            _suppressTextChange = false;

            ResetState();
            Prepare(cursorPhysical);

            if (_sourceWindow == Handle) _sourceWindow = IntPtr.Zero;

            Show();
            Activate();
            _input.Focus();
            // Re-measure only if the island's real render scale differs from the probed guess.
            if (_view == null || Math.Abs(_view.RenderScale - _scale) > 0.001)
            {
                BeginInvoke((Action)Reflow);
            }
        }

        /// <summary>Hides without raising <see cref="Cancelled"/> and without touching the foreground window.</summary>
        public void DismissSilently()
        {
            if (!Visible) return;
            _debounce.Stop();
            StopStatusTimer();
            _closing = true;
            EndDrag(true);
            Hide();
            if (_view != null) _view.ClearVisual();
        }

        /// <summary>
        /// Re-measures the card for its current content and repaints. When
        /// <paramref name="finalResult"/> is true the next real paint of that generation raises
        /// <see cref="FirstResultPainted"/> once.
        /// </summary>
        internal void RefreshCard(int generation, bool finalResult)
        {
            if (IsDisposed) return;

            EnsureView();
            _cardVisible = true;
            if (_view != null)
            {
                _view.CardVisible = true;
                _view.Refresh(generation, finalResult);
            }
            if (IsHandleCreated) Relayout();
        }

        /// <summary>
        /// Updates the saved star in the WPF header. This never re-arms or cancels the pending
        /// first-paint report of the result already on screen.
        /// </summary>
        public void SetSavedState(bool saved)
        {
            if (IsDisposed) return;
            _card.SetSavedState(saved);
            RepaintCard();
        }

        /// <summary>Updates the card footer status without cancelling a pending first-paint report.</summary>
        public void SetStatusMessage(string message)
        {
            if (IsDisposed) return;
            _card.SetStatusMessage(message);
            RepaintCard();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW: no taskbar or alt-tab entry
                return cp;
            }
        }

        // ---------------------------------------------------------------- WPF island

        /// <summary>
        /// Loads the WPF surface on first use. Kept separate and non-inlined so creating the form
        /// never JITs the presentation types.
        /// </summary>
        private void EnsureView()
        {
            if (_view != null || !IsHandleCreated || IsDisposed) return;

            IQuickLauncherView view = QuickLauncherSurface.Create(_card);
            Control host = view.Host;
            host.Dock = DockStyle.Fill;
            Controls.Add(host);
            // Create the island window now: MeasureFrame reads its render scale, and until the
            // HwndSource exists that read falls back to the monitor DPI guess.
            IntPtr connected = host.Handle;
            host.BringToFront();
            _input.BringToFront();

            view.ActionRequested += OnViewAction;
            view.ResultRendered += OnViewResultRendered;
            view.ApplyCorners(Handle);

            _view = view;
        }

        private void OnViewAction(CardHit hit)
        {
            if (_closing || IsDisposed) return;

            switch (hit)
            {
                case CardHit.Header:
                    BeginDrag();
                    return;
                case CardHit.Close:
                    CloseExplicit();
                    return;
                case CardHit.Copy:
                    CopyCardText();
                    break;
                case CardHit.Retry:
                    if (!_card.CanRetry || _card.RetrySubmitted) return;
                    // One shot: a fast double press must not queue a second retry generation.
                    _card.MarkRetrySubmitted();
                    RaiseRetryRequested();
                    break;
                case CardHit.Save:
                    RaiseSaveRequested();
                    break;
                case CardHit.Audio:
                    RaiseAudioRequested();
                    break;
                case CardHit.Expand:
                    SetExpanded(!_card.Expanded);
                    break;
            }

            RefocusInput();
        }

        /// <summary>The card reports a committed frame; the form keeps the "never while hidden" rule.</summary>
        private void OnViewResultRendered(int generation, long timestamp)
        {
            if (!_cardVisible || !Visible || _closing) return;
            EventHandler<long> handler = FirstResultPainted;
            if (handler != null) handler(this, timestamp);
        }

        // ---------------------------------------------------------------- show / layout

        private void Prepare(Point cursorPhysical)
        {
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

            Point anchor = _hasManualLocation ? _manualLocation : cursorPhysical;
            _workArea = PopupNative.GetWorkArea(anchor);
            if (_workArea.Width <= 0 || _workArea.Height <= 0)
            {
                _workArea = Screen.FromPoint(anchor).WorkingArea;
            }

            // Probe inside the resolved monitor work area so a disconnected-monitor coordinate still picks its DPI.
            Point probePoint = new Point(
                Math.Max(_workArea.Left, Math.Min(_workArea.Right - 1, anchor.X)),
                Math.Max(_workArea.Top, Math.Min(_workArea.Bottom - 1, anchor.Y)));
            ProbeMonitor(probePoint);
            _dpi = PopupNative.GetDpiForWindowSafe(Handle);
            _scale = Math.Max(0.5f, _dpi / 96f);

            if (_hasManualLocation)
            {
                _top = Math.Max(_workArea.Top, Math.Min(_workArea.Bottom - S(80), _manualLocation.Y));
            }
            else
            {
                _top = _workArea.Top + (int)(_workArea.Height * 0.28);
            }

            EnsureView();
            Relayout();
            // The island reports the scale it really renders with only after it is connected,
            // so the native query font is rebuilt once the first measurement has landed.
            BuildFonts();
            LayoutInput();
        }

        /// <summary>Moves the hidden window onto the cursor monitor so GetDpiForWindow reports that monitor's DPI.</summary>
        private void ProbeMonitor(Point cursorPhysical)
        {
            _probe = true;
            try
            {
                PopupNative.SetWindowPos(Handle, IntPtr.Zero, cursorPhysical.X, cursorPhysical.Y, 0, 0,
                    PopupNative.SWP_NOSIZE | PopupNative.SWP_NOZORDER | PopupNative.SWP_NOACTIVATE);
            }
            finally
            {
                _probe = false;
            }
        }

        private void BuildFonts()
        {
            float scale = _view != null && _view.RenderScale > 0.1 ? (float)_view.RenderScale : _scale;
            float inputSize = 15f * scale;

            // Control.Font ignores an assignment whose font is equal to the current one, so
            // recreating the same size would leave the control on the old instance and the
            // dispose below would kill a font that is still being painted with.
            if (_inputFont != null && _inputFont.Size == inputSize) return;

            var input = new Font(UiFamily, inputSize, FontStyle.Regular, GraphicsUnit.Pixel);
            _input.Font = input;
            Font old = _inputFont;
            _inputFont = input;
            if (old != null) old.Dispose();
        }

        /// <summary>
        /// Sizes the window around the header, the hint footer or the card, keeping the top edge
        /// anchored. The card gets only the height that still fits on this monitor, so tall
        /// results scroll inside the card instead of pushing the window off screen.
        /// </summary>
        private void Relayout()
        {
            if (!IsHandleCreated || IsDisposed) return;

            Rectangle work = _workArea;
            if (work.Width <= 0 || work.Height <= 0) work = Screen.PrimaryScreen.WorkingArea;

            // The island knows the real render scale; S() must not keep the stale guess.
            if (_view != null) _scale = (float)_view.RenderScale;

            int width = S(LogicalWidth);
            int maxWidth = work.Width - S(16);
            if (maxWidth < S(240)) maxWidth = S(240);
            if (width > maxWidth) width = maxWidth;

            int maxHeight = work.Bottom - _top;
            if (maxHeight < S(80)) maxHeight = S(80);

            Rectangle slot;
            if (_view != null)
            {
                Size frame = _view.MeasureFrame(width, maxHeight, _dpi, out slot);
                if (frame.Width > 0 && frame.Height > 0) ClientSize = frame;
            }
            else
            {
                // Prepare() builds the view before the first Relayout; keep a usable frame anyway.
                slot = Rectangle.Empty;
                ClientSize = new Size(width, S(LogicalMargin * 2 + LogicalHintHeight));
            }

            _inputSlot = slot;
            UpdateHint();
            LayoutInput();
            PlaceWindow();
        }

        private void LayoutInput()
        {
            Rectangle slot = _inputSlot;
            if (slot.Width <= 0 || slot.Height <= 0) return;

            int height = _input.PreferredHeight;
            if (height <= 0) height = slot.Height;
            if (height > slot.Height) height = slot.Height;

            _input.SetBounds(slot.X, slot.Y + (slot.Height - height) / 2, slot.Width, height);
        }

        private void UpdateHint()
        {
            if (_view == null) return;
            // The long sentence lives only here: the native edit clips its placeholder instead of
            // ellipsizing, so the key hints need this row once the input has real text.
            _view.SetHint(TrimmedText().Length == 0 ? HintEmpty : HintShort, HintRight);
        }

        /// <summary>Keeps the dragged top-left; otherwise centers horizontally at the anchored top edge.</summary>
        private void PlaceWindow()
        {
            if (!IsHandleCreated) return;
            Rectangle work = _workArea;
            if (work.Width <= 0 || work.Height <= 0) work = Screen.PrimaryScreen.WorkingArea;

            int width = ClientSize.Width;
            int height = ClientSize.Height;
            if (width <= 0 || height <= 0) return;

            int x = _hasManualLocation ? _manualLocation.X : work.Left + (work.Width - width) / 2;
            int y = _hasManualLocation ? _manualLocation.Y : _top;

            // Mid-drag a repaint must not fight the cursor; settle the clamp once the drag ends.
            if (!_dragging)
            {
                if (y + height > work.Bottom) y = work.Bottom - height;
                if (y < work.Top) y = work.Top;
                if (x + width > work.Right) x = work.Right - width;
                if (x < work.Left) x = work.Left;

                _top = y;
                if (_hasManualLocation) _manualLocation = new Point(x, y);
            }

            uint flags = PopupNative.SWP_NOACTIVATE;
            if (Visible) flags |= PopupNative.SWP_SHOWWINDOW;
            PopupNative.SetWindowPos(Handle, PopupNative.HWND_TOPMOST, x, y, width, height, flags);
        }

        private int S(int logical)
        {
            int value = (int)Math.Round(logical * _scale);
            return value < 1 ? 1 : value;
        }

        // ---------------------------------------------------------------- input / lookup

        private string TrimmedText()
        {
            return (_input.Text ?? "").Trim();
        }

        private void OnInputTextChanged(object sender, EventArgs e)
        {
            if (_suppressTextChange) return;
            InvalidateInput();
            if (!_input.Composing) ScheduleLookup();
        }

        private void OnComposingChanged(bool composing)
        {
            if (_suppressTextChange || _closing) return;
            // A half-composed query is never worth a lookup: drop the old result and the timer.
            if (composing) InvalidateInput();
            else if (!ScheduleLookup()) _debounce.Stop();
        }

        /// <summary>Stops the debounce, clears the card and tells the app the query is now stale.</summary>
        private void InvalidateInput()
        {
            _debounce.Stop();
            ClearCard();

            Action handler = InputInvalidated;
            if (handler != null) handler();
        }

        private void ClearCard()
        {
            bool wasVisible = _cardVisible;
            _cardVisible = false;
            if (_view != null)
            {
                _view.CardVisible = false;
                // Stop the spinner and drop its tree: the card is hidden, nothing may keep animating.
                _view.ClearVisual();
            }
            _card.Reset(0);
            StopStatusTimer();

            if (wasVisible) Relayout();
        }

        /// <summary>Schedules the 180ms auto-lookup, or fires immediately on an in-memory cache hit.</summary>
        private bool ScheduleLookup()
        {
            string text = TrimmedText();
            if (_closing || !Visible || _input.Composing || !TextRules.CanAutoLookup(text)) return false;
            _debounce.Stop();
            Func<string, bool> isCached = IsCachedQuery;
            if (isCached != null && isCached(text))
            {
                RaiseLookupRequested(text, false);
                return true;
            }
            _debounce.Start();
            return true;
        }

        private void OnDebounceTick(object sender, EventArgs e)
        {
            _debounce.Stop();
            if (_closing || !Visible || _input.Composing) return;

            string text = TrimmedText();
            if (text.Length == 0 || !TextRules.CanAutoLookup(text)) return;
            RaiseLookupRequested(text, false);
        }

        private void Submit(bool forceSentence)
        {
            if (_closing) return;
            _debounce.Stop();

            string text = TrimmedText();
            if (text.Length == 0) return;
            RaiseLookupRequested(text, forceSentence);
        }

        private void RaiseLookupRequested(string text, bool forceSentence)
        {
            Action<string, bool> handler = LookupRequested;
            if (handler != null) handler(text, forceSentence);
        }

        // ---------------------------------------------------------------- keyboard

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            switch (keyData)
            {
                case Keys.Enter:
                case Keys.Shift | Keys.Enter:
                    // Let TranslateMessage and IME process Enter first; non-composing Enter arrives at WM_CHAR('\r').
                    if (_input.Focused) return base.ProcessCmdKey(ref msg, keyData);
                    Submit((keyData & Keys.Shift) != 0);
                    return true;
                case Keys.Escape:
                    // Let TranslateMessage and IME process Esc first; non-composing Esc arrives at WM_CHAR(0x1B).
                    if (_input.Focused) return base.ProcessCmdKey(ref msg, keyData);
                    CloseExplicit();
                    return true;
                case Keys.Control | Keys.S:
                    if (_card.IsWord && _card.CurrentWord != null) RaiseSaveRequested();
                    return true;
                case Keys.Control | Keys.P:
                    if (_card.IsWord && _card.CurrentWord != null) RaiseAudioRequested();
                    return true;
                case Keys.Control | Keys.C:
                    // A real text selection keeps the native TextBox copy.
                    if (_input.SelectionLength > 0) return base.ProcessCmdKey(ref msg, keyData);
                    if (_cardVisible && _card.GetCopyText().Length > 0) CopyCardText();
                    return true;
                case Keys.Down:
                    if (_input.IsComposing() || !_cardVisible) return base.ProcessCmdKey(ref msg, keyData);
                    if (_card.IsWord && !_card.Expanded) SetExpanded(true);
                    else ScrollBy(S(40));
                    return true;
                case Keys.Up:
                    if (_input.IsComposing() || !_cardVisible) return base.ProcessCmdKey(ref msg, keyData);
                    if (ScrollBy(-S(40))) return true;
                    if (_card.IsWord && _card.Expanded) SetExpanded(false);
                    return true;
                default:
                    return base.ProcessCmdKey(ref msg, keyData);
            }
        }

        private void SetExpanded(bool expanded)
        {
            if (!_card.SetExpanded(expanded)) return;
            Relayout();
        }

        private bool ScrollBy(int delta)
        {
            if (!_cardVisible || _view == null) return false;
            return _view.ScrollBy(delta);
        }

        private void HandleWheel(int delta)
        {
            if (!_cardVisible || delta == 0) return;
            ScrollBy(delta > 0 ? -S(40) : S(40));
        }

        /// <summary>Card buttons must not steal the caret from the query box.</summary>
        private void RefocusInput()
        {
            if (!Visible || _closing || _input.Focused) return;
            int start = _input.SelectionStart;
            int length = _input.SelectionLength;
            _input.Focus();
            _input.SelectionStart = start;
            _input.SelectionLength = length;
        }

        // ---------------------------------------------------------------- clipboard / status

        private void CopyCardText()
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

        private void SetTransientStatus(string message)
        {
            _card.SetStatusMessage(message);
            if (_statusTimer == null)
            {
                _statusTimer = new Timer();
                _statusTimer.Interval = StatusMs;
                _statusTimer.Tick += OnStatusTimeout;
            }
            _statusTimer.Stop();
            _statusTimer.Start();
            RepaintCard();
        }

        private void OnStatusTimeout(object sender, EventArgs e)
        {
            _statusTimer.Stop();
            _card.SetStatusMessage("");
            RepaintCard();
        }

        /// <summary>Refreshes the card chrome (status line, saved star) without re-measuring.</summary>
        private void RepaintCard()
        {
            if (_view == null || !_cardVisible) return;
            // Chrome only: Refresh(-1, false) would clear the armed generation and abort the
            // pending first paint of the result being shown.
            _view.SyncChrome();
        }

        private void StopStatusTimer()
        {
            if (_statusTimer != null) _statusTimer.Stop();
            _card.SetStatusMessage("");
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

        // ---------------------------------------------------------------- drag

        private void BeginDrag()
        {
            if (!Visible || _closing || IsDisposed) return;

            PopupNative.POINT cursor;
            if (!PopupNative.GetCursorPos(out cursor)) return;
            _dragCursorOrigin = cursor;
            _dragWindowOrigin = new Point(Left, Top);
            _dragging = true;
            Capture = true;
        }

        /// <summary>Moves the window from physical cursor deltas; the query box keeps the keyboard.</summary>
        private void MoveDrag()
        {
            if (!_dragging || _closing || IsDisposed) return;

            PopupNative.POINT cursor;
            if (!PopupNative.GetCursorPos(out cursor)) return;
            int x = _dragWindowOrigin.X + (cursor.X - _dragCursorOrigin.X);
            int y = _dragWindowOrigin.Y + (cursor.Y - _dragCursorOrigin.Y);
            if (x == Left && y == Top) return;

            _hasManualLocation = true;
            _manualLocation = new Point(x, y);
            _top = y;
            PopupNative.SetWindowPos(Handle, PopupNative.HWND_TOPMOST, x, y, 0, 0,
                PopupNative.SWP_NOSIZE | PopupNative.SWP_NOACTIVATE);
        }

        /// <summary>
        /// Single exit from a drag. <paramref name="releaseCapture"/> stays false when the capture was
        /// already lost, so re-clearing it cannot recurse.
        /// </summary>
        private void EndDrag(bool releaseCapture = true)
        {
            bool wasDragging = _dragging;
            _dragging = false;
            if (releaseCapture && Capture) Capture = false;
            if (!wasDragging) return;

            var now = new Point(Left, Top);
            if (now != _dragWindowOrigin)
            {
                _hasManualLocation = true;
                _manualLocation = now;
                _top = now.Y;

                // The drag may have crossed a monitor edge; later relayouts clamp to that one.
                Rectangle bounds = Bounds;
                var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                Rectangle work = PopupNative.GetWorkArea(center);
                if (work.Width <= 0 || work.Height <= 0) work = Screen.FromPoint(center).WorkingArea;
                if (work.Width > 0 && work.Height > 0) _workArea = work;

                Action<Point> committed = LocationCommitted;
                if (committed != null) committed(now);
            }

            // Clicking or dragging the chrome must never leave the native query box unfocused.
            RefocusInput();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging) MoveDrag();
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

        // ---------------------------------------------------------------- dismiss

        /// <summary>Explicit close restores the window the launcher was opened from.</summary>
        private void CloseExplicit()
        {
            if (_closing) return;
            HideWithCancelled(true);
        }

        private void HideWithCancelled(bool restoreForeground)
        {
            _closing = true;
            _debounce.Stop();
            StopStatusTimer();
            EndDrag(true);
            Hide();
            // A hidden launcher must not leave the card's spinner clock running.
            if (_view != null) _view.ClearVisual();
            if (restoreForeground) RestoreSourceForeground(_sourceWindow);

            Action handler = Cancelled;
            if (handler != null) handler();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (!Visible || _closing || _probe) return;

            // The user clicked elsewhere: close quietly and let Windows keep the clicked window in front.
            HideWithCancelled(false);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                // Reusable form: cancel the close and hide through the normal path.
                e.Cancel = true;
                CloseExplicit();
                return;
            }
            base.OnFormClosing(e);
        }

        private void ResetState()
        {
            EndDrag(true);
            _debounce.Stop();
            StopStatusTimer();
            _input.ResetImeState();
            _cardVisible = false;
            if (_view != null)
            {
                _view.CardVisible = false;
                _view.ClearVisual();
            }
            _card.Reset(0);
            Cursor = Cursors.Default;
        }

        private static void RestoreSourceForeground(IntPtr window)
        {
            if (window == IntPtr.Zero || !IsWindow(window)) return;
            SetForegroundWindow(window);
        }

        // ---------------------------------------------------------------- DPI / dispose

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == PopupNative.WM_DPICHANGED)
            {
                // Base first: the ElementHost learns the new scale from the parent notification.
                base.WndProc(ref m);
                if (!_probe) ApplyDpi(m.WParam, m.LParam);
                m.Result = IntPtr.Zero;
                return;
            }

            if (m.Msg == WM_CANCELMODE && _dragging)
            {
                // Something else took the mouse (dialog, menu, another window's capture).
                EndDrag(true);
            }

            base.WndProc(ref m);
        }

        private void ApplyDpi(IntPtr wParam, IntPtr lParam)
        {
            int dpi = (int)(wParam.ToInt64() & 0xFFFF);
            if (dpi <= 0) dpi = PopupNative.GetDpiForWindowSafe(Handle);
            _dpi = dpi;
            _scale = Math.Max(0.5f, _dpi / 96f);

            Rectangle work = Rectangle.Empty;
            Rectangle suggested = Rectangle.Empty;
            if (lParam != IntPtr.Zero)
            {
                PopupNative.RECT rect =
                    (PopupNative.RECT)Marshal.PtrToStructure(lParam, typeof(PopupNative.RECT));
                suggested = new Rectangle(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
                work = PopupNative.GetWorkArea(new Point(
                    suggested.Left + suggested.Width / 2, suggested.Top + suggested.Height / 2));
            }
            if (work.Width <= 0 || work.Height <= 0)
            {
                Rectangle bounds = Bounds;
                work = PopupNative.GetWorkArea(new Point(
                    bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2));
            }
            if (work.Width <= 0 || work.Height <= 0) work = Screen.PrimaryScreen.WorkingArea;

            _workArea = work;
            if ((_dragging || _hasManualLocation) && suggested.Width > 0 && suggested.Height > 0)
            {
                // Keep the user's placement on the new monitor, clamped unless mid-drag.
                int x = suggested.Left;
                int y = suggested.Top;
                if (!_dragging)
                {
                    if (x + suggested.Width > work.Right) x = work.Right - suggested.Width;
                    if (x < work.Left) x = work.Left;
                    if (y + suggested.Height > work.Bottom) y = work.Bottom - suggested.Height;
                    if (y < work.Top) y = work.Top;
                }
                _hasManualLocation = true;
                _manualLocation = new Point(x, y);
                _top = y;
            }
            else if (_top < work.Top || _top > work.Bottom - S(80))
            {
                _top = work.Top + (int)(work.Height * 0.28);
            }

            BuildFonts();
            Relayout();

            if (_dragging)
            {
                // Re-sample the drag origin after the frame settles so mixed-DPI crossing does not jump.
                PopupNative.POINT cursor;
                if (PopupNative.GetCursorPos(out cursor)) _dragCursorOrigin = cursor;
                _dragWindowOrigin = new Point(Left, Top);
            }

            // The island may still be re-scaling itself; reflow once it has settled.
            if (IsHandleCreated && !IsDisposed)
            {
                BeginInvoke((Action)Reflow);
            }
        }

        private void Reflow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            Relayout();
            BuildFonts();
            LayoutInput();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                EndDrag(true);
                _debounce.Stop();
                _debounce.Tick -= OnDebounceTick;
                _debounce.Dispose();
                if (_statusTimer != null)
                {
                    _statusTimer.Stop();
                    _statusTimer.Tick -= OnStatusTimeout;
                    _statusTimer.Dispose();
                    _statusTimer = null;
                }
                if (_view != null)
                {
                    _view.ActionRequested -= OnViewAction;
                    _view.ResultRendered -= OnViewResultRendered;
                    _view.Dispose();
                    _view = null;
                }
                _card.Dispose();
                if (_inputFont != null)
                {
                    _inputFont.Dispose();
                    _inputFont = null;
                }
            }
            base.Dispose(disposing);
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("imm32.dll")]
        private static extern IntPtr ImmGetContext(IntPtr hWnd);

        [DllImport("imm32.dll")]
        private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hImc);

        [DllImport("imm32.dll", CharSet = CharSet.Unicode)]
        private static extern int ImmGetCompositionStringW(IntPtr hImc, int dwIndex, byte[] lpBuf, int dwBufLen);
    }
}