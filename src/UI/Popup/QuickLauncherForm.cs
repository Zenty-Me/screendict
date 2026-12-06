using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ScreenDict.Core;
namespace ScreenDict.UI.Popup
{
    /// <summary>
    /// Activating single-overlay launcher: an input header plus the shared lookup card below it.
    /// The window takes foreground so the user can type, then returns focus to the source window
    /// when it is dismissed. Results are drawn by <see cref="LookupCardRenderer"/> with
    /// <see cref="CardHost.QuickLauncher"/> chrome; this form only owns the window, placement and
    /// input routing.
    /// </summary>
    public sealed class QuickLauncherForm : Form
    {
        private const string InputPlaceholder = "输入单词或句子，Enter 查询 · Shift+Enter 整句";
        private const string HintEmpty = "输入单词或句子，Enter 查询 · Shift+Enter 整句";
        private const string HintShort = "继续输入，或按 Enter 直接查询";
        private const string HintRight = "Esc 取消";
        private const string UiFamily = "Microsoft YaHei UI";

        private const int LogicalWidth = 520;
        private const int LogicalMargin = 12;
        private const int LogicalInputHeight = 44;
        private const int LogicalInputInset = 12;
        private const int LogicalInputRadius = 10;
        private const int LogicalCloseSize = 30;
        private const int LogicalCloseGap = 8;
        private const int LogicalCardRadius = 12;
        private const int LogicalCardGap = 8;
        private const int LogicalBottomGap = 10;
        private const int LogicalHintGap = 6;
        private const int LogicalHintHeight = 20;

        private const int DebounceMs = 350;
        private const int StatusMs = 1800;

        /// <summary>
        /// Single-line borderless edit control that paints its own placeholder (the native cue
        /// banner hides while focused), forwards the wheel to the card, and reports IME
        /// composition so Enter never submits a half-composed query.
        /// </summary>
        private sealed class InputControl : TextBox
        {
            private const int WmPaint = 0x000F;
            private const int WmMouseWheel = 0x020A;
            private const int WmImeStartComposition = 0x010D;
            private const int WmImeEndComposition = 0x010E;

            public string Placeholder = "";
            public Color PlaceholderColor = Color.Gray;

            /// <summary>Wheel delta while the pointer is over the edit box; the card owns scrolling.</summary>
            public Action<int> WheelScrolled;

            /// <summary>Raised with true before composition starts and false after it ends.</summary>
            public Action<bool> ComposingChanged;

            public bool Composing { get; private set; }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WmImeStartComposition)
                {
                    // Set before the IME runs so the confirming Enter sees a live composition.
                    Composing = true;
                    if (ComposingChanged != null) ComposingChanged(true);
                    base.WndProc(ref m);
                    return;
                }

                if (m.Msg == WmImeEndComposition)
                {
                    base.WndProc(ref m);
                    Composing = false;
                    if (ComposingChanged != null) ComposingChanged(false);
                    return;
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

        private Timer _statusTimer;
        private IntPtr _sourceWindow = IntPtr.Zero;
        private bool _closing;
        private bool _probe;
        private bool _suppressTextChange;
        private bool _cardVisible;
        private bool _closeHover;
        private int _pendingGeneration = -1;
        private int _dpi = 96;
        private float _scale = 1f;
        private int _top;
        private Rectangle _workArea;

        private Font _inputFont;
        private Font _hintFont;
        private StringFormat _formatLeft;
        private StringFormat _formatRight;

        private Rectangle _headerRect;
        private Rectangle _closeRect;
        private Rectangle _hintRect;
        private Rectangle _cardRect;
        private Size _cardSize;
        private CardHit _hover = CardHit.None;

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
            Controls.Add(_input);

            _debounce.Interval = DebounceMs;
            _debounce.Tick += OnDebounceTick;

            _formatLeft = CreateFormat(StringAlignment.Near);
            _formatRight = CreateFormat(StringAlignment.Far);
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
        }

        /// <summary>Hides without raising <see cref="Cancelled"/> and without touching the foreground window.</summary>
        public void DismissSilently()
        {
            if (!Visible) return;
            _debounce.Stop();
            StopStatusTimer();
            _closing = true;
            Hide();
        }

