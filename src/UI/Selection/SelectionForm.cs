using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ScreenDict.UI.Selection
{
    /// <summary>Physical-pixel result of one confirmed selection.</summary>
    public sealed class SelectionCompletedEventArgs : EventArgs
    {
        public SelectionCompletedEventArgs(Rectangle physicalRect, bool forceSentence, bool isDoubleClick, long confirmTimestamp)
        {
            PhysicalRect = physicalRect;
            ForceSentence = forceSentence;
            IsDoubleClick = isDoubleClick;
            ConfirmTimestamp = confirmTimestamp;
        }

        /// <summary>Physical pixels, normalized and clipped to the virtual desktop; Width and Height are positive.</summary>
        public Rectangle PhysicalRect { get; private set; }

        /// <summary>True when sentence mode was requested by the caller or Shift was held at confirm time.</summary>
        public bool ForceSentence { get; private set; }

        /// <summary>True when the selection came from a double click on a window.</summary>
        public bool IsDoubleClick { get; private set; }

        /// <summary>Stopwatch.GetTimestamp() captured the instant the user released the mouse.</summary>
        public long ConfirmTimestamp { get; private set; }
    }

    /// <summary>
    /// Borderless, never-activated overlay that covers the whole virtual desktop and shows a frozen
    /// physical-pixel frame. One frozen bitmap is drawn 1:1, so mixed-DPI and negative-origin layouts
    /// need no coordinate translation at all.
    /// </summary>
    public sealed class SelectionForm : Form
    {
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const int WM_DPICHANGED = 0x02E0;
        private const int WM_CAPTURECHANGED = 0x0215;
        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_LBUTTONDBLCLK = 0x0203;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;

        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;

        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        private const int WH_KEYBOARD_LL = 13;
        private const int VK_SHIFT = 0x10;
        private const int VK_LSHIFT = 0xA0;
        private const int VK_RSHIFT = 0xA1;
        private const int VK_ESCAPE = 0x1B;

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        private readonly Pen _borderPen = new Pen(Color.FromArgb(0x3B, 0x82, 0xF6), 2f);
        private readonly SolidBrush _dimBrush = new SolidBrush(Color.FromArgb(102, 0, 0, 0));
        private readonly SolidBrush _capsuleBrush = new SolidBrush(Color.FromArgb(220, 17, 24, 39));
        private readonly SolidBrush _capsuleTextBrush = new SolidBrush(Color.White);

        private readonly Font _capsuleFont;
        private readonly Timer _clickTimer;

        private Bitmap _frozenFrame;
        private Rectangle _virtualBounds;
        private bool _initialForceSentence;
        private Func<Point, Rectangle> _doubleClickWindowHitTest;

        private bool _active;
        private bool _dragging;
        private Point _dragStart;
        private Point _dragCurrent;

        private Point _lastClickPoint;
        private long _lastClickTimestamp;
        private bool _swallowNextButtonUp;

        private IntPtr _keyboardHook;
        private LowLevelKeyboardProc _keyboardProc; // Held so the GC cannot collect the callback.
        private bool _escapeDown;

        public SelectionForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = true;
            Cursor = Cursors.Cross;
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

            _capsuleFont = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
            _clickTimer = new Timer();
            _clickTimer.Tick += OnClickTimerTick;
        }

        /// <summary>Raised once per confirmed selection, after the overlay has been hidden.</summary>
        public event EventHandler<SelectionCompletedEventArgs> SelectionCompleted;

        /// <summary>Raised when the session ends without a selection (Esc, right click, tiny click).</summary>
        public event EventHandler SelectionCancelled;

        /// <summary>True from BeginSelection until the session ends by completion, cancel, or dispose.</summary>
        public bool IsSelecting
        {
            get { return _active; }
        }

        /// <summary>
        /// Shows the overlay on top of the frozen frame. The frame is borrowed, never disposed here.
        /// </summary>
        /// <param name="frozenFrame">Physical-pixel grab of the whole virtual desktop.</param>
        /// <param name="virtualBounds">Physical bounds of that grab; X/Y may be negative.</param>
        /// <param name="initialForceSentence">Starts the session in sentence mode.</param>
        /// <param name="doubleClickWindowHitTest">Maps a physical point to a window rect for double-click selection.</param>
        public void BeginSelection(Bitmap frozenFrame, Rectangle virtualBounds, bool initialForceSentence = false,
            Func<Point, Rectangle> doubleClickWindowHitTest = null)
        {
            if (frozenFrame == null) throw new ArgumentNullException("frozenFrame");
            if (virtualBounds.Width <= 0 || virtualBounds.Height <= 0)
                throw new ArgumentException("virtualBounds must have a positive width and height.", "virtualBounds");

            if (_active) CancelSelection();

            _frozenFrame = frozenFrame;
            _virtualBounds = virtualBounds;
            _initialForceSentence = initialForceSentence;
            _doubleClickWindowHitTest = doubleClickWindowHitTest;
            _dragging = false;
            _dragStart = Point.Empty;
            _dragCurrent = Point.Empty;
            _lastClickTimestamp = 0;
            _swallowNextButtonUp = false;
            _escapeDown = false;
            _active = true;

            Bounds = virtualBounds;
            Show();
            SetWindowPos(Handle, HWND_TOPMOST, virtualBounds.X, virtualBounds.Y, virtualBounds.Width,
                virtualBounds.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);

            InstallKeyboardHook();
            Invalidate();
        }

        /// <summary>Hides the overlay and raises SelectionCancelled. No-op when no session is active.</summary>
        public void CancelSelection()
        {
            if (!_active) return;
            EndSession();

            EventHandler handler = SelectionCancelled;
            if (handler != null) handler(this, EventArgs.Empty);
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
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                // Keep the overlay out of screen recordings and screenshots when the OS allows it.
                SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
            }
            catch
            {
                // Missing API or a refused affinity must never break selection.
            }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UninstallKeyboardHook();
            base.OnHandleDestroyed(e);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // OnPaint paints every pixel of the frozen frame; a background erase would only flicker.
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.SmoothingMode = SmoothingMode.None;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            Bitmap frame = _frozenFrame;
            if (frame == null)
            {
                g.Clear(Color.Black);
                return;
            }

            Rectangle client = ClientRectangle;
            int width = Math.Min(frame.Width, client.Width);
            int height = Math.Min(frame.Height, client.Height);
            if (width > 0 && height > 0)
            {
                // 1:1 physical pixels; DrawImageUnscaled would rescale on 168 DPI monitors.
                g.DrawImage(frame, new Rectangle(0, 0, width, height), 0, 0, width, height, GraphicsUnit.Pixel);
            }

            g.FillRectangle(_dimBrush, client);

            if (!_dragging) return;

            Rectangle local = LocalSelection();
            if (local.Width <= 0 || local.Height <= 0) return;

            // Re-blit the selected pixels so the inside keeps its original brightness.
            Rectangle visible = Rectangle.Intersect(local, new Rectangle(0, 0, width, height));
            if (visible.Width > 0 && visible.Height > 0)
            {
                g.DrawImage(frame, visible, visible.X, visible.Y, visible.Width, visible.Height, GraphicsUnit.Pixel);
            }

            g.DrawRectangle(_borderPen, local.X - 1, local.Y - 1, local.Width + 1, local.Height + 1);
            DrawSizeCapsule(g, local);
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_MOUSEACTIVATE:
                    m.Result = (IntPtr)MA_NOACTIVATE;
                    return;

                case WM_DPICHANGED:
                    // Never let WinForms rescale the overlay away from the virtual-desktop bounds.
                    return;

                case WM_CAPTURECHANGED:
                    if (_active && _dragging && m.LParam != Handle) CancelSelection();
                    break;

                case WM_LBUTTONDOWN:
                    if (_active && !_dragging) BeginDrag();
                    return;

                case WM_LBUTTONDBLCLK:
                    // The window class has CS_DBLCLKS, so a fast second press arrives as this message
                    // instead of WM_LBUTTONDOWN and WM_LBUTTONUP then follows without a matching down.
                    if (_active) HandleNativeDoubleClick();
                    return;

                case WM_MOUSEMOVE:
                    if (_active && _dragging) UpdateDrag();
                    return;

                case WM_LBUTTONUP:
                    if (_swallowNextButtonUp)
                    {
                        _swallowNextButtonUp = false;
                        return;
                    }
                    if (_active && _dragging) EndDrag();
                    return;

                case WM_RBUTTONDOWN:
                case WM_RBUTTONUP:
                    if (_active) CancelSelection();
                    return;
            }

            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            UninstallKeyboardHook();
            _active = false;
            _dragging = false;

            if (disposing)
            {
                _clickTimer.Stop();
                _clickTimer.Tick -= OnClickTimerTick;
                _clickTimer.Dispose();
                _capsuleFont.Dispose();
                _dimBrush.Dispose();
                _capsuleBrush.Dispose();
                _capsuleTextBrush.Dispose();
                _borderPen.Dispose();
            }

            _frozenFrame = null;
            _doubleClickWindowHitTest = null;
            base.Dispose(disposing);
        }

        private void BeginDrag()
        {
            Point point;
            if (!GetCursorPosition(out point)) return;

            _clickTimer.Stop();
            _dragStart = point;
            _dragCurrent = point;
            _dragging = true;
            Capture = true;
            Invalidate();
        }

        private void UpdateDrag()
        {
            Point point;
            if (!GetCursorPosition(out point)) return;
            if (point == _dragCurrent) return;

            _dragCurrent = point;
            Invalidate();
        }

        private void EndDrag()
        {
            Point point;
            if (!GetCursorPosition(out point)) return;

            _dragCurrent = point;
            _dragging = false;
            Capture = false;

            long timestamp = Stopwatch.GetTimestamp();
            Rectangle physical = NormalizePhysical();
            if (physical.Width >= 4 && physical.Height >= 4)
            {
                Rectangle clipped = Rectangle.Intersect(physical, _virtualBounds);
                if (clipped.Width <= 0 || clipped.Height <= 0)
                {
                    CancelSelection();
                    return;
                }

                Complete(clipped, false, timestamp);
                return;
            }

            // Sub-4px drags are clicks: the second one inside the system double-click window selects a window.
            HandleClick(point, timestamp);
        }

        private void HandleClick(Point point, long timestamp)
        {
            bool isDoubleClick = _lastClickTimestamp != 0 &&
                                 ElapsedMilliseconds(_lastClickTimestamp, timestamp) <= SystemInformation.DoubleClickTime &&
                                 WithinDoubleClickBox(point, _lastClickPoint);

            if (isDoubleClick)
            {
                _lastClickTimestamp = 0;
                _clickTimer.Stop();

                Rectangle clipped = IntersectWindowAt(point);
                if (clipped.Width > 0 && clipped.Height > 0) Complete(clipped, true, timestamp);
                else CancelSelection();
                return;
            }

            // First click: wait out the system double-click time before treating it as a plain cancel.
            _lastClickPoint = point;
            _lastClickTimestamp = timestamp;
            _clickTimer.Stop();
            _clickTimer.Interval = Math.Max(1, SystemInformation.DoubleClickTime);
            _clickTimer.Start();
        }

        private void HandleNativeDoubleClick()
        {
            Point point;
            if (!GetCursorPosition(out point)) return;

            _clickTimer.Stop();
            _lastClickTimestamp = 0;
            _swallowNextButtonUp = true;
            _dragging = false;
            Capture = false;

            long timestamp = Stopwatch.GetTimestamp();
            Rectangle clipped = IntersectWindowAt(point);
            if (clipped.Width > 0 && clipped.Height > 0) Complete(clipped, true, timestamp);
            else CancelSelection();
        }

        private Rectangle IntersectWindowAt(Point point)
        {
            Rectangle windowRect = Rectangle.Empty;
            Func<Point, Rectangle> hitTest = _doubleClickWindowHitTest;
            if (hitTest != null)
            {
                try
                {
                    windowRect = hitTest(point);
                }
                catch
                {
                    windowRect = Rectangle.Empty;
                }
            }

            return Rectangle.Intersect(windowRect, _virtualBounds);
        }

        private void OnClickTimerTick(object sender, EventArgs e)
        {
            _clickTimer.Stop();
            _lastClickTimestamp = 0;
            if (_active && !_dragging) CancelSelection();
        }

        private void Complete(Rectangle physicalRect, bool isDoubleClick, long timestamp)
        {
            if (!_active) return;

            bool forceSentence = _initialForceSentence || IsShiftDown();
            EndSession();

            EventHandler<SelectionCompletedEventArgs> handler = SelectionCompleted;
            if (handler != null)
            {
                handler(this, new SelectionCompletedEventArgs(physicalRect, forceSentence, isDoubleClick, timestamp));
            }
        }

        private void EndSession()
        {
            if (!_active) return;

            _active = false;
            _dragging = false;
            Capture = false;
            _clickTimer.Stop();
            _lastClickTimestamp = 0;
            _swallowNextButtonUp = false;

            UninstallKeyboardHook();

            // The frozen frame belongs to the caller; drop the reference without disposing it.
            _frozenFrame = null;
            _doubleClickWindowHitTest = null;

            Hide();
        }

        private Rectangle NormalizePhysical()
        {
            return Rectangle.FromLTRB(
                Math.Min(_dragStart.X, _dragCurrent.X),
                Math.Min(_dragStart.Y, _dragCurrent.Y),
                Math.Max(_dragStart.X, _dragCurrent.X),
                Math.Max(_dragStart.Y, _dragCurrent.Y));
        }

        private Rectangle LocalSelection()
        {
            Rectangle physical = NormalizePhysical();
            Rectangle local = new Rectangle(
                physical.X - _virtualBounds.X,
                physical.Y - _virtualBounds.Y,
                physical.Width,
                physical.Height);
            return Rectangle.Intersect(local, ClientRectangle);
        }

        private bool IsShiftDown()
        {
            return (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
        }

        private void DrawSizeCapsule(Graphics g, Rectangle local)
        {
            string text = local.Width.ToString() + " \u00D7 " + local.Height.ToString();
            if (_initialForceSentence || IsShiftDown()) text += "  [\u53E5\u8BD1]";

            SizeF measured = g.MeasureString(text, _capsuleFont);
            const int padX = 8;
            const int padY = 3;
            int capsuleWidth = (int)Math.Ceiling(measured.Width) + padX * 2;
            int capsuleHeight = (int)Math.Ceiling(measured.Height) + padY * 2;

            int x = local.X;
            int y = local.Y - capsuleHeight - 6;
            if (y < 0) y = local.Y + 6;
            if (x + capsuleWidth > ClientSize.Width) x = ClientSize.Width - capsuleWidth;
            if (x < 0) x = 0;
            if (y + capsuleHeight > ClientSize.Height) y = ClientSize.Height - capsuleHeight;
            if (y < 0) y = 0;

            Rectangle capsule = new Rectangle(x, y, capsuleWidth, capsuleHeight);
            SmoothingMode previous = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = CreateRoundedRect(capsule, 4))
            {
                g.FillPath(_capsuleBrush, path);
            }
            g.SmoothingMode = previous;

            g.DrawString(text, _capsuleFont, _capsuleTextBrush, capsule.X + padX, capsule.Y + padY);
        }

        private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
        {
            int diameter = radius * 2;
            GraphicsPath path = new GraphicsPath();
            path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static bool WithinDoubleClickBox(Point a, Point b)
        {
            Size box = SystemInformation.DoubleClickSize;
            return Math.Abs(a.X - b.X) * 2 <= box.Width && Math.Abs(a.Y - b.Y) * 2 <= box.Height;
        }

        private static double ElapsedMilliseconds(long startTimestamp, long endTimestamp)
        {
            return (endTimestamp - startTimestamp) * 1000.0 / Stopwatch.Frequency;
        }

        private static bool GetCursorPosition(out Point point)
        {
            POINT native;
            if (GetCursorPos(out native))
            {
                point = new Point(native.X, native.Y);
                return true;
            }

            point = Point.Empty;
            return false;
        }

        private void InstallKeyboardHook()
        {
            if (_keyboardHook != IntPtr.Zero) return;
            if (_keyboardProc == null) _keyboardProc = OnLowLevelKeyboard;

            // The delegate field keeps the callback alive for as long as the hook is installed.
            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, GetModuleHandle(null), 0);
        }

        private void UninstallKeyboardHook()
        {
            _escapeDown = false;
            IntPtr hook = _keyboardHook;
            _keyboardHook = IntPtr.Zero;
            if (hook == IntPtr.Zero) return;

            try
            {
                UnhookWindowsHookEx(hook);
            }
            catch
            {
                // Unhooking is best effort on shutdown.
            }
        }

        private IntPtr OnLowLevelKeyboard(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                KBDLLHOOKSTRUCT info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                int message = wParam.ToInt32();
                bool down = message == WM_KEYDOWN || message == WM_SYSKEYDOWN;
                bool up = message == WM_KEYUP || message == WM_SYSKEYUP;

                if (info.vkCode == VK_ESCAPE)
                {
                    if (down)
                    {
                        bool firstPress = !_escapeDown;
                        _escapeDown = true;
                        if (firstPress) PostToUiThread(CancelSelection);
                        return (IntPtr)1; // Swallow Esc so it never leaks to the background app.
                    }

                    if (up && _escapeDown)
                    {
                        _escapeDown = false;
                        return (IntPtr)1;
                    }
                }
                else if (info.vkCode == VK_SHIFT || info.vkCode == VK_LSHIFT || info.vkCode == VK_RSHIFT)
                {
                    if (down || up) PostToUiThread(Invalidate);
                }
            }

            return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        private void PostToUiThread(Action action)
        {
            if (!IsHandleCreated) return;

            try
            {
                BeginInvoke(action);
            }
            catch (InvalidOperationException)
            {
                // Handle went away between the check and the post; ObjectDisposedException derives from this.
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public int vkCode;
            public int scanCode;
            public int flags;
            public int time;
            public UIntPtr dwExtraInfo;
        }

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy,
            uint flags);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc callback, IntPtr hMod,
            uint threadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string moduleName);

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    }
}