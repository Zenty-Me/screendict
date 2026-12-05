using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ScreenDict.UI.Popup
{
    /// <summary>
    /// Lightweight activating launcher overlay: one input row plus a thin hint footer.
    /// Unlike PopupForm it takes foreground so the user can type, then restores the source
    /// window and hands the typed text back to the app.
    /// </summary>
    public sealed class QuickLauncherForm : Form
    {
        private const string InputPlaceholder = "输入单词或句子，Enter 查询 · Shift+Enter 整句 · Esc 取消";
        private const string UiFamily = "Microsoft YaHei UI";
        private const string FooterLeft = "ScreenDict";
        private const string FooterRight = "Esc 取消";

        private const int LogicalWidth = 520;
        private const int LogicalMargin = 12;
        private const int LogicalInputHeight = 44;
        private const int LogicalInputInset = 12;
        private const int LogicalFooterGap = 8;
        private const int LogicalFooterHeight = 24;
        private const int LogicalCardRadius = 12;
        private const int LogicalInputRadius = 10;
        private const int LogicalFooterPad = LogicalMargin + LogicalInputInset;

        /// <summary>
        /// Single-line borderless edit control that paints its own placeholder. The native
        /// cue banner is not used because the hint must stay visible while the box is focused.
        /// </summary>
        private sealed class InputControl : TextBox
        {
            private const int WmPaint = 0x000F;

            public string Placeholder = "";
            public Color PlaceholderColor = Color.Gray;

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (m.Msg != WmPaint || Text.Length != 0 || Placeholder.Length == 0) return;

                using (Graphics g = Graphics.FromHwnd(Handle))
                using (var brush = new SolidBrush(PlaceholderColor))
                using (var format = new StringFormat(StringFormat.GenericTypographic))
                {
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    format.FormatFlags |= StringFormatFlags.NoWrap;
                    format.Trimming = StringTrimming.EllipsisCharacter;
                    format.LineAlignment = StringAlignment.Center;
                    var bounds = new RectangleF(1f, 0f, Math.Max(0, ClientSize.Width - 2), ClientSize.Height);
                    g.DrawString(Placeholder, Font, brush, bounds, format);
                }
            }
        }

        private readonly InputControl _input;

        private IntPtr _sourceWindow = IntPtr.Zero;
        private bool _closing;
        private bool _probe;
        private int _dpi = 96;
        private float _scale = 1f;

        private Font _inputFont;
        private Font _hintFont;
        private StringFormat _formatLeft;
        private StringFormat _formatRight;

        private Rectangle _inputBoxRect;
        private Rectangle _footerRect;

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
            Controls.Add(_input);

            _formatLeft = CreateFormat(StringAlignment.Near);
            _formatRight = CreateFormat(StringAlignment.Far);
        }

        /// <summary>(trimmedText, forceSentence, boundsBeforeHidePhysical, sourceWindow)</summary>
        public event Action<string, bool, Rectangle, IntPtr> Submitted;

        public event Action Cancelled;

        /// <summary>
        /// Shows the launcher near <paramref name="cursorPhysical"/>. Calling it while already
        /// visible keeps the original source window and just re-focuses the input.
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
            _input.Text = "";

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
            _closing = true;
            Hide();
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

            Rectangle work = PopupNative.GetWorkArea(cursorPhysical);
            if (work.Width <= 0 || work.Height <= 0) work = Screen.FromPoint(cursorPhysical).WorkingArea;

            LayoutCard(work);
            UpdateRegion();
            PlaceWindow(work);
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
            var input = new Font(UiFamily, 15f * _scale, FontStyle.Regular, GraphicsUnit.Pixel);
            var hint = new Font(UiFamily, 10.5f * _scale, FontStyle.Regular, GraphicsUnit.Pixel);

            _input.Font = input;
            Font oldInput = _inputFont;
            Font oldHint = _hintFont;
            _inputFont = input;
            _hintFont = hint;
            if (oldInput != null) oldInput.Dispose();
            if (oldHint != null) oldHint.Dispose();
        }

        private void LayoutCard(Rectangle work)
        {
            int width = S(LogicalWidth);
            int maxWidth = work.Width - S(16);
            if (maxWidth < S(220)) maxWidth = S(220);
            if (width > maxWidth) width = maxWidth;

            int margin = S(LogicalMargin);
            int inputWidth = width - margin * 2;
            if (inputWidth < S(80)) inputWidth = S(80);

            _inputBoxRect = new Rectangle(margin, margin, inputWidth, S(LogicalInputHeight));
            _footerRect = new Rectangle(0, _inputBoxRect.Bottom + S(LogicalFooterGap), width,
                S(LogicalFooterHeight));

            ClientSize = new Size(width, _footerRect.Bottom);
            LayoutInput();
        }

        private void LayoutInput()
        {
            int height = _input.PreferredHeight;
            if (height <= 0) height = _input.Height;
            if (height <= 0) height = S(24);
            int x = _inputBoxRect.X + S(LogicalInputInset);
            int width = _inputBoxRect.Width - S(LogicalInputInset) * 2;
            if (width < S(40)) width = S(40);
            _input.SetBounds(x, _inputBoxRect.Y + (_inputBoxRect.Height - height) / 2, width, height);
        }

        /// <summary>Horizontally centered, 28% down the work area, clamped inside it.</summary>
        private void PlaceWindow(Rectangle work)
        {
            if (!IsHandleCreated) return;
            if (work.Width <= 0 || work.Height <= 0) work = Screen.PrimaryScreen.WorkingArea;

            int width = ClientSize.Width;
            int height = ClientSize.Height;
            if (width <= 0 || height <= 0) return;

            int x = work.Left + (work.Width - width) / 2;
            int y = work.Top + (int)(work.Height * 0.28);

            if (x + width > work.Right) x = work.Right - width;
            if (x < work.Left) x = work.Left;
            if (y + height > work.Bottom) y = work.Bottom - height;
            if (y < work.Top) y = work.Top;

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

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            PopupTheme.Prepare(g);
            g.Clear(PopupTheme.Background);

            if (_footerRect.Height > 0)
            {
                using (var brush = new SolidBrush(PopupTheme.FooterBackground))
                {
                    g.FillRectangle(brush, _footerRect);
                }
                using (var pen = new Pen(PopupTheme.Divider))
                {
                    g.DrawLine(pen, _footerRect.Left, _footerRect.Top, _footerRect.Right, _footerRect.Top);
                }
            }

            if (_inputBoxRect.Width > 0 && _inputBoxRect.Height > 0)
            {
                PopupTheme.FillRoundRect(g, _inputBoxRect, S(LogicalInputRadius), Color.White);
                using (GraphicsPath path = PopupTheme.RoundedPath(_inputBoxRect, S(LogicalInputRadius)))
                using (var pen = new Pen(PopupTheme.Border))
                {
                    g.DrawPath(pen, path);
                }
            }

            PaintFooter(g);

            using (GraphicsPath path = PopupTheme.RoundedPath(
                new Rectangle(0, 0, Width - 1, Height - 1), S(LogicalCardRadius)))
            using (var pen = new Pen(PopupTheme.Border))
            {
                g.DrawPath(pen, path);
            }
        }

        private void PaintFooter(Graphics g)
        {
            if (_hintFont == null || _footerRect.Height <= 0) return;

            int pad = S(LogicalFooterPad);
            float half = Math.Max(0, _footerRect.Width - pad * 2) / 2f;
            var left = new RectangleF(pad, _footerRect.Top, half, _footerRect.Height);
            var right = new RectangleF(pad + half, _footerRect.Top, half, _footerRect.Height);

            using (var brush = new SolidBrush(PopupTheme.Hint))
            {
                g.DrawString(FooterLeft, _hintFont, brush, left, _formatLeft);
                g.DrawString(FooterRight, _hintFont, brush, right, _formatRight);
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Enter)
            {
                Submit(false);
                return true;
            }
            if (keyData == (Keys.Shift | Keys.Enter))
            {
                Submit(true);
                return true;
            }
            if (keyData == Keys.Escape)
            {
                Cancel();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void Submit(bool forceSentence)
        {
            if (_closing) return;

            string text = (_input.Text ?? "").Trim();
            if (text.Length == 0) return;

            Rectangle bounds = Bounds;
            IntPtr source = _sourceWindow;
            _closing = true;
            Hide();
            RestoreSourceForeground(source);

            Action<string, bool, Rectangle, IntPtr> handler = Submitted;
            if (handler != null) handler(text, forceSentence, bounds, source);
        }

        private void Cancel()
        {
            if (_closing) return;

            _closing = true;
            Hide();
            RestoreSourceForeground(_sourceWindow);

            Action handler = Cancelled;
            if (handler != null) handler();
        }

        private static void RestoreSourceForeground(IntPtr window)
        {
            if (window == IntPtr.Zero || !IsWindow(window)) return;
            SetForegroundWindow(window);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (!Visible || _closing || _probe) return;

            // The user clicked elsewhere: close quietly and let Windows pick the next window.
            _closing = true;
            Hide();

            Action handler = Cancelled;
            if (handler != null) handler();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                // Reusable form: hide instead of disposing.
                e.Cancel = true;
                _closing = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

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

            LayoutCard(work);
            UpdateRegion();
            PlaceWindow(work);
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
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