        /// <summary>
        /// Re-measures the card for its current content and repaints. When
        /// <paramref name="finalResult"/> is true the next paint of a real result raises
        /// <see cref="FirstResultPainted"/> once for that generation.
        /// </summary>
        internal void RefreshCard(int generation, bool finalResult)
        {
            if (IsDisposed) return;
            _cardVisible = true;
            _pendingGeneration = finalResult ? generation : -1;
            Relayout();
            Invalidate();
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

        private static StringFormat CreateFormat(StringAlignment alignment)
        {
            var format = new StringFormat(StringFormat.GenericTypographic);
            format.FormatFlags |= StringFormatFlags.NoWrap;
            format.Trimming = StringTrimming.EllipsisCharacter;
            format.Alignment = alignment;
            format.LineAlignment = StringAlignment.Center;
            return format;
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

            ProbeMonitor(cursorPhysical);
            _dpi = PopupNative.GetDpiForWindowSafe(Handle);
            _scale = Math.Max(0.5f, _dpi / 96f);
            BuildFonts();

            _workArea = PopupNative.GetWorkArea(cursorPhysical);
            if (_workArea.Width <= 0 || _workArea.Height <= 0)
            {
                _workArea = Screen.FromPoint(cursorPhysical).WorkingArea;
            }

            _top = _workArea.Top + (int)(_workArea.Height * 0.28);
            Relayout();
            UpdateRegion();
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
            float inputSize = 15f * _scale;
            float hintSize = 10.5f * _scale;

            // Control.Font ignores an assignment whose font is equal to the current one, so
            // recreating the same size would leave the control on the old instance and the
            // dispose below would kill a font that is still being painted with.
            if (_inputFont != null && _hintFont != null &&
                _inputFont.Size == inputSize && _hintFont.Size == hintSize)
            {
                return;
            }

            var input = new Font(UiFamily, inputSize, FontStyle.Regular, GraphicsUnit.Pixel);
            var hint = new Font(UiFamily, hintSize, FontStyle.Regular, GraphicsUnit.Pixel);

            _input.Font = input;
            Font oldInput = _inputFont;
            Font oldHint = _hintFont;
            _inputFont = input;
            _hintFont = hint;
            if (oldInput != null) oldInput.Dispose();
            if (oldHint != null) oldHint.Dispose();
        }

        /// <summary>
        /// Sizes the window around the header, the hint footer or the card, keeping the top edge
        /// anchored. The card gets only the height that still fits on this monitor, so tall
        /// results scroll inside the card instead of pushing the window off screen.
        /// </summary>
        private void Relayout()
        {
            Rectangle work = _workArea;
            if (work.Width <= 0 || work.Height <= 0) work = Screen.PrimaryScreen.WorkingArea;

            int width = S(LogicalWidth);
            int maxWidth = work.Width - S(16);
            if (maxWidth < S(240)) maxWidth = S(240);
            if (width > maxWidth) width = maxWidth;

            int margin = S(LogicalMargin);
            int inputHeight = S(LogicalInputHeight);
            int close = S(LogicalCloseSize);
            int gap = S(LogicalCloseGap);

            int headerWidth = width - margin * 2 - close - gap;
            if (headerWidth < S(120)) headerWidth = S(120);
            _headerRect = new Rectangle(margin, margin, headerWidth, inputHeight);
            _closeRect = new Rectangle(width - margin - close, margin + (inputHeight - close) / 2, close, close);

            int bodyTop = margin + inputHeight + S(LogicalCardGap);
            int height;
            int inner = width - margin * 2;

            if (_cardVisible)
            {
                int maxHeight = work.Bottom - _top - bodyTop - S(LogicalBottomGap);
                if (maxHeight < S(80)) maxHeight = S(80);
                _cardSize = _card.Measure(_dpi, inner, maxHeight);
                _cardRect = new Rectangle((width - _cardSize.Width) / 2, bodyTop, _cardSize.Width, _cardSize.Height);
                _hintRect = Rectangle.Empty;
                height = _cardRect.Bottom + S(LogicalBottomGap);
            }
            else
            {
                _cardSize = Size.Empty;
                _cardRect = Rectangle.Empty;
                int hintTop = margin + inputHeight + S(LogicalHintGap);
                int inset = S(LogicalInputInset);
                _hintRect = new Rectangle(margin + inset, hintTop, width - (margin + inset) * 2,
                    S(LogicalHintHeight));
                height = _hintRect.Bottom + S(LogicalBottomGap);
            }

            ClientSize = new Size(width, height);
            LayoutInput();
            PlaceWindow();
        }

        private void LayoutInput()
        {
            int height = _input.PreferredHeight;
            if (height <= 0) height = _input.Height;
            if (height <= 0) height = S(24);

            int inset = S(LogicalInputInset);
            int x = _headerRect.X + inset;
            int width = _headerRect.Width - inset * 2;
            if (width < S(40)) width = S(40);
            _input.SetBounds(x, _headerRect.Y + (_headerRect.Height - height) / 2, width, height);
        }

        /// <summary>Horizontally centered, anchored at the same top edge, clamped inside the work area.</summary>
        private void PlaceWindow()
        {
            if (!IsHandleCreated) return;
            Rectangle work = _workArea;
            if (work.Width <= 0 || work.Height <= 0) work = Screen.PrimaryScreen.WorkingArea;

            int width = ClientSize.Width;
            int height = ClientSize.Height;
            if (width <= 0 || height <= 0) return;

            int x = work.Left + (work.Width - width) / 2;
            int y = _top;

            if (y + height > work.Bottom) y = work.Bottom - height;
            if (y < work.Top) y = work.Top;
            if (x + width > work.Right) x = work.Right - width;
            if (x < work.Left) x = work.Left;

            _top = y;

            uint flags = PopupNative.SWP_NOACTIVATE;
            if (Visible) flags |= PopupNative.SWP_SHOWWINDOW;
            PopupNative.SetWindowPos(Handle, PopupNative.HWND_TOPMOST, x, y, width, height, flags);
        }

        private int S(int logical)
        {
            int value = (int)Math.Round(logical * _scale);
            return value < 1 ? 1 : value;
        }

        private void UpdateRegion()
        {
            if (!IsHandleCreated || IsDisposed) return;
            if (Width <= 0 || Height <= 0) return;
            using (GraphicsPath path = PopupTheme.RoundedPath(new Rectangle(0, 0, Width, Height), S(LogicalCardRadius)))
            {
                Region old = Region;
                Region = new Region(path);
                if (old != null) old.Dispose();
            }
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateRegion();
        }

        // ---------------------------------------------------------------- paint

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PopupTheme.Prepare(g);
            g.Clear(PopupTheme.Background);

            PaintHeader(g);
            if (_cardVisible) PaintCard(g);
            else PaintHint(g);
            PaintCloseButton(g);

            RaisePendingPaint();
        }

