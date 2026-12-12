using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ScreenDict.Core;

namespace ScreenDict.UI.Popup
{
    internal enum InPlaceToolbarMode
    {
        Loading,
        Translated,
        Error
    }

    /// <summary>Action codes the toolbar raises and the overlay maps to its commands.</summary>
    internal static class InPlaceToolbarAction
    {
        internal const int Original = 0;
        internal const int Translated = 1;
        internal const int Copy = 2;
        internal const int Close = 3;
        internal const int Retry = 4;
    }

    /// <summary>Complete toolbar state pushed by the form on every relayout.</summary>
    internal struct InPlaceToolbarState
    {
        internal InPlaceToolbarMode Mode;
        internal bool ShowTranslated;
        internal bool CanRetry;
        internal bool RetrySubmitted;
        internal bool HasCopyText;
        internal string Label;
        internal string Status;
        internal Color Border;
    }

    /// <summary>
    /// Toolbar surface the overlay drives. Only primitive state crosses this boundary so the
    /// form's fields, constructor and signatures never reference WPF types.
    /// </summary>
    internal interface IInPlaceToolbar : IDisposable
    {
        double MeasureWidthDip();

        void Render(InPlaceToolbarState state);

        void StopAnimations();

        event Action<int> ActionRequested;

        event Action DragRequested;
    }

    /// <summary>
    /// Non-modal overlay that redraws the captured crop at the same physical screen position and
    /// replaces every translated text block in place, with a compact toolbar attached to the image.
    /// </summary>
    public sealed class InPlaceTranslationForm : Form
    {
        private const string TextFamily = "Microsoft YaHei UI";

        private const int ToolbarHeightLogical = 34;
        private const int ToolbarGapLogical = 6;
        private const int ToolbarCornerLogical = 9;
        private const int StatusIntervalMs = 1800;
        private const int EscSwallowTimeoutMs = 2500;
        private const int MaxPaintedGenerations = 64;

        private const double MinZoom = 0.2;
        private const double MaxZoom = 5.0;
        private const double ZoomStepPerNotch = 1.15;
        private const int WheelDelta = 120;
        private const int MinZoomedWidth = 40;
        private const int MinZoomedHeight = 24;
        private const int MaxZoomedWidth = 7680;
        private const int MaxZoomedHeight = 4320;

        // P1-3: size search bounds for DrawBlock.
        private const float MinFontSize = 6f;
        private const float SizeSearchPrecision = 0.5f;
        private const int SizeSearchSteps = 10;

        private const int WsExNoActivate = 0x08000000;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExTopMost = 0x00000008;

        private enum Mode
        {
            Loading,
            Translated,
            Error
        }

        private enum Placement
        {
            Above,
            Below,
            Inside
        }

        private Mode _mode;
        private Placement _placement;
        private int _generation;

        // Cached adaptive border: sampled on layout changes, never inside OnPaint.
        private Color _toolbarBorderColor = PopupTheme.Border;
        private ToolbarLuminance _envLuminance;
        private bool _hasEnvLuminance;

        private Bitmap _crop;
        private Bitmap _translatedLayer;
        private Rectangle _screenRect;
        private OcrTextRegion[] _blocks;
        private string[] _translations;
        private IntPtr _sourceWindow;

        private bool _showTranslated;
        private ErrorCode _error;
        private bool _canRetry;
        private bool _retrySubmitted;

        private string _status;
        private int _statusGeneration;

        private float _scale = 1f;
        private int _toolbarH;
        private int _toolbarW;
        private int _toolbarGap;
        private Point _imageOffset;
        private Point _toolbarOffset;
        private int _baseW;
        private int _baseH;
        private double _zoom = 1.0;
        private int _imageW;
        private int _imageH;

        // Toolbar strip in client physical pixels; the WPF host covers exactly this rect.
        private System.Windows.Forms.Control _toolbarHost;
        private IInPlaceToolbar _toolbar;

        private bool _dragging;
        private PopupNative.POINT _dragOrigin;
        private Point _dragWindowOrigin;

        private readonly HashSet<int> _consumedKeys = new HashSet<int>();
        private readonly HashSet<int> _paintedGenerations = new HashSet<int>();
        private int? _pendingPaintGeneration;

        private IntPtr _kbHook;
        private PopupNative.LowLevelProc _kbProc;
        private IntPtr _mouseHook;
        private PopupNative.LowLevelProc _mouseProc;

        private bool _swallowingEsc;
        private Timer _escTimer;

        private Timer _statusTimer;

        private bool _probe;

        public InPlaceTranslationForm()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = PopupTheme.Background;
            ForeColor = PopupTheme.TextPrimary;
            Text = "ScreenDict 原位翻译";
        }

        /// <summary>Raised when the user closes the overlay (Esc or the close button).</summary>
        public event EventHandler Dismissed;

        /// <summary>Raised when the user asks for another lookup of the current crop.</summary>
        public event EventHandler RetryRequested;

