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
        private const int WM_MOUSEWHEEL = 0x020A;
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

        private const int MONITOR_DEFAULTTONEAREST = 2;
        private const int MDT_EFFECTIVE_DPI = 0;

        private const int WH_KEYBOARD_LL = 13;
        private const int WH_MOUSE_LL = 14;
        private const int VK_SHIFT = 0x10;
        private const int VK_LSHIFT = 0xA0;
        private const int VK_RSHIFT = 0xA1;
        private const int VK_ESCAPE = 0x1B;

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        // Chinese UI copy kept escaped so the source stays ASCII regardless of the compiler code page.
        private const string HintText =
            "\u62D6\u52A8\u6846\u9009\u533A\u57DF \u00B7 \u6EDA\u8F6E\u7F29\u653E \u00B7 Esc \u53D6\u6D88";

        private const double MinZoom = 0.1;
        private const double MaxZoom = 8.0;
        private const double ZoomStepPerNotch = 1.15;
        private const int WheelDelta = 120;

        // Frame and pill palette: Apple blue accent, near-black translucent pill, white type.
        private readonly SolidBrush _dimBrush = new SolidBrush(Color.FromArgb(102, 0, 0, 0));
        private readonly SolidBrush _borderBrush = new SolidBrush(Color.FromArgb(255, 0, 122, 255));
        private readonly SolidBrush _borderOuterBrush = new SolidBrush(Color.FromArgb(112, 0, 0, 0));
        private readonly SolidBrush _borderInnerBrush = new SolidBrush(Color.FromArgb(84, 255, 255, 255));
        private readonly SolidBrush _pillBrush = new SolidBrush(Color.FromArgb(0xD9, 0x1D, 0x1D, 0x1F));
        private readonly SolidBrush _pillTextBrush = new SolidBrush(Color.White);
        private readonly Pen _pillHairlinePen = new Pen(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF), 1f);
        private readonly StringFormat _pillTextFormat;

        private Font _capsuleFont;
        private Font _hintFont;
        private int _pillDpi;
        private IntPtr _hintMonitor;
        private IntPtr _cachedMonitorHandle;
        private MonitorMetrics _cachedMonitor;
        private Rectangle _lastCapsuleBounds;
        private Rectangle _lastHintBounds;

        private readonly Timer _clickTimer;

        private Bitmap _frozenFrame;
        private Rectangle _virtualBounds;
        private bool _initialForceSentence;
        private Func<Point, Rectangle> _doubleClickWindowHitTest;

        private bool _active;
        private bool _dragging;
        // Drag endpoints live in frozen-frame pixels; the zoom transform maps them onto the screen.
        private Point _dragStart;
        private Point _dragCurrent;
        private double _zoom = 1.0;
        private double _zoomOffsetX;
        private double _zoomOffsetY;

        private Point _lastClickPoint;
        private long _lastClickTimestamp;
        private bool _swallowNextButtonUp;

        private IntPtr _keyboardHook;
        private LowLevelKeyboardProc _keyboardProc; // Held so the GC cannot collect the callback.
        private IntPtr _mouseHook;
        private LowLevelMouseProc _mouseProc;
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

            _pillTextFormat = new StringFormat(StringFormat.GenericTypographic);
            _pillTextFormat.Alignment = StringAlignment.Center;
            _pillTextFormat.LineAlignment = StringAlignment.Center;
            _pillTextFormat.FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip |
                                          StringFormatFlags.FitBlackBox;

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
            _zoom = 1.0;
            _zoomOffsetX = 0;
            _zoomOffsetY = 0;
            _lastClickTimestamp = 0;
            _swallowNextButtonUp = false;
            _escapeDown = false;
            _active = true;
            _cachedMonitorHandle = IntPtr.Zero;
            _lastCapsuleBounds = Rectangle.Empty;
            _lastHintBounds = Rectangle.Empty;
            _hintMonitor = MonitorFromCursor();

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

            if (_frozenFrame == null)
            {
                g.Clear(Color.Black);
                return;
            }

            Rectangle clip = e.ClipRectangle;
            // A zoomed-out frame leaves margins beside the image; paint them black like the empty overlay.
            if (_zoom != 1.0) g.FillRectangle(Brushes.Black, clip);
            BlitFrame(g, clip);
            g.FillRectangle(_dimBrush, clip);

            if (!_active) return;

            // Both the dimension pill and the hint use the DPI of the monitor under the cursor.
            MonitorMetrics monitor = CursorMonitor();
            EnsurePillFonts(monitor.Dpi);

            if (!_dragging)
            {
                DrawHintPill(g, monitor);
                return;
            }

            Rectangle local = LocalSelection();
            if (local.Width <= 0 || local.Height <= 0) return;

            // Re-blit only the invalidated part of the selected pixels so the inside keeps its original brightness.
            BlitFrame(g, Rectangle.Intersect(local, clip));

            DrawSelectionFrame(g, local, monitor.Dpi);
            DrawDimensionCapsule(g, local, monitor);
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

                case WM_MOUSEWHEEL:
                    // Fallback for a failed mouse hook; the hook normally swallows the wheel first.
                    if (_active) ApplyZoom(HighWord(m.WParam));
                    return;

                case WM_MOUSEMOVE:
                    if (_active)
                    {
                        if (_dragging) UpdateDrag();
                        else UpdateHintMonitor();
                    }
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
                if (_capsuleFont != null) _capsuleFont.Dispose();
                if (_hintFont != null) _hintFont.Dispose();
                _pillTextFormat.Dispose();
                _pillHairlinePen.Dispose();
                _pillTextBrush.Dispose();
                _pillBrush.Dispose();
                _borderInnerBrush.Dispose();
                _borderOuterBrush.Dispose();
                _borderBrush.Dispose();
                _dimBrush.Dispose();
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
            // Endpoints live in frozen-frame pixels, so zooming mid-drag keeps the anchor valid.
            _dragStart = ToFramePoint(ToClientPoint(point));
            _dragCurrent = _dragStart;
            _dragging = true;
            Capture = true;
            if (!_lastHintBounds.IsEmpty)
            {
                Rectangle hint = _lastHintBounds;
                _lastHintBounds = Rectangle.Empty;
                Invalidate(hint);
            }
            else
            {
                Invalidate();
            }
        }

        private void UpdateDrag()
        {
            Point point;
            if (!GetCursorPosition(out point)) return;
            Point framePoint = ToFramePoint(ToClientPoint(point));
            if (framePoint == _dragCurrent) return;

            Rectangle prevLocal = LocalSelection();
            _dragCurrent = framePoint;
            Rectangle nextLocal = LocalSelection();

            Rectangle dirty = SelectionVisualBounds(prevLocal);
            dirty = Rectangle.Union(dirty, SelectionVisualBounds(nextLocal));
            if (!_lastCapsuleBounds.IsEmpty) dirty = Rectangle.Union(dirty, _lastCapsuleBounds);
            dirty = Rectangle.Intersect(dirty, ClientRectangle);
            if (dirty.Width > 0 && dirty.Height > 0) Invalidate(dirty);
        }

        private static Rectangle SelectionVisualBounds(Rectangle local)
        {
            // Covers the selection border plus any adjacent dimension capsule above or below.
            int pad = 24;
            int capW = Math.Max(local.Width + pad * 2, 320);
            return new Rectangle(local.X - pad, local.Y - 64, capW, local.Height + 128);
        }

        private void EndDrag()
        {
            Point point;
            if (!GetCursorPosition(out point)) return;

            _dragCurrent = ToFramePoint(ToClientPoint(point));
            _dragging = false;
            Capture = false;

            long timestamp = Stopwatch.GetTimestamp();
            Rectangle frameRect = NormalizeFrameSelection();
            if (frameRect.Width >= 4 && frameRect.Height >= 4)
            {
                // Frame pixels map back to the same physical rect at any zoom level.
                Rectangle physical = ToPhysical(frameRect);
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
                // While zoomed the cursor sits over a magnified frame pixel, not over the window below it.
                Point framePoint = ToFramePoint(ToClientPoint(point));
                Point onScreen = new Point(framePoint.X + _virtualBounds.X, framePoint.Y + _virtualBounds.Y);
                try
                {
                    windowRect = hitTest(onScreen);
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

        private Rectangle NormalizeFrameSelection()
        {
            return Rectangle.FromLTRB(
                Math.Min(_dragStart.X, _dragCurrent.X),
                Math.Min(_dragStart.Y, _dragCurrent.Y),
                Math.Max(_dragStart.X, _dragCurrent.X),
                Math.Max(_dragStart.Y, _dragCurrent.Y));
        }

        private Rectangle LocalSelection()
        {
            Rectangle frameRect = NormalizeFrameSelection();
            if (frameRect.Width <= 0 || frameRect.Height <= 0) return Rectangle.Empty;

            // Corners are mapped one by one, so the zoomed outline matches the zoomed pixels exactly.
            Point topLeft = ToClient(new Point(frameRect.Left, frameRect.Top));
            Point bottomRight = ToClient(new Point(frameRect.Right, frameRect.Bottom));
            Rectangle local = Rectangle.FromLTRB(topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
            return Rectangle.Intersect(local, ClientRectangle);
        }

        private Rectangle ToPhysical(Rectangle local)
        {
            return new Rectangle(local.X + _virtualBounds.X, local.Y + _virtualBounds.Y,
                local.Width, local.Height);
        }

        private void ApplyZoom(int delta)
        {
            if (delta == 0) return;

            // Delta is a multiple of 120 for a mouse notch and smaller for precision touchpads.
            double target = _zoom * Math.Pow(ZoomStepPerNotch, (double)delta / WheelDelta);
            target = Math.Max(MinZoom, Math.Min(MaxZoom, target));
            if (Math.Abs(target - _zoom) < 0.0001) return;

            Point cursor;
            if (!GetCursorPosition(out cursor)) return;
            Point anchor = ToFramePoint(ToClientPoint(cursor));

            // Keep the frame pixel under the cursor pinned to the same screen pixel.
            _zoom = target;
            _zoomOffsetX = cursor.X - _virtualBounds.X - anchor.X * target;
            _zoomOffsetY = cursor.Y - _virtualBounds.Y - anchor.Y * target;
            Invalidate();
        }

        private void BlitFrame(Graphics g, Rectangle clip)
        {
            Rectangle area = Rectangle.Intersect(clip, ClientRectangle);
            if (area.Width <= 0 || area.Height <= 0) return;

            Bitmap frame = _frozenFrame;
            if (frame == null) return;

            Rectangle whole = new Rectangle(0, 0, frame.Width, frame.Height);

            if (_zoom == 1.0 && _zoomOffsetX == 0 && _zoomOffsetY == 0)
            {
                // 1:1 physical pixels; DrawImageUnscaled would rescale on 168 DPI monitors.
                Rectangle unit = Rectangle.Intersect(area, whole);
                if (unit.Width <= 0 || unit.Height <= 0) return;
                g.DrawImage(frame, unit, unit.X, unit.Y, unit.Width, unit.Height, GraphicsUnit.Pixel);
                return;
            }

            RectangleF source = new RectangleF(
                (float)((area.X - _zoomOffsetX) / _zoom),
                (float)((area.Y - _zoomOffsetY) / _zoom),
                (float)(area.Width / _zoom),
                (float)(area.Height / _zoom));

            if (((RectangleF)whole).Contains(source))
            {
                g.DrawImage(frame, area, source, GraphicsUnit.Pixel);
                return;
            }

            // Zoomed past the frame edge: clip in source space, or GDI+ stretches the partial rect.
            Rectangle inside = Rectangle.Intersect(whole, Rectangle.Round(source));
            if (inside.Width <= 0 || inside.Height <= 0) return;
            g.DrawImage(frame,
                new Rectangle(
                    (int)Math.Floor(inside.X * _zoom + _zoomOffsetX),
                    (int)Math.Floor(inside.Y * _zoom + _zoomOffsetY),
                    (int)Math.Ceiling(inside.Width * _zoom),
                    (int)Math.Ceiling(inside.Height * _zoom)),
                inside.X, inside.Y, inside.Width, inside.Height, GraphicsUnit.Pixel);
        }

        private Point ToClientPoint(Point screenPoint)
        {
            // Cursor queries are screen-space; the zoom transform works in client pixels.
            return new Point(screenPoint.X - _virtualBounds.X, screenPoint.Y - _virtualBounds.Y);
        }

        private Point ToClient(Point framePoint)
        {
            return new Point(
                (int)Math.Round(framePoint.X * _zoom + _zoomOffsetX),
                (int)Math.Round(framePoint.Y * _zoom + _zoomOffsetY));
        }

        private Point ToFramePoint(Point clientPoint)
        {
            return new Point(
                (int)Math.Round((clientPoint.X - _zoomOffsetX) / _zoom),
                (int)Math.Round((clientPoint.Y - _zoomOffsetY) / _zoom));
        }

        private static int HighWord(IntPtr value)
        {
            // Wheel delta is a signed 16-bit value in the high word: one notch is normally 120.
            return (short)((value.ToInt64() >> 16) & 0xFFFF);
        }

        private bool IsShiftDown()
        {
            return (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
        }

        private void DrawSelectionFrame(Graphics g, Rectangle local, int dpi)
        {
            double scale = dpi / 96.0;
            // The hairlines stay one physical pixel at every DPI; only the accent band thickens.
            int hair = 1;
            int band = Math.Max(2, (int)Math.Round(2.0 * scale, MidpointRounding.AwayFromZero));

            SmoothingMode smoothing = g.SmoothingMode;
            PixelOffsetMode offset = g.PixelOffsetMode;
            g.SmoothingMode = SmoothingMode.None;
            g.PixelOffsetMode = PixelOffsetMode.None;

            // Dark outer hairline and light inner hairline bracket the accent band so the frame
            // separates from both bright and dark surroundings without losing any selected pixel.
            FillRing(g, _borderOuterBrush, Rectangle.Inflate(local, band + hair, band + hair), hair);
            FillRing(g, _borderBrush, Rectangle.Inflate(local, band, band), band);

            if (local.Width > hair * 2 && local.Height > hair * 2)
                FillRing(g, _borderInnerBrush, local, hair);

            g.SmoothingMode = smoothing;
            g.PixelOffsetMode = offset;
        }

        private static void FillRing(Graphics g, Brush brush, Rectangle outer, int thickness)
        {
            if (outer.Width <= 0 || outer.Height <= 0 || thickness <= 0) return;

            int band = Math.Min(thickness, Math.Min(outer.Width, outer.Height) / 2);
            if (band <= 0)
            {
                g.FillRectangle(brush, outer);
                return;
            }

            g.FillRectangle(brush, outer.X, outer.Y, outer.Width, band);
            g.FillRectangle(brush, outer.X, outer.Bottom - band, outer.Width, band);
            g.FillRectangle(brush, outer.X, outer.Y + band, band, outer.Height - band * 2);
            g.FillRectangle(brush, outer.Right - band, outer.Y + band, band, outer.Height - band * 2);
        }

        private void DrawDimensionCapsule(Graphics g, Rectangle local, MonitorMetrics monitor)
        {
            int dpi = monitor.Dpi;
            // The pill reports the captured pixels, which zoom does not change.
            Rectangle frameRect = Rectangle.Intersect(NormalizeFrameSelection(),
                new Rectangle(0, 0, _frozenFrame.Width, _frozenFrame.Height));
            if (frameRect.Width <= 0 || frameRect.Height <= 0) frameRect = local;
            string text = frameRect.Width.ToString() + " \u00D7 " + frameRect.Height.ToString();
            if (_initialForceSentence || IsShiftDown()) text += "  \u00B7  \u53E5\u8BD1";

            Size size = MeasurePill(g, text, _capsuleFont, dpi);
            Rectangle limits = ToLocal(monitor.Bounds);
            limits = Rectangle.Intersect(limits, ClientRectangle);
            if (limits.Width <= 0 || limits.Height <= 0) limits = ClientRectangle;

            int gap = Px(8, dpi);
            int margin = Px(6, dpi);
            int x = local.X;
            int y = local.Y - size.Height - gap;
            if (y < limits.Top + margin) y = local.Bottom + gap;

            Rectangle pillRect = ClampPill(new Rectangle(x, y, size.Width, size.Height), limits, margin);
            _lastCapsuleBounds = Rectangle.Inflate(pillRect, 3, 3);
            DrawPill(g, pillRect, text, _capsuleFont);
        }

        private void DrawHintPill(Graphics g, MonitorMetrics monitor)
        {
            int dpi = monitor.Dpi;
            string text = HintText;

            Size size = MeasurePill(g, text, _hintFont, dpi);
            Rectangle limits = ToLocal(monitor.WorkArea);
            limits = Rectangle.Intersect(limits, ClientRectangle);
            if (limits.Width <= 0 || limits.Height <= 0) limits = ClientRectangle;

            int margin = Px(6, dpi);
            int x = limits.Left + (limits.Width - size.Width) / 2;
            int y = limits.Top + Px(24, dpi);

            Rectangle pillRect = ClampPill(new Rectangle(x, y, size.Width, size.Height), limits, margin);
            _lastHintBounds = Rectangle.Inflate(pillRect, 3, 3);
            DrawPill(g, pillRect, text, _hintFont);
        }

        private Size MeasurePill(Graphics g, string text, Font font, int dpi)
        {
            SizeF measured = g.MeasureString(text, font, PointF.Empty, _pillTextFormat);
            int padX = Px(10, dpi);
            int padY = Px(4, dpi);
            return new Size((int)Math.Ceiling(measured.Width) + padX * 2,
                (int)Math.Ceiling(measured.Height) + padY * 2);
        }

        private void DrawPill(Graphics g, Rectangle bounds, string text, Font font)
        {
            int radius = Math.Max(1, bounds.Height / 2);
            _pillHairlinePen.Width = 1f;

            SmoothingMode smoothing = g.SmoothingMode;
            PixelOffsetMode offset = g.PixelOffsetMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            using (GraphicsPath path = CreateRoundedRect(bounds, radius))
            {
                g.FillPath(_pillBrush, path);
                g.DrawPath(_pillHairlinePen, path);
            }
            g.SmoothingMode = smoothing;
            g.PixelOffsetMode = offset;

            g.DrawString(text, font, _pillTextBrush, bounds, _pillTextFormat);
        }

        private static Rectangle ClampPill(Rectangle pill, Rectangle limits, int margin)
        {
            int minX = limits.Left + margin;
            int maxX = limits.Right - margin - pill.Width;
            int minY = limits.Top + margin;
            int maxY = limits.Bottom - margin - pill.Height;

            pill.X = maxX < minX ? minX : Math.Max(minX, Math.Min(pill.X, maxX));
            pill.Y = maxY < minY ? minY : Math.Max(minY, Math.Min(pill.Y, maxY));
            return pill;
        }

        private void EnsurePillFonts(int dpi)
        {
            if (_capsuleFont != null && _pillDpi == dpi) return;

            // Pixel units keep the raster exactly at physical size on mixed-DPI desktops.
            int capsulePx = Math.Max(9, (int)Math.Ceiling(12.5 * dpi / 96.0));
            int hintPx = Math.Max(9, (int)Math.Ceiling(13.5 * dpi / 96.0));

            Font capsule = new Font("Segoe UI", capsulePx, FontStyle.Regular, GraphicsUnit.Pixel);
            Font hint = new Font("Microsoft YaHei UI", hintPx, FontStyle.Regular, GraphicsUnit.Pixel);

            if (_capsuleFont != null) _capsuleFont.Dispose();
            if (_hintFont != null) _hintFont.Dispose();
            _capsuleFont = capsule;
            _hintFont = hint;
            _pillDpi = dpi;
        }

        private Rectangle ToLocal(Rectangle physical)
        {
            return new Rectangle(physical.X - _virtualBounds.X, physical.Y - _virtualBounds.Y,
                physical.Width, physical.Height);
        }

        private static int Px(int dip, int dpi)
        {
            return (int)Math.Round(dip * dpi / 96.0, MidpointRounding.AwayFromZero);
        }

        private MonitorMetrics CursorMonitor()
        {
            Point point;
            if (!GetCursorPosition(out point)) return FallbackMonitor();
            return QueryMonitor(point);
        }

        private MonitorMetrics FallbackMonitor()
        {
            return new MonitorMetrics { Bounds = _virtualBounds, WorkArea = _virtualBounds, Dpi = 96 };
        }

        private MonitorMetrics QueryMonitor(Point physical)
        {
            try
            {
                POINT point;
                point.X = physical.X;
                point.Y = physical.Y;
                IntPtr monitor = MonitorFromPoint(point, MONITOR_DEFAULTTONEAREST);
                if (monitor == IntPtr.Zero) return FallbackMonitor();
                if (monitor == _cachedMonitorHandle && _cachedMonitor.Handle == monitor) return _cachedMonitor;

                MonitorMetrics metrics = FallbackMonitor();
                metrics.Handle = monitor;
                MONITORINFO info = new MONITORINFO();
                info.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
                if (GetMonitorInfo(monitor, ref info))
                {
                    metrics.Bounds = Rectangle.FromLTRB(info.rcMonitor.Left, info.rcMonitor.Top,
                        info.rcMonitor.Right, info.rcMonitor.Bottom);
                    metrics.WorkArea = Rectangle.FromLTRB(info.rcWork.Left, info.rcWork.Top,
                        info.rcWork.Right, info.rcWork.Bottom);
                }

                // Shcore keeps the 96 DPI fallback on systems older than Windows 8.1.
                uint dpiX;
                uint dpiY;
                if (GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out dpiX, out dpiY) == 0 &&
                    dpiX >= 48 && dpiX <= 960)
                {
                    metrics.Dpi = (int)dpiX;
                }

                _cachedMonitorHandle = monitor;
                _cachedMonitor = metrics;
                return metrics;
            }
            catch (Exception)
            {
                // Any missing monitor API must never break the overlay; keep the fallback metrics.
                return FallbackMonitor();
            }
        }

        private void UpdateHintMonitor()
        {
            IntPtr monitor = MonitorFromCursor();
            if (monitor == _hintMonitor) return;
            _hintMonitor = monitor;
            Invalidate();
        }

        private static IntPtr MonitorFromCursor()
        {
            Point point;
            if (!GetCursorPosition(out point)) return IntPtr.Zero;

            POINT native;
            native.X = point.X;
            native.Y = point.Y;
            return MonitorFromPoint(native, MONITOR_DEFAULTTONEAREST);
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

            // The overlay never takes focus, so the wheel can go to the window below unless the mouse is hooked.
            if (_mouseProc == null) _mouseProc = OnLowLevelMouse;
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(null), 0);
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

            IntPtr mouse = _mouseHook;
            _mouseHook = IntPtr.Zero;
            if (mouse == IntPtr.Zero) return;

            try
            {
                UnhookWindowsHookEx(mouse);
            }
            catch
            {
                // Unhooking is best effort on shutdown.
            }
        }

        private IntPtr OnLowLevelMouse(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _active && wParam.ToInt32() == WM_MOUSEWHEEL)
            {
                MSLLHOOKSTRUCT info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                int delta = (short)((info.mouseData >> 16) & 0xFFFF);
                if (delta != 0)
                {
                    PostToUiThread(delegate { ApplyZoom(delta); });
                    return (IntPtr)1; // Swallow the wheel so the window below does not scroll.
                }
            }

            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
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
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public int dwFlags;
        }

        private struct MonitorMetrics
        {
            public IntPtr Handle;
            public Rectangle Bounds;
            public Rectangle WorkArea;
            public int Dpi;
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

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public int mouseData;
            public int flags;
            public int time;
            public UIntPtr dwExtraInfo;
        }

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
        private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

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
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc callback, IntPtr hMod,
            uint threadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string moduleName);

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, int flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
    }
}