        private void PaintHeader(Graphics g)
        {
            if (_headerRect.Width <= 0 || _headerRect.Height <= 0) return;
            PopupTheme.FillRoundRect(g, _headerRect, S(LogicalInputRadius), Color.White);
            using (GraphicsPath path = PopupTheme.RoundedPath(_headerRect, S(LogicalInputRadius)))
            using (var pen = new Pen(PopupTheme.Border))
            {
                g.DrawPath(pen, path);
            }
        }

        private void PaintCard(Graphics g)
        {
            if (_cardSize.Width <= 0 || _cardSize.Height <= 0) return;

            GraphicsState state = g.Save();
            g.SetClip(_cardRect, CombineMode.Intersect);
            g.TranslateTransform(_cardRect.X, _cardRect.Y);
            _card.Paint(g);
            g.Restore(state);
        }

        private void PaintHint(Graphics g)
        {
            if (_hintFont == null || _hintRect.Width <= 0) return;

            float half = _hintRect.Width / 2f;
            var left = new RectangleF(_hintRect.X, _hintRect.Y, half, _hintRect.Height);
            var right = new RectangleF(_hintRect.X + half, _hintRect.Y, half, _hintRect.Height);

            string text = TrimmedText().Length == 0 ? HintEmpty : HintShort;
            using (var brush = new SolidBrush(PopupTheme.Hint))
            {
                g.DrawString(PopupTheme.Ellipsize(g, text, _hintFont, half), _hintFont, brush, left, _formatLeft);
                g.DrawString(HintRight, _hintFont, brush, right, _formatRight);
            }
        }