        /// <summary>
        /// Raised once per generation with a <see cref="Stopwatch"/> timestamp when the first
        /// translated (or failure) frame has been painted.
        /// </summary>
        public event EventHandler<long> FirstResultPainted;

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WsExNoActivate | WsExToolWindow | WsExTopMost;
                return cp;
            }
        }

        /// <summary>Takes ownership of <paramref name="ownedCrop"/> and shows the loading state.</summary>
        public void ShowCapture(int generation, Bitmap ownedCrop, Rectangle screenRect, IntPtr sourceWindow, OcrTextRegion[] blocks)
        {
            ShowCapture(generation, ownedCrop, screenRect, sourceWindow, blocks, default(ToolbarLuminance));
        }

        /// <summary>
        /// Takes ownership of <paramref name="ownedCrop"/> and shows the loading state, using the
        /// screen luminance sampled around the capture for the toolbar border.
        /// </summary>
        public void ShowCapture(int generation, Bitmap ownedCrop, Rectangle screenRect, IntPtr sourceWindow, OcrTextRegion[] blocks, ToolbarLuminance luminance)
        {
            DisposeCrop();
            DisposeLayer();

            _crop = ownedCrop;
            try
            {
                _mode = Mode.Loading;
                _generation = generation;
                _screenRect = screenRect;
                _blocks = blocks ?? new OcrTextRegion[0];
                _translations = new string[0];
                _showTranslated = false;
                _error = ErrorCode.None;
                _canRetry = false;
                _retrySubmitted = false;
                _pendingPaintGeneration = null;
                _status = "";
                _statusGeneration = 0;
                StopStatusTimer();

                _envLuminance = luminance;
                _hasEnvLuminance = true;

                _baseW = Math.Max(1, screenRect.Width);
                _baseH = Math.Max(1, screenRect.Height);
                _zoom = 1.0;
                _imageW = _baseW;
                _imageH = _baseH;

                EnsureHandle();
                // Never compare against our own handle: the overlay borrows the hook from the
                // window that was in front when the capture started.
                _sourceWindow = sourceWindow == Handle ? IntPtr.Zero : sourceWindow;

                _scale = Math.Max(0.5f, PopupNative.GetDpiForWindowSafe(Handle) / 96f);

                Relayout(true, true);
                // A new capture must not inherit a stale Esc swallow from the previous overlay.
                // Clear the swallow state only: the hook is shared and stays up for this overlay.
                if (_swallowingEsc && !IsDown(PopupNative.VK_ESCAPE)) ClearEscSwallow();
                InstallKeyboardHook();
                InstallMouseHook();
                Invalidate();
            }
            catch
            {
                if (ReferenceEquals(_crop, ownedCrop))
                {
                    _crop = null;
                    if (ownedCrop != null) ownedCrop.Dispose();
                }
                throw;
            }
        }

        /// <summary>Returns to the loading state for a new attempt on the same crop.</summary>
        public void BeginRetry(int generation)
        {
            _generation = generation;
            _mode = Mode.Loading;
            _showTranslated = false;
            _canRetry = false;
            _retrySubmitted = false;
            _error = ErrorCode.None;
            _translations = new string[0];
            _pendingPaintGeneration = null;
            _status = "";
            StopStatusTimer();
            DisposeLayer();

            if (IsHandleCreated && Visible) Relayout(false, false);
        }

        /// <summary>Shows the translated layer for <paramref name="generation"/>.</summary>
        public void ShowTranslation(int generation, string[] translations, string source)
        {
            if (generation != _generation) return;

            _translations = translations ?? new string[0];
            BuildTranslatedLayer();
            _mode = Mode.Translated;
            _showTranslated = true;
            _error = ErrorCode.None;
            _canRetry = false;
            _retrySubmitted = false;
            _pendingPaintGeneration = generation;
            _status = "";
            StopStatusTimer();

            if (IsHandleCreated && Visible) Relayout(false, false);
            Invalidate();
        }

        /// <summary>Shows the failure state, keeping the original crop visible.</summary>
        public void ShowFailure(int generation, ErrorCode error, bool canRetry)
        {
            if (generation != _generation) return;

            DisposeLayer();
            _mode = Mode.Error;
            _error = error;
            _canRetry = canRetry;
            _retrySubmitted = false;
            _showTranslated = false;
            _pendingPaintGeneration = generation;
            _status = "";
            StopStatusTimer();

            if (IsHandleCreated && Visible) Relayout(false, false);
            Invalidate();
        }

        /// <summary>Hides the overlay without notifying the host.</summary>
        public void Dismiss()
        {
            HideInternal(false);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(PopupTheme.Background);

            if (_crop != null && _imageW > 0 && _imageH > 0)
            {
                bool scaled = _imageW != _crop.Width || _imageH != _crop.Height;
                g.InterpolationMode = scaled ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = scaled ? PixelOffsetMode.HighQuality : PixelOffsetMode.None;
                Rectangle imageRect = new Rectangle(_imageOffset.X, _imageOffset.Y, _imageW, _imageH);
                g.DrawImage(_crop, imageRect);
                if (_mode == Mode.Translated && _showTranslated && _translatedLayer != null)
                {
                    g.DrawImage(_translatedLayer, imageRect);
                }
            }

            FireFirstResultPainted();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UninstallKeyboardHook();
            UninstallMouseHook();
            base.OnHandleDestroyed(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                CloseUserInitiated();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == PopupNative.WM_DPICHANGED)
            {
                // Swallow the suggested rectangle: this window is positioned in physical pixels.
                if (_probe) return;
                HandleDpiChanged(m.WParam, m.LParam);
                return;
            }

            if (m.Msg == PopupNative.WM_ERASEBKGND)
            {
                m.Result = (IntPtr)1;
                return;
            }

            if (m.Msg == PopupNative.WM_MOUSEWHEEL && Visible && !_dragging && _mouseHook == IntPtr.Zero)
            {
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                PopupNative.POINT cursor;
                if (delta != 0 && PopupNative.GetCursorPos(out cursor))
                {
                    ApplyZoom(delta, new Point(cursor.X, cursor.Y));
                    return;
                }
            }

            base.WndProc(ref m);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (!Visible) return;

            // Toolbar controls live in the WPF host; the form only owns image-area drags.
            BeginDrag();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging) MoveDrag();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left) EndDrag(false);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (_dragging && !Capture) EndDrag(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                EndEscSwallow();
                // EndEscSwallow keeps a visible overlay's hook, so dispose always drops it.
                UninstallKeyboardHook();
                UninstallMouseHook();
                if (_escTimer != null)
                {
                    _escTimer.Tick -= OnEscSwallowTimeout;
                    _escTimer.Dispose();
                    _escTimer = null;
                }
                StopStatusTimer();
                if (_statusTimer != null)
                {
                    _statusTimer.Tick -= OnStatusTick;
                    _statusTimer.Dispose();
                    _statusTimer = null;
                }
                DisposeCrop();
                DisposeLayer();
                if (_toolbar != null)
                {
                    _toolbar.Dispose();
                    _toolbar = null;
                }
                if (_toolbarHost != null)
                {
                    Controls.Remove(_toolbarHost);
                    _toolbarHost.Dispose();
                    _toolbarHost = null;
                }
            }
            base.Dispose(disposing);
        }

        // ----- layout -----

        private void Relayout(bool show, bool choosePlacement)
        {
            LayoutToolbar();
            if (IsHandleCreated)
            {
                if (choosePlacement) _placement = ChoosePlacement(WorkAreaForImage());
                PlaceWindow(show);
            }
            UpdateToolbarBorderColor();
            PositionToolbar();
            Invalidate();
        }

        /// <summary>Recomputes the cached border colour for the current placement and crop.</summary>
        private void UpdateToolbarBorderColor()
        {
            _toolbarBorderColor = ToolbarSampling.BorderColor(ResolveToolbarLuminance());
        }

        private double? ResolveToolbarLuminance()
        {
            if (_crop == null || _crop.Width <= 0 || _crop.Height <= 0) return null;

            if (_placement == Placement.Inside)
            {
                // The toolbar covers part of the crop, so measure what it will sit on.
                Rectangle local = Rectangle.Intersect(
                    new Rectangle(_toolbarOffset.X - _imageOffset.X, _toolbarOffset.Y - _imageOffset.Y, _toolbarW, _toolbarH),
                    new Rectangle(0, 0, _crop.Width, _crop.Height));
                return ToolbarSampling.Sample(_crop, local);
            }

            bool above = _placement == Placement.Above;
            if (_hasEnvLuminance)
            {
                double? env = above ? _envLuminance.Above : _envLuminance.Below;
                if (env.HasValue) return env;
            }

            // No captured frame for the strip: the crop edge is the closest sample.
            int height = Math.Min(_toolbarH, _crop.Height);
            if (height <= 0) return null;
            Rectangle edge = above
                ? new Rectangle(0, 0, _crop.Width, height)
                : new Rectangle(0, _crop.Height - height, _crop.Width, height);
            return ToolbarSampling.Sample(_crop, edge);
        }

        private Rectangle WorkAreaForImage()
        {
            Point center = new Point(_screenRect.Left + _screenRect.Width / 2, _screenRect.Top + _screenRect.Height / 2);
            Rectangle work = PopupNative.GetWorkArea(center);
            if (work.IsEmpty) work = Screen.FromPoint(center).WorkingArea;
            return work;
        }

        private Placement ChoosePlacement(Rectangle work)
        {
            int band = _toolbarH + _toolbarGap;
            if (_screenRect.Y - band >= work.Top) return Placement.Above;
            if (_screenRect.Bottom + band <= work.Bottom) return Placement.Below;
            return Placement.Inside;
        }

        private void PlaceWindow(bool show)
        {
            Rectangle work = WorkAreaForImage();

            // P1-4: the image stays pinned at the captured position; only the toolbar strip
            // slides so it never leaves the work area of the monitor it is drawn on.
            int imageX = _screenRect.X;
            int toolbarX = _placement == Placement.Inside
                ? imageX
                : imageX + _imageW - _toolbarW;
            int toolbarMaxX = Math.Max(work.Left, work.Right - _toolbarW);
            if (toolbarX > toolbarMaxX) toolbarX = toolbarMaxX;
            if (toolbarX < work.Left) toolbarX = work.Left;

            int winX = Math.Min(imageX, toolbarX);
            int winW = Math.Max(1, Math.Max(imageX + _imageW, toolbarX + _toolbarW) - winX);

            int winY;
            int winH;
            int imageY;
            int toolbarY;
            int band = _toolbarH + _toolbarGap;

            switch (_placement)
            {
                case Placement.Above:
                    winY = _screenRect.Y - band;
                    winH = band + _imageH;
                    imageY = band;
                    toolbarY = 0;
                    break;
                case Placement.Below:
                    winY = _screenRect.Y;
                    winH = _imageH + band;
                    imageY = 0;
                    toolbarY = _imageH + _toolbarGap;
                    break;
                default:
                    winY = _screenRect.Y;
                    winH = _imageH;
                    imageY = 0;
                    toolbarY = 0;
                    break;
            }

            _imageOffset = new Point(imageX - winX, imageY);
            _toolbarOffset = new Point(toolbarX - winX, toolbarY);

            int x = winX;
            int y = winY;
            int w = winW;
            int h = Math.Max(1, winH);

            bool showingNow = show && !Visible && IsHandleCreated && !IsDisposed;
            if (showingNow)
            {
                // Keep WS_EX_NOACTIVATE during Show() so showing never steals focus,
                // then clear it so an explicit click can activate the overlay.
                SetNoActivateStyle(true);
                // Mirror the physical rect into the form state so Show() cannot move it.
                Bounds = new Rectangle(x, y, w, h);
                UpdateWindowRegion();
                Show();
            }

            uint flags = PopupNative.SWP_NOACTIVATE | (show ? PopupNative.SWP_SHOWWINDOW : 0u);
            PopupNative.SetWindowPos(Handle, PopupNative.HWND_TOPMOST, x, y, w, h, flags);
            if (showingNow) SetNoActivateStyle(false);
            if (!showingNow) UpdateWindowRegion();
        }

        private void SetNoActivateStyle(bool enable)
        {
            if (!IsHandleCreated || IsDisposed) return;
            int ex = PopupNative.GetWindowLong(Handle, PopupNative.GWL_EXSTYLE);
            int next = enable ? (ex | WsExNoActivate) : (ex & ~WsExNoActivate);
            if (next == ex) return;
            PopupNative.SetWindowLong(Handle, PopupNative.GWL_EXSTYLE, next);
            PopupNative.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                PopupNative.SWP_NOMOVE | PopupNative.SWP_NOSIZE | PopupNative.SWP_NOZORDER |
                PopupNative.SWP_NOACTIVATE | PopupNative.SWP_FRAMECHANGED);
        }

        /// <summary>
        /// Clips the window to the union of the captured image and the floating toolbar pill so
        /// empty margins around the toolbar stay transparent and click-through.
        /// </summary>
        private void UpdateWindowRegion()
        {
            if (!IsHandleCreated || IsDisposed) return;

            if (_placement == Placement.Inside || _toolbarH <= 0 || _toolbarW <= 0)
            {
                SetWindowRegion(null);
                return;
            }

            Rectangle imageRect = new Rectangle(_imageOffset.X, _imageOffset.Y, Math.Max(1, _imageW), Math.Max(1, _imageH));
            Rectangle toolbarRect = new Rectangle(_toolbarOffset.X, _toolbarOffset.Y, Math.Max(1, _toolbarW), Math.Max(1, _toolbarH));

            Region region = new Region(imageRect);
            using (GraphicsPath pill = PopupTheme.RoundedPath(toolbarRect, S(ToolbarCornerLogical)))
            {
                region.Union(pill);
            }
            SetWindowRegion(region);
        }

        private void SetWindowRegion(Region next)
        {
            Region previous = Region;
            Region = next;
            if (previous != null) previous.Dispose();
        }

        private void LayoutToolbar()
        {
            _toolbarH = S(ToolbarHeightLogical);
            _toolbarGap = S(ToolbarGapLogical);
            EnsureToolbar();
            if (_toolbar == null)
            {
                _toolbarW = _toolbarH;
                return;
            }

            RenderToolbar();
            _toolbarW = (int)Math.Ceiling(_toolbar.MeasureWidthDip() * _scale);
            if (_toolbarW < _toolbarH) _toolbarW = _toolbarH;
        }

        /// <summary>
        /// Creates the WPF toolbar on first use. Kept out of line so that constructing the form,
        /// and every signature it exposes, stays free of WPF types until the overlay is shown.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnsureToolbar()
        {
            if (_toolbar != null) return;

            var view = new InPlaceToolbarView();
            view.ActionRequested += OnToolbarAction;
            view.DragRequested += OnToolbarDrag;

            System.Windows.Forms.Control host = WpfChrome.CreateHost(view, false);
            // CreateHost docks by default; the strip is placed at explicit physical bounds.
            host.Dock = DockStyle.None;
            host.BackColor = PopupTheme.FooterBackground;
            Controls.Add(host);

            _toolbar = view;
            _toolbarHost = host;
        }

        /// <summary>Moves the WPF host onto the toolbar rect and pushes the current state.</summary>
        private void PositionToolbar()
        {
            if (_toolbar == null || _toolbarHost == null) return;

            Rectangle bounds = new Rectangle(_toolbarOffset.X, _toolbarOffset.Y, Math.Max(1, _toolbarW), Math.Max(1, _toolbarH));
            if (_toolbarHost.Bounds != bounds) _toolbarHost.Bounds = bounds;

            // Rounded corners expose the host background; match whatever sits behind the pill.
            Color chrome = ChromeBackColor();
            if (_toolbarHost.BackColor != chrome) _toolbarHost.BackColor = chrome;

            RenderToolbar();
        }

        private void RenderToolbar()
        {
            if (_toolbar == null) return;
            _toolbar.Render(BuildToolbarState());
        }

        private InPlaceToolbarState BuildToolbarState()
        {
            var state = new InPlaceToolbarState();
            state.ShowTranslated = _showTranslated;
            state.Status = _status;
            state.HasCopyText = CopyText().Length > 0;
            state.Border = _toolbarBorderColor;

            switch (_mode)
            {
                case Mode.Translated:
                    state.Mode = InPlaceToolbarMode.Translated;
                    break;
                case Mode.Error:
                    state.Mode = InPlaceToolbarMode.Error;
                    state.Label = PopupForm.ErrorText(_error);
                    state.CanRetry = _canRetry;
                    state.RetrySubmitted = _retrySubmitted;
                    break;
                default:
                    state.Mode = InPlaceToolbarMode.Loading;
                    break;
            }

            return state;
        }

        /// <summary>Colour behind the pill's rounded corners.</summary>
        private Color ChromeBackColor()
        {
            if (_placement != Placement.Inside || _crop == null) return _toolbarBorderColor;

            Rectangle local = Rectangle.Intersect(
                new Rectangle(_toolbarOffset.X - _imageOffset.X, _toolbarOffset.Y - _imageOffset.Y, _toolbarW, _toolbarH),
                new Rectangle(0, 0, _crop.Width, _crop.Height));
            if (local.Width <= 0 || local.Height <= 0) return PopupTheme.FooterBackground;
            return SampleBackground(_crop, local);
        }

        private void OnToolbarAction(int action)
        {
            if (!Visible || IsDisposed) return;

            switch (action)
            {
                case InPlaceToolbarAction.Original:
                    if (!_showTranslated) return;
                    _showTranslated = false;
                    break;
                case InPlaceToolbarAction.Translated:
                    if (_showTranslated) return;
                    _showTranslated = true;
                    break;
                case InPlaceToolbarAction.Copy:
                    CopyTranslations();
                    return;
                case InPlaceToolbarAction.Close:
                    CloseUserInitiated();
                    return;
                case InPlaceToolbarAction.Retry:
                    if (_retrySubmitted) return;
                    _retrySubmitted = true;
                    RenderToolbar();
                    RaiseRetryRequested();
                    return;
                default:
                    return;
            }

            Invalidate();
            RenderToolbar();
        }

        /// <summary>Presses that no control claimed start the form's own capture drag.</summary>
        private void OnToolbarDrag()
        {
            if (!Visible || IsDisposed) return;
            BeginDrag();
        }

        private void FireFirstResultPainted()
        {
            if (!_pendingPaintGeneration.HasValue) return;
            if (!Visible || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;

            int generation = _pendingPaintGeneration.Value;
            _pendingPaintGeneration = null;
            if (_paintedGenerations.Contains(generation)) return;
            if (_paintedGenerations.Count > MaxPaintedGenerations) _paintedGenerations.Clear();
            _paintedGenerations.Add(generation);

            EventHandler<long> handler = FirstResultPainted;
            if (handler == null) return;
            long timestamp = Stopwatch.GetTimestamp();
            handler(this, timestamp);
        }

        // ----- translated layer -----

        private const float LineHeightFactor = 1.24f;
        private const float SourceFontScale = 0.85f;
        private const float ClusterHeightRatio = 1.12f;
        private const float HeadingHeightRatio = 1.15f;

        private void BuildTranslatedLayer()
        {
            DisposeLayer();
            if (_crop == null || _crop.Width <= 0 || _crop.Height <= 0) return;
            if (_blocks == null || _translations == null) return;

            Bitmap layer = new Bitmap(_crop.Width, _crop.Height, PixelFormat.Format32bppPArgb);
            try
            {
                using (Graphics g = Graphics.FromImage(layer))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                    int count = Math.Min(_blocks.Length, _translations.Length);
                    bool[] boldBlocks;
                    float[] targetSizes = ComputeBlockTargetSizes(count, out boldBlocks);
                    for (int i = 0; i < count; i++)
                    {
                        string translation = _translations[i];
                        if (string.IsNullOrWhiteSpace(translation)) continue;
                        if (_blocks[i] == null) continue;
                        FontStyle style = boldBlocks[i] ? FontStyle.Bold : FontStyle.Regular;
                        DrawBlock(g, i, translation, targetSizes[i], style);
                    }
                }
            }
            catch
            {
                layer.Dispose();
                throw;
            }

            _translatedLayer = layer;
        }

        /// <summary>
        /// Derives a consistent target font size per block from its source single-line height
        /// rather than the multi-line paragraph height. Nearby line heights (within 12%) share
        /// their cluster median so peer paragraphs render at the same font size instead of
        /// jumping with OCR box jitter, while distinct headings keep their larger scale and bold weight.
        /// </summary>
        private float[] ComputeBlockTargetSizes(int count, out bool[] boldBlocks)
        {
            float[] targets = new float[count];
            boldBlocks = new bool[count];
            int[] rawHeights = new int[count];
            Rectangle[] rects = new Rectangle[count];
            List<int> valid = new List<int>(count);
            Rectangle cropRect = new Rectangle(0, 0, _crop.Width, _crop.Height);

            for (int i = 0; i < count; i++)
            {
                if (_blocks[i] == null || string.IsNullOrWhiteSpace(_translations[i])) continue;
                Rectangle r = Rectangle.Intersect(_blocks[i].Bounds, cropRect);
                if (r.Width < 3 || r.Height < 3) continue;

                int lh = _blocks[i].LineHeight > 0 ? Math.Min(_blocks[i].LineHeight, r.Height) : r.Height;
                rawHeights[i] = lh;
                rects[i] = r;
                valid.Add(i);
            }

            if (valid.Count == 0) return targets;

            valid.Sort((a, b) => rawHeights[a].CompareTo(rawHeights[b]));
            int bodyBaseline = rawHeights[valid[valid.Count / 2]];

            int start = 0;
            while (start < valid.Count)
            {
                int anchor = rawHeights[valid[start]];
                int end = start + 1;
                while (end < valid.Count && rawHeights[valid[end]] <= anchor * ClusterHeightRatio)
                {
                    end++;
                }

                int medianHeight = rawHeights[valid[start + (end - start) / 2]];
                float size = Math.Max(MinFontSize, medianHeight * SourceFontScale);
                for (int k = start; k < end; k++)
                {
                    int idx = valid[k];
                    targets[idx] = size;
                    if (valid.Count >= 2 && medianHeight >= bodyBaseline * HeadingHeightRatio &&
                        medianHeight - bodyBaseline >= 3 && rects[idx].Height <= medianHeight * 1.75)
                    {
                        boldBlocks[idx] = true;
                    }
                }
                start = end;
            }

            return targets;
        }

        private void DrawBlock(Graphics g, int index, string text, float targetSize, FontStyle style)
        {
            Rectangle r = Rectangle.Intersect(_blocks[index].Bounds, new Rectangle(0, 0, _crop.Width, _crop.Height));
            if (r.Width < 3 || r.Height < 3) return;

            Color background = SampleBackground(_crop, r);
            Color foreground = SampleForeground(_crop, r, background);

            int pad = Math.Max(1, S(2));
            int innerPadX = Math.Max(2, S(3));
            int innerPadY = Math.Max(1, S(2));

            int left = Math.Max(0, r.Left - pad);
            int top = Math.Max(0, r.Top - pad);
            int right = Math.Min(_crop.Width, r.Right + pad);
            int hardBottom = FindBottomLimit(index, r);

            int maxW = right - left - 2 * innerPadX;
            int maxH = hardBottom - top - 2 * innerPadY;
            if (maxW < 8 || maxH < 6) return;

            // Cap at the source-derived target size so short multi-line translations never blow up
            // above the original typography; only shrink when the translation does not fit.
            float cap = targetSize > MinFontSize ? targetSize : Math.Max(MinFontSize, r.Height * SourceFontScale);
            float hi = Math.Min(cap, EstimateUpperSize(text, maxW, maxH));
            if (hi < MinFontSize) hi = MinFontSize;

            float size;
            List<string> lines;
            List<string> topLines = WrapLines(g, text, hi, style, maxW);
            if (FitsHeight(topLines, hi, maxH))
            {
                size = hi;
                lines = topLines;
            }
            else
            {
                size = 0f;
                lines = null;
                float low = MinFontSize;
                float high = hi;
                for (int i = 0; i < SizeSearchSteps && high - low > SizeSearchPrecision; i++)
                {
                    float mid = (low + high) * 0.5f;
                    List<string> candidate = WrapLines(g, text, mid, style, maxW);
                    if (FitsHeight(candidate, mid, maxH))
                    {
                        low = mid;
                        size = mid;
                        lines = candidate;
                    }
                    else
                    {
                        high = mid;
                    }
                }

                if (lines == null)
                {
                    // P2-3: even the floor size overflows the box. Draw the lines that fit and
                    // mark the last one; CopyText() still returns the full translation.
                    List<string> floorLines = WrapLines(g, text, MinFontSize, style, maxW);
                    size = MinFontSize;
                    lines = FitsHeight(floorLines, size, maxH)
                        ? floorLines
                        : ClipToHeight(g, floorLines, size, style, maxW, maxH);
                }
            }

            Font font = new Font(TextFamily, size, style, GraphicsUnit.Pixel);
            try
            {
                float lineH = size * LineHeightFactor;
                float contentH = lines.Count == 1 ? size * 1.12f : (lines.Count - 1) * lineH + size * 1.12f;
                int textH = (int)Math.Ceiling(contentH) + 2 * innerPadY;
                int baseH = r.Height + 2 * pad;
                int patchBottom = Math.Min(hardBottom, top + Math.Max(baseH, textH));
                if (patchBottom <= top + 2) return;

                Rectangle patch = new Rectangle(left, top, right - left, patchBottom - top);
                PopupTheme.FillRoundRect(g, patch, Math.Min(S(4), Math.Min(patch.Width, patch.Height) / 2), background);

                GraphicsState state = g.Save();
                g.SetClip(patch);
                using (SolidBrush brush = new SolidBrush(foreground))
                {
                    int sourceLineH = _blocks[index].LineHeight;
                    bool isMultiLineSource = sourceLineH > 0 && r.Height > sourceLineH * 1.45;
                    float y;
                    if (isMultiLineSource)
                    {
                        // Align the first translated line with the original first line so shorter
                        // translations stay level with left-margin bullets instead of sinking.
                        float firstLineOffset = (r.Top - patch.Top) + Math.Max(0f, (sourceLineH - size * 1.12f) * 0.5f);
                        y = patch.Top + Math.Max(innerPadY, firstLineOffset);
                        float maxY = patch.Bottom - innerPadY - contentH;
                        if (y > maxY) y = Math.Max(patch.Top + innerPadY, maxY);
                    }
                    else
                    {
                        y = patch.Top + Math.Max(innerPadY, (patch.Height - contentH) * 0.5f);
                    }
                    for (int i = 0; i < lines.Count; i++)
                    {
                        g.DrawString(lines[i], font, brush, new PointF(patch.Left + innerPadX, y), PopupTheme.LineFormat);
                        y += lineH;
                    }
                }
                g.Restore(state);
            }
            finally
            {
                font.Dispose();
            }
        }

        /// <summary>
        /// Tight upper bound for the size search: one glyph never exceeds a line of the box, and
        /// the box area bounds how many ~size^2 glyph cells can be packed into it.
        /// </summary>
        private static float EstimateUpperSize(string text, int maxW, int maxH)
        {
            float bound = Math.Min(maxH / LineHeightFactor, maxW);
            int glyphs = Math.Max(1, text == null ? 0 : text.Length);
            float areaBound = (float)Math.Sqrt((double)maxW * maxH / glyphs) * 1.35f;
            return Math.Min(bound, areaBound);
        }

        private static List<string> WrapLines(Graphics g, string text, float size, FontStyle style, int maxW)
        {
            using (Font font = new Font(TextFamily, size, style, GraphicsUnit.Pixel))
            {
                List<string> lines = PopupTheme.Wrap(g, text, font, maxW, 0);
                if (lines.Count == 0) lines.Add(text ?? "");
                return lines;
            }
        }

        private static bool FitsHeight(List<string> lines, float size, int maxH)
        {
            if (lines.Count == 0) return false;
            float total = lines.Count == 1 ? size * 1.12f : (lines.Count - 1) * size * LineHeightFactor + size * 1.12f;
            return total <= maxH;
        }

        /// <summary>Keeps the lines that fit <paramref name="maxH"/> and ellipsizes the last one.</summary>
        private static List<string> ClipToHeight(Graphics g, List<string> lines, float size, FontStyle style, int maxW, int maxH)
        {
            int visible = Math.Max(1, (int)(maxH / (size * LineHeightFactor)));
            if (lines.Count <= visible) return lines;

            List<string> clipped = lines.GetRange(0, visible);
            using (Font font = new Font(TextFamily, size, style, GraphicsUnit.Pixel))
            {
                clipped[visible - 1] = MarkTruncated(g, clipped[visible - 1], font, maxW);
            }
            return clipped;
        }

        /// <summary>
        /// Fits <paramref name="text"/> into maxW with a trailing ellipsis that is always kept:
        /// PopupTheme.Ellipsize drops the marker when the plain text already fits, which would hide
        /// that the block was cut short.
        /// </summary>
        private static string MarkTruncated(Graphics g, string text, Font font, int maxW)
        {
            if (PopupTheme.Measure(g, text + "…", font) <= maxW) return text + "…";

            int lo = 0;
            int hi = text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (PopupTheme.Measure(g, text.Substring(0, mid) + "…", font) <= maxW) lo = mid;
                else hi = mid - 1;
            }
            return text.Substring(0, lo) + "…";
        }

        private int FindBottomLimit(int index, Rectangle block)
        {
            int limit = _crop.Height;
            if (_blocks == null) return limit;

            int gap = Math.Max(2, S(6));
            for (int i = 0; i < _blocks.Length; i++)
            {
                if (i == index) continue;
                if (_blocks[i] == null) continue;

                Rectangle other = _blocks[i].Bounds;
                if (other.Top < block.Bottom) continue;
                if (other.Right <= block.Left || other.Left >= block.Right) continue;
                int safeLimit = Math.Max(block.Bottom, other.Top - gap);
                if (safeLimit < limit) limit = safeLimit;
            }

            return limit;
        }

        private static Color SampleBackground(Bitmap crop, Rectangle block)
        {
            int w = crop.Width;
            int h = crop.Height;
            int left = Math.Max(0, block.Left);
            int right = Math.Min(w - 1, block.Right - 1);
            int top = Math.Max(0, block.Top);
            int bottom = Math.Min(h - 1, block.Bottom - 1);
            if (right < left || bottom < top) return Color.FromArgb(128, 128, 128);

            List<byte> reds = new List<byte>();
            List<byte> greens = new List<byte>();
            List<byte> blues = new List<byte>();

            // Sample just outside the block; fall back to the inner edge when flush with the crop.
            int[] columnsLeft = block.Left >= 2
                ? new int[] { block.Left - 1, block.Left - 2 }
                : new int[] { left, Math.Min(w - 1, left + 1) };
            int[] columnsRight = block.Right <= w - 2
                ? new int[] { block.Right, block.Right + 1 }
                : new int[] { right, Math.Max(0, right - 1) };
            int[] rowsTop = block.Top >= 2
                ? new int[] { block.Top - 1, block.Top - 2 }
                : new int[] { top, Math.Min(h - 1, top + 1) };
            int[] rowsBottom = block.Bottom <= h - 2
                ? new int[] { block.Bottom, block.Bottom + 1 }
                : new int[] { bottom, Math.Max(0, bottom - 1) };

            for (int c = 0; c < columnsLeft.Length; c++)
                for (int y = top; y <= bottom; y++) AddPixel(crop, columnsLeft[c], y, reds, greens, blues);
            for (int c = 0; c < columnsRight.Length; c++)
                for (int y = top; y <= bottom; y++) AddPixel(crop, columnsRight[c], y, reds, greens, blues);
            for (int c = 0; c < rowsTop.Length; c++)
                for (int x = left; x <= right; x++) AddPixel(crop, x, rowsTop[c], reds, greens, blues);
            for (int c = 0; c < rowsBottom.Length; c++)
                for (int x = left; x <= right; x++) AddPixel(crop, x, rowsBottom[c], reds, greens, blues);

            if (reds.Count == 0) return Color.FromArgb(128, 128, 128);
            return Color.FromArgb(Median(reds), Median(greens), Median(blues));
        }

        private static void AddPixel(Bitmap crop, int x, int y, List<byte> reds, List<byte> greens, List<byte> blues)
        {
            if (x < 0 || y < 0 || x >= crop.Width || y >= crop.Height) return;
            Color c = crop.GetPixel(x, y);
            reds.Add(c.R);
            greens.Add(c.G);
            blues.Add(c.B);
        }

        private static int Median(List<byte> values)
        {
            values.Sort();
            return values[values.Count / 2];
        }

        private static Color ContrastText(Color background)
        {
            return ToolbarSampling.RelativeLuminance(background) > 0.42 ? Color.FromArgb(20, 24, 28) : Color.White;
        }

        /// <summary>
        /// Lightweight foreground sampling: preserves clearly chromatic text (e.g. colored headings
        /// or links) when contrast against the sampled background is readable, and otherwise falls
        /// back to high-contrast binary text.
        /// </summary>
        private static Color SampleForeground(Bitmap crop, Rectangle block, Color background)
        {
            Color fallback = ContrastText(background);
            if (block.Width < 4 || block.Height < 4) return fallback;

            double bgLum = ToolbarSampling.RelativeLuminance(background);
            int stepX = Math.Max(1, block.Width / 24);
            int stepY = Math.Max(1, block.Height / 16);

            List<byte> reds = new List<byte>();
            List<byte> greens = new List<byte>();
            List<byte> blues = new List<byte>();

            for (int y = block.Top; y < block.Bottom; y += stepY)
            {
                for (int x = block.Left; x < block.Right; x += stepX)
                {
                    Color c = crop.GetPixel(x, y);
                    int dr = c.R - background.R;
                    int dg = c.G - background.G;
                    int db = c.B - background.B;
                    // Ignore pixels close to the background color.
                    if (dr * dr + dg * dg + db * db < 3600) continue;
                    reds.Add(c.R);
                    greens.Add(c.G);
                    blues.Add(c.B);
                }
            }

            if (reds.Count < 4) return fallback;

            Color candidate = Color.FromArgb(Median(reds), Median(greens), Median(blues));
            int maxC = Math.Max(candidate.R, Math.Max(candidate.G, candidate.B));
            int minC = Math.Min(candidate.R, Math.Min(candidate.G, candidate.B));
            // Only override binary text when the sampled foreground is noticeably colored.
            if (maxC - minC < 45) return fallback;

            double fgLum = ToolbarSampling.RelativeLuminance(candidate);
            double contrast = (Math.Max(bgLum, fgLum) + 0.05) / (Math.Min(bgLum, fgLum) + 0.05);
            return contrast >= 3.0 ? candidate : fallback;
        }

        // ----- actions -----

        private string CopyText()
        {
            if (_translations == null || _translations.Length == 0) return "";
            List<string> parts = new List<string>();
            for (int i = 0; i < _translations.Length; i++)
            {
                string part = _translations[i];
                if (string.IsNullOrWhiteSpace(part)) continue;
                parts.Add(part.Trim());
            }
            return string.Join("\n", parts.ToArray());
        }

        private void CopyTranslations()
        {
            string text = CopyText();
            if (text.Length == 0) return;

            bool copied = false;
            try
            {
                Clipboard.SetText(text);
                copied = true;
            }
            catch (ExternalException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            SetTransientStatus(copied ? "已复制" : "复制失败，请重试");
        }

        private void SetTransientStatus(string text)
        {
            _status = text;
            _statusGeneration = _generation;
            if (_statusTimer == null)
            {
                _statusTimer = new Timer();
                _statusTimer.Tick += OnStatusTick;
            }
            _statusTimer.Interval = StatusIntervalMs;
            _statusTimer.Stop();
            _statusTimer.Start();
            RenderToolbar();
        }

        private void OnStatusTick(object sender, EventArgs e)
        {
            StopStatusTimer();
            if (_statusGeneration != _generation) return;
            _status = "";
            RenderToolbar();
        }

        private void StopStatusTimer()
        {
            if (_statusTimer == null) return;
            _statusTimer.Stop();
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

        private void CloseUserInitiated()
        {
            HideInternal(true);
        }

        private void HideInternal(bool userInitiated)
        {
            // A closing Esc keeps the hook in swallow-only mode until its release arrives;
            // every other close disarms immediately.
            if (!_swallowingEsc) UninstallKeyboardHook();
            UninstallMouseHook();
            StopStatusTimer();
            _status = "";
            _retrySubmitted = false;
            _pendingPaintGeneration = null;
            // The spinner must not keep a clock running on a hidden window.
            if (_toolbar != null) _toolbar.StopAnimations();
            EndDrag(true);

            bool wasVisible = Visible;
            if (IsHandleCreated && !IsDisposed) Hide();

            DisposeCrop();
            DisposeLayer();

            if (wasVisible && userInitiated) RaiseDismissed();
        }

        // ----- drag -----

        private void BeginDrag()
        {
            _dragging = true;
            PopupNative.POINT cursor;
            if (PopupNative.GetCursorPos(out cursor)) _dragOrigin = cursor;
            else _dragOrigin = new PopupNative.POINT(Cursor.Position.X, Cursor.Position.Y);
            _dragWindowOrigin = new Point(Left, Top);
            Capture = true;
        }

        private void MoveDrag()
        {
            PopupNative.POINT cursor;
            if (!PopupNative.GetCursorPos(out cursor)) return;

            int x = _dragWindowOrigin.X + (cursor.X - _dragOrigin.X);
            int y = _dragWindowOrigin.Y + (cursor.Y - _dragOrigin.Y);
            PopupNative.SetWindowPos(Handle, PopupNative.HWND_TOPMOST, x, y, 0, 0,
                PopupNative.SWP_NOSIZE | PopupNative.SWP_NOACTIVATE);
        }

        private void EndDrag(bool releaseCapture)
        {
            bool wasDragging = _dragging;
            _dragging = false;
            if (releaseCapture && Capture) Capture = false;
            if (!wasDragging || !IsHandleCreated || IsDisposed) return;

            // Remember the new image origin so later DPI changes and relayouts keep it there.
            _screenRect = new Rectangle(Left + _imageOffset.X, Top + _imageOffset.Y, _screenRect.Width, _screenRect.Height);

            // The captured strips no longer describe where the toolbar now sits.
            _hasEnvLuminance = false;
            _envLuminance = default(ToolbarLuminance);

            // The drag may have crossed a monitor edge, so pick the placement again for the
            // new position before repainting; Relayout also refreshes the border colour.
            Relayout(Visible, true);
        }

        // ----- dpi -----

        private void HandleDpiChanged(IntPtr wParam, IntPtr lParam)
        {
            int dpi = (int)((long)wParam & 0xFFFF);
            if (dpi <= 0) dpi = PopupNative.GetDpiForWindowSafe(Handle);
            _scale = Math.Max(0.5f, dpi / 96f);
            if (_mode == Mode.Translated) BuildTranslatedLayer();

            if (!IsHandleCreated || IsDisposed) return;
            _screenRect = new Rectangle(Left + _imageOffset.X, Top + _imageOffset.Y, _screenRect.Width, _screenRect.Height);

            // The strips were sampled at the old DPI, so they no longer match the toolbar.
            _hasEnvLuminance = false;
            _envLuminance = default(ToolbarLuminance);

            // P2-5: the new DPI may put the toolbar on another edge of the crop.
            Relayout(Visible, true);
        }

        // ----- keyboard -----

        private void InstallKeyboardHook()
        {
            if (_kbHook != IntPtr.Zero) return;
            if (!IsHandleCreated || IsDisposed) return;

            _kbProc = KeyboardHookProc;
            _kbHook = PopupNative.SetWindowsHookEx(PopupNative.WH_KEYBOARD_LL, _kbProc, PopupNative.GetModuleHandle(null), 0);
        }

        private void UninstallKeyboardHook()
        {
            if (_kbHook != IntPtr.Zero)
            {
                try
                {
                    PopupNative.UnhookWindowsHookEx(_kbHook);
                }
                catch (EntryPointNotFoundException)
                {
                }
                _kbHook = IntPtr.Zero;
            }
            _kbProc = null;
            _consumedKeys.Clear();
        }

        // ----- wheel zoom -----

        private void InstallMouseHook()
        {
            if (_mouseHook != IntPtr.Zero) return;
            if (!IsHandleCreated || IsDisposed) return;

            _mouseProc = MouseHookProc;
            _mouseHook = PopupNative.SetWindowsHookEx(PopupNative.WH_MOUSE_LL, _mouseProc, PopupNative.GetModuleHandle(null), 0);
        }

        private void UninstallMouseHook()
        {
            if (_mouseHook != IntPtr.Zero)
            {
                try
                {
                    PopupNative.UnhookWindowsHookEx(_mouseHook);
                }
                catch (EntryPointNotFoundException)
                {
                }
                _mouseHook = IntPtr.Zero;
            }
            _mouseProc = null;
        }

        private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && Visible && !_dragging && wParam.ToInt32() == PopupNative.WM_MOUSEWHEEL)
            {
                PopupNative.MSLLHOOKSTRUCT info = (PopupNative.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(PopupNative.MSLLHOOKSTRUCT));
                Point pt = new Point(info.pt.X, info.pt.Y);
                if (IsOverOverlay(pt))
                {
                    int delta = (short)((info.mouseData >> 16) & 0xFFFF);
                    if (delta != 0)
                    {
                        PostZoom(delta, pt);
                        return (IntPtr)1;
                    }
                }
            }
            return PopupNative.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        private bool IsOverOverlay(Point screenPoint)
        {
            Rectangle imageScreen = new Rectangle(Left + _imageOffset.X, Top + _imageOffset.Y, _imageW, _imageH);
            if (imageScreen.Contains(screenPoint)) return true;
            Rectangle toolbarScreen = new Rectangle(Left + _toolbarOffset.X, Top + _toolbarOffset.Y, _toolbarW, _toolbarH);
            return toolbarScreen.Contains(screenPoint);
        }

        private void PostZoom(int delta, Point cursor)
        {
            int generation = _generation;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (generation != _generation) return;
                    ApplyZoom(delta, cursor);
                }));
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void ApplyZoom(int delta, Point cursor)
        {
            if (!Visible || IsDisposed || _crop == null || delta == 0) return;
            if (_baseW <= 0 || _baseH <= 0) return;

            double minZoom = Math.Max(MinZoom, Math.Min(1.0, Math.Max((double)MinZoomedWidth / _baseW, (double)MinZoomedHeight / _baseH)));
            double maxZoom = Math.Min(MaxZoom, Math.Max(1.0, Math.Min((double)MaxZoomedWidth / _baseW, (double)MaxZoomedHeight / _baseH)));
            double target = _zoom * Math.Pow(ZoomStepPerNotch, (double)delta / WheelDelta);
            target = Math.Max(minZoom, Math.Min(maxZoom, target));

            int newW = Math.Max(1, (int)Math.Round(_baseW * target));
            int newH = Math.Max(1, (int)Math.Round(_baseH * target));
            if (newW == _imageW && newH == _imageH) return;

            int oldX = Left + _imageOffset.X;
            int oldY = Top + _imageOffset.Y;
            double relX = _imageW > 0 ? Math.Max(0.0, Math.Min(1.0, (cursor.X - oldX) / (double)_imageW)) : 0.5;
            double relY = _imageH > 0 ? Math.Max(0.0, Math.Min(1.0, (cursor.Y - oldY) / (double)_imageH)) : 0.5;
            int newX = (int)Math.Round(cursor.X - relX * newW);
            int newY = (int)Math.Round(cursor.Y - relY * newH);

            _zoom = target;
            _imageW = newW;
            _imageH = newH;
            _screenRect = new Rectangle(newX, newY, newW, newH);
            _hasEnvLuminance = false;
            _envLuminance = default(ToolbarLuminance);
            Relayout(Visible, true);
        }

        private IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode < 0) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);

            int message = wParam.ToInt32();
            bool down = message == PopupNative.WM_KEYDOWN || message == PopupNative.WM_SYSKEYDOWN;
            bool up = message == PopupNative.WM_KEYUP || message == PopupNative.WM_SYSKEYUP;
            if (!down && !up) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);

            PopupNative.KBDLLHOOKSTRUCT info = (PopupNative.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(PopupNative.KBDLLHOOKSTRUCT));
            int key = info.vkCode;

            // P1-5: swallow-only mode after a closing Esc. Held repeats and the release are eaten
            // while every other key passes through, so nothing leaks into the app that regains
            // focus. The hook stays installed only until the release or the fallback timer.
            if (_swallowingEsc)
            {
                if (key != PopupNative.VK_ESCAPE) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);
                if (up) PostEndEscSwallow();
                return (IntPtr)1;
            }

            if (up)
            {
                if (_consumedKeys.Remove(key)) return (IntPtr)1;
                return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);
            }

            if (_consumedKeys.Contains(key)) return (IntPtr)1;
            if (!Visible) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);
            if (!IsShortcutContext() || HasModifier()) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);
            if (!ShouldHandleKey(key)) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);

            _consumedKeys.Add(key);
            if (key == PopupNative.VK_ESCAPE)
            {
                // Enter swallow mode on the keydown itself: a quick tap can deliver the release
                // before the posted close action runs.
                _swallowingEsc = true;
                StartEscSwallowTimer();
            }
            PostKeyAction(key);
            return (IntPtr)1;
        }

        /// <summary>Leaves swallow-only mode on the UI thread (never from inside the hook).</summary>
        private void PostEndEscSwallow()
        {
            try
            {
                if (IsHandleCreated && !IsDisposed)
                {
                    BeginInvoke(new Action(EndEscSwallow));
                    return;
                }
            }
            catch (InvalidOperationException)
            {
            }
            EndEscSwallow();
        }

        private void StartEscSwallowTimer()
        {
            if (_escTimer == null)
            {
                _escTimer = new Timer();
                _escTimer.Interval = EscSwallowTimeoutMs;
                _escTimer.Tick += OnEscSwallowTimeout;
            }
            _escTimer.Stop();
            _escTimer.Start();
        }

        /// <summary>Safety net for a lost KEYUP that would otherwise leave Esc swallowed.</summary>
        private void OnEscSwallowTimeout(object sender, EventArgs e)
        {
            // A physically held Esc still repeats keydowns: ending swallow now would leak those
            // repeats and the release into the window that regained focus. Re-check next tick.
            if (IsDown(PopupNative.VK_ESCAPE)) return;
            EndEscSwallow();
        }

        private void EndEscSwallow()
        {
            ClearEscSwallow();
            // A newer capture can already be visible: its Tab/C/Esc needs the same shared hook.
            if (!Visible || IsDisposed) UninstallKeyboardHook();
        }

        /// <summary>Leaves swallow-only mode without deciding the keyboard hook's lifetime.</summary>
        private void ClearEscSwallow()
        {
            _swallowingEsc = false;
            if (_escTimer != null) _escTimer.Stop();
            _consumedKeys.Remove(PopupNative.VK_ESCAPE);
        }

        private bool IsShortcutContext()
        {
            if (!Visible) return false;

            IntPtr foreground = PopupNative.GetForegroundWindow();
            if (foreground == IntPtr.Zero) return false;
            if (foreground == Handle) return true;
            return _sourceWindow != IntPtr.Zero && foreground == _sourceWindow;
        }

        private bool ShouldHandleKey(int key)
        {
            if (key == PopupNative.VK_ESCAPE) return true;
            if (_mode != Mode.Translated) return false;
            if (key == PopupNative.VK_TAB) return true;
            if (key == PopupNative.VK_C) return CopyText().Length > 0;
            return false;
        }

        private static bool HasModifier()
        {
            return IsDown(PopupNative.VK_CONTROL)
                || IsDown(PopupNative.VK_MENU)
                || IsDown(PopupNative.VK_SHIFT)
                || IsDown(PopupNative.VK_LWIN)
                || IsDown(PopupNative.VK_RWIN);
        }

        private static bool IsDown(int key)
        {
            // GetKeyState only reflects this thread's input queue: a modifier held in another
            // foreground app would read as up and turn Ctrl+C into a bare C. The async state is
            // global, so it never misreads the user's real modifier state.
            return (PopupNative.GetAsyncKeyState(key) & 0x8000) != 0;
        }

        private void PostKeyAction(int key)
        {
            int generation = _generation;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (generation != _generation) return;
                    if (!IsShortcutContext()) return;
                    HandleShortcut(key);
                }));
            }
            catch (InvalidOperationException)
            {
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (Visible && (keyData & Keys.Modifiers) == Keys.None)
            {
                int key = (int)(keyData & Keys.KeyCode);
                if (ShouldHandleKey(key))
                {
                    HandleShortcut(key);
                    return true;
                }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void HandleShortcut(int key)
        {
            if (key == PopupNative.VK_ESCAPE)
            {
                CloseUserInitiated();
                return;
            }

            if (_mode != Mode.Translated) return;

            if (key == PopupNative.VK_TAB)
            {
                _showTranslated = !_showTranslated;
                Invalidate();
                RenderToolbar();
                return;
            }

            if (key == PopupNative.VK_C && CopyText().Length > 0)
            {
                CopyTranslations();
            }
        }

        // ----- infrastructure -----

        private void EnsureHandle()
        {
            if (IsHandleCreated) return;
            _probe = true;
            try
            {
                IntPtr created = Handle;
                if (created == IntPtr.Zero) return;
            }
            finally
            {
                _probe = false;
            }
        }

        private void DisposeCrop()
        {
            if (_crop != null)
            {
                _crop.Dispose();
                _crop = null;
            }
        }

        private void DisposeLayer()
        {
            if (_translatedLayer != null)
            {
                _translatedLayer.Dispose();
                _translatedLayer = null;
            }
        }

        private int S(int logical)
        {
            return Math.Max(1, (int)Math.Round(logical * _scale));
        }
    }
}