        private void PaintCloseButton(Graphics g)
        {
            if (_closeRect.Width <= 0) return;

            PopupTheme.FillRoundRect(g, _closeRect, S(8),
                _closeHover ? PopupTheme.ButtonHover : PopupTheme.ButtonBackground);

            int size = S(15);
            float x = _closeRect.X + (_closeRect.Width - size) / 2f;
            float y = _closeRect.Y + (_closeRect.Height - size) / 2f;
            float inset = size * 0.3f;
            using (var pen = new Pen(PopupTheme.TextSecondary, PopupTheme.StrokeFor(size)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, x + inset, y + inset, x + size - inset, y + size - inset);
                g.DrawLine(pen, x + size - inset, y + inset, x + inset, y + size - inset);
            }
        }

        /// <summary>One first-paint report per generation, and never for loading or hidden cards.</summary>
        private void RaisePendingPaint()
        {
            if (_pendingGeneration < 0 || !_cardVisible || !Visible) return;
            if (_card.IsLoading) return;

            _pendingGeneration = -1;
            EventHandler<long> handler = FirstResultPainted;
            if (handler != null) handler(this, Stopwatch.GetTimestamp());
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
            _pendingGeneration = -1;
            _hover = CardHit.None;
            _card.Reset(0);
            StopStatusTimer();

            if (wasVisible) Relayout();
            Invalidate();
        }

        /// <summary>Schedules the 350ms auto-lookup; callers must not run it while composing.</summary>
        private bool ScheduleLookup()
        {
            string text = TrimmedText();
            if (_closing || !Visible || _input.Composing || !TextRules.CanAutoLookup(text)) return false;
            _debounce.Stop();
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
                    // A confirming Enter belongs to the IME, never to the lookup.
                    if (_input.Composing) return base.ProcessCmdKey(ref msg, keyData);
                    Submit(false);
                    return true;
                case Keys.Shift | Keys.Enter:
                    if (_input.Composing) return base.ProcessCmdKey(ref msg, keyData);
                    Submit(true);
                    return true;
                case Keys.Escape:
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
                    if (_input.Composing || !_cardVisible) return base.ProcessCmdKey(ref msg, keyData);
                    if (_card.IsWord && !_card.Expanded)
                    {
                        SetExpanded(true);
                        return true;
                    }
                    if (_card.CanScroll && _card.Scroll(S(40))) Invalidate();
                    return true;
                case Keys.Up:
                    if (_input.Composing || !_cardVisible) return base.ProcessCmdKey(ref msg, keyData);
                    if (_card.CanScroll && _card.Scroll(-S(40)))
                    {
                        Invalidate();
                        return true;
                    }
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
            Invalidate();
        }

        private void ScrollBy(int delta)
        {
            if (_card.Scroll(delta)) Invalidate();
        }

        private void HandleWheel(int delta)
        {
            if (!_cardVisible || delta == 0) return;
            ScrollBy(delta > 0 ? -S(40) : S(40));
        }

        // ---------------------------------------------------------------- mouse

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            if (_closeRect.Contains(e.Location))
            {
                CloseExplicit();
                return;
            }

            if (_cardVisible && _cardRect.Contains(e.Location))
            {
                HandleCardPress(ToCard(e.Location));
                RefocusInput();
                return;
            }

            RefocusInput();
        }

        private void HandleCardPress(Point cardPoint)
        {
            switch (_card.HitTest(cardPoint))
            {
                case CardHit.Close:
                    CloseExplicit();
                    return;
                case CardHit.Copy:
                    CopyCardText();
                    return;
                case CardHit.Retry:
                    _card.SetRetryDown(true);
                    Invalidate();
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

            if (_card.IsScrollbarHit(cardPoint))
            {
                Rectangle content = _card.ContentRect;
                ScrollBy(cardPoint.Y < content.Top + content.Height / 2 ? -content.Height : content.Height);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!_card.RetryDown) return;

            _card.SetRetryDown(false);
            bool inside = _cardVisible && _cardRect.Contains(e.Location) &&
                          _card.HitTest(ToCard(e.Location)) == CardHit.Retry;
            if (inside)
            {
                // One shot: a double click must not queue a second retry generation.
                _card.MarkRetrySubmitted();
                _card.SetHover(CardHit.None);
            }
            Invalidate();
            if (inside) RaiseRetryRequested();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            bool dirty = false;
            bool closeHover = _closeRect.Contains(e.Location);
            if (closeHover != _closeHover)
            {
                _closeHover = closeHover;
                dirty = true;
            }

            CardHit hit = CardHit.None;
            if (_cardVisible && _cardRect.Contains(e.Location))
            {
                Point cardPoint = ToCard(e.Location);
                hit = _card.HitTest(cardPoint);
                if (hit == CardHit.Copy && _card.GetCopyText().Length == 0) hit = CardHit.None;
                if (hit == CardHit.Header) hit = CardHit.None;
            }

            if (hit != _hover)
            {
                _hover = hit;
                dirty = _card.SetHover(hit) || dirty;
            }

            if (dirty)
            {
                Cursor = closeHover || IsActionable(hit) ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            bool dirty = _closeHover;
            _closeHover = false;
            _hover = CardHit.None;
            if (_card.SetHover(CardHit.None)) dirty = true;
            if (_card.SetRetryDown(false)) dirty = true;
            if (!dirty) return;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            HandleWheel(e.Delta);
        }

        private static bool IsActionable(CardHit hit)
        {
            return hit == CardHit.Close || hit == CardHit.Copy || hit == CardHit.Retry ||
                   hit == CardHit.Save || hit == CardHit.Audio || hit == CardHit.Expand;
        }

        private Point ToCard(Point point)
        {
            return new Point(point.X - _cardRect.X, point.Y - _cardRect.Y);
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
            Invalidate();
        }

        private void OnStatusTimeout(object sender, EventArgs e)
        {
            _statusTimer.Stop();
            _card.SetStatusMessage("");
            Invalidate();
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
            Hide();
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
            _debounce.Stop();
            StopStatusTimer();
            _cardVisible = false;
            _pendingGeneration = -1;
            _hover = CardHit.None;
            _closeHover = false;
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
                if (_probe) return;
                ApplyDpi(m.WParam, m.LParam);
                m.Result = IntPtr.Zero;
                return;
            }

            base.WndProc(ref m);
        }

        private void ApplyDpi(IntPtr wParam, IntPtr lParam)
        {
            int dpi = (int)(wParam.ToInt64() & 0xFFFF);
            if (dpi <= 0) dpi = PopupNative.GetDpiForWindowSafe(Handle);
            _dpi = dpi;
            _scale = Math.Max(0.5f, _dpi / 96f);
            BuildFonts();

            Rectangle work = Rectangle.Empty;
            if (lParam != IntPtr.Zero)
            {
                PopupNative.RECT suggested =
                    (PopupNative.RECT)Marshal.PtrToStructure(lParam, typeof(PopupNative.RECT));
                int cx = suggested.Left + (suggested.Right - suggested.Left) / 2;
                int cy = suggested.Top + (suggested.Bottom - suggested.Top) / 2;
                work = PopupNative.GetWorkArea(new Point(cx, cy));
            }
            if (work.Width <= 0 || work.Height <= 0)
            {
                Rectangle bounds = Bounds;
                work = PopupNative.GetWorkArea(new Point(
                    bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2));
            }
            if (work.Width <= 0 || work.Height <= 0) work = Screen.PrimaryScreen.WorkingArea;

            _workArea = work;
            if (_top < work.Top || _top > work.Bottom - S(80)) _top = work.Top + (int)(work.Height * 0.28);

            Relayout();
            UpdateRegion();
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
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
                _card.Dispose();
                if (_inputFont != null)
                {
                    _inputFont.Dispose();
                    _inputFont = null;
                }
                if (_hintFont != null)
                {
                    _hintFont.Dispose();
                    _hintFont = null;
                }
                if (_formatLeft != null)
                {
                    _formatLeft.Dispose();
                    _formatLeft = null;
                }
                if (_formatRight != null)
                {
                    _formatRight.Dispose();
                    _formatRight = null;
                }
            }
            base.Dispose(disposing);
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);
    }
}