using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using WinForms = System.Windows.Forms;

namespace ScreenDict.UI.Popup
{
    /// <summary>
    /// Plain surface of the quick lookup launcher. It carries no WPF type, so the form can hold
    /// it and stay free of the presentation assemblies until the overlay is first shown.
    /// </summary>
    internal interface IQuickLauncherView : IDisposable
    {
        WinForms.Control Host { get; }

        /// <summary>Whether the body should show the card instead of the hint row.</summary>
        bool CardVisible { get; set; }

        /// <summary>Scale this island really renders with, in device pixels per DIP.</summary>
        double RenderScale { get; }

        void SetHint(string left, string right);

        /// <summary>
        /// Lays the surface out for the given physical width and returns the client size the
        /// window needs, plus the physical rect the native edit control must occupy.
        /// </summary>
        System.Drawing.Size MeasureFrame(int widthPx, int maxHeightPx, int fallbackDpi,
            out System.Drawing.Rectangle inputPx);

        void Refresh(int generation, bool finalResult);

        /// <summary>Repaints saved state / status text without re-arming or aborting the paint report.</summary>
        void SyncChrome();

        bool CanScroll { get; }

        bool ScrollBy(int deltaPx);

        void CancelPendingPaint();

        /// <summary>
        /// Drops the card visuals and stops its animations. The next measure rebuilds them, so a
        /// hidden card leaves no spinner clock running and cannot reuse a stopped loading tree.
        /// </summary>
        void ClearVisual();

        void ApplyCorners(IntPtr hwnd);

        event Action<CardHit> ActionRequested;

        event Action<int, long> ResultRendered;
    }

    internal static class QuickLauncherSurface
    {
        /// <summary>Delayed factory: keeps WPF out of the form's JIT path until the first show.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static IQuickLauncherView Create(LookupCardRenderer card)
        {
            return new QuickLauncherView(card);
        }
    }

    /// <summary>
    /// Spotlight-style porcelain header with the shared <see cref="WpfLookupCard"/> below it.
    /// The native query box is a sibling control of the form placed over the empty header slot
    /// this surface leaves, so the island never takes the keyboard.
    /// </summary>
    internal sealed class QuickLauncherView : Grid, IQuickLauncherView
    {
        private const double EdgeDip = 1d;
        private const double HeaderHeightDip = 54d;
        private const double HeaderInsetDip = 18d;
        private const double GlyphDip = 16d;
        private const double GlyphGapDip = 10d;
        private const double CloseDip = 28d;
        private const double CloseGapDip = 10d;
        private const double InputHeightDip = 26d;
        private const double DividerDip = 1d;
        private const double SidePadDip = 12d;
        private const double HintGapDip = 4d;
        private const double HintHeightDip = 22d;
        private const double CardGapDip = 10d;
        private const double BottomPadDip = 12d;
        private const double RadiusDip = 12d;
        private const double WheelStepPx = 40d;

        private readonly WpfLookupCard _card;
        private readonly WinForms.Control _host;
        private readonly Grid _body;
        private readonly Grid _hintRow;
        private readonly TextBlock _hintLeft;
        private readonly TextBlock _hintRight;

        private double _scale = 1d;
        private int _scaleDpi = 96;
        private bool _cardWanted;
        private bool _disposed;

        internal QuickLauncherView(LookupCardRenderer renderer)
        {
            if (renderer == null) throw new ArgumentNullException("renderer");

            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            Focusable = false;
            Background = WpfTheme.Brush(UiTone.Surface);

            _card = new WpfLookupCard(renderer);
            _card.HorizontalAlignment = HorizontalAlignment.Center;
            _card.VerticalAlignment = VerticalAlignment.Top;
            _card.Visibility = Visibility.Collapsed;
            _card.ActionRequested += OnCardAction;
            _card.ResultRendered += OnCardResultRendered;
            _card.MouseWheel += OnWheel;

            _hintLeft = WpfTheme.Text("", UiText.Caption);
            _hintLeft.TextWrapping = TextWrapping.NoWrap;
            _hintLeft.TextTrimming = TextTrimming.CharacterEllipsis;
            _hintLeft.Foreground = WpfTheme.Brush(UiTone.Hint);
            _hintLeft.VerticalAlignment = VerticalAlignment.Center;

            _hintRight = WpfTheme.Text("", UiText.Caption);
            _hintRight.TextWrapping = TextWrapping.NoWrap;
            _hintRight.Foreground = WpfTheme.Brush(UiTone.Hint);
            _hintRight.VerticalAlignment = VerticalAlignment.Center;
            _hintRight.Margin = new Thickness(8d, 0d, 0d, 0d);

            var hintDock = new DockPanel
            {
                Height = HintHeightDip,
                Margin = new Thickness(HeaderInsetDip, 0d, HeaderInsetDip, 0d)
            };
            DockPanel.SetDock(_hintRight, Dock.Right);
            hintDock.Children.Add(_hintRight);
            hintDock.Children.Add(_hintLeft);

            _hintRow = new Grid { Height = HintHeightDip };
            _hintRow.Children.Add(hintDock);

            _body = new Grid { Margin = new Thickness(0d, HintGapDip, 0d, BottomPadDip) };
            _body.Children.Add(_hintRow);
            _body.Children.Add(_card);

            var content = new Grid();
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeaderHeightDip) });
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(DividerDip) });
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });

            var header = BuildHeader();
            var divider = new Border
            {
                Height = DividerDip,
                Background = WpfTheme.Brush(UiTone.Hairline),
                Margin = new Thickness(HeaderInsetDip, 0d, HeaderInsetDip, 0d)
            };
            Grid.SetRow(_body, 2);

            content.Children.Add(header);
            content.Children.Add(divider);
            content.Children.Add(_body);
            Grid.SetRow(divider, 1);

            var panel = new Border
            {
                Background = WpfTheme.Brush(UiTone.Surface),
                BorderBrush = WpfTheme.Brush(UiTone.Border),
                BorderThickness = new Thickness(EdgeDip),
                CornerRadius = new CornerRadius(RadiusDip),
                Focusable = false,
                Child = content
            };
            panel.MouseLeftButtonDown += OnSurfacePressed;
            panel.MouseWheel += OnWheel;
            Children.Add(panel);

            IsVisibleChanged += OnIsVisibleChanged;

            _host = WpfChrome.CreateHost(this, true);
        }

        public WinForms.Control Host
        {
            get { return _host; }
        }

        /// <summary>Whether the card should take part in the next measure; <see cref="MeasureFrame"/>
        /// decides the real visibility from the card content, so an empty card never shows.</summary>
        public bool CardVisible
        {
            get { return _cardWanted; }
            set { _cardWanted = value; }
        }

        public double RenderScale
        {
            get { return RenderScaleFor(_scaleDpi); }
        }

        public event Action<CardHit> ActionRequested;

        public event Action<int, long> ResultRendered;

        public void SetHint(string left, string right)
        {
            _hintLeft.Text = left ?? "";
            _hintRight.Text = right ?? "";
        }

        public System.Drawing.Size MeasureFrame(int widthPx, int maxHeightPx, int fallbackDpi,
            out System.Drawing.Rectangle inputPx)
        {
            _scaleDpi = fallbackDpi;
            double scale = RenderScaleFor(fallbackDpi);
            _scale = scale;

            double panelDip = Math.Max(200d, widthPx / scale);
            double contentDip = panelDip - EdgeDip * 2d;
            int cardWidthPx = (int)Math.Floor(Math.Max(120d, contentDip - SidePadDip * 2d) * scale);

            int chromePx = (int)Math.Ceiling(
                (EdgeDip * 2d + HeaderHeightDip + DividerDip + CardGapDip + BottomPadDip) * scale);
            int cardBudgetPx = maxHeightPx - chromePx;
            if (cardBudgetPx < 1) cardBudgetPx = 1;

            System.Drawing.Size cardPx = System.Drawing.Size.Empty;
            if (_cardWanted)
            {
                cardPx = _card.MeasurePixels(DpiFor(scale), cardWidthPx, cardBudgetPx);
            }

            bool card = cardPx.Height > 0;
            _card.Visibility = card ? Visibility.Visible : Visibility.Collapsed;
            _hintRow.Visibility = card ? Visibility.Collapsed : Visibility.Visible;
            _body.Margin = new Thickness(0d, card ? CardGapDip : HintGapDip, 0d, BottomPadDip);

            double bodyDip = HintHeightDip;
            if (card)
            {
                _card.Width = Math.Ceiling(cardPx.Width / scale);
                _card.Height = Math.Ceiling(cardPx.Height / scale);
                bodyDip = _card.Height;
            }

            double totalDip = EdgeDip * 2d + HeaderHeightDip + DividerDip +
                              (card ? CardGapDip : HintGapDip) + bodyDip + BottomPadDip;

            double slotLeftDip = EdgeDip + HeaderInsetDip + GlyphDip + GlyphGapDip;
            double slotRightDip = EdgeDip + CloseDip + CloseGapDip + HeaderInsetDip;
            double slotWidthDip = contentDip - slotLeftDip - slotRightDip;
            if (slotWidthDip < 60d) slotWidthDip = 60d;

            inputPx = new System.Drawing.Rectangle(
                (int)Math.Round(slotLeftDip * scale),
                (int)Math.Round((EdgeDip + (HeaderHeightDip - InputHeightDip) / 2d) * scale),
                (int)Math.Round(slotWidthDip * scale),
                (int)Math.Round(InputHeightDip * scale));

            return new System.Drawing.Size(widthPx, (int)Math.Ceiling(totalDip * scale));
        }

        public void Refresh(int generation, bool finalResult)
        {
            if (_disposed) return;
            _card.Refresh(generation, finalResult);
        }

        public void SyncChrome()
        {
            _card.SyncChrome();
        }

        public bool CanScroll
        {
            get { return _card.CanScroll; }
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

        public void ApplyCorners(IntPtr hwnd)
        {
            WpfChrome.TryApplyCorners(hwnd);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            IsVisibleChanged -= OnIsVisibleChanged;
            _card.ActionRequested -= OnCardAction;
            _card.ResultRendered -= OnCardResultRendered;
            _card.MouseWheel -= OnWheel;
            _card.Dispose();
            ActionRequested = null;
            ResultRendered = null;
            Children.Clear();
        }

        // ----------------------------------------------------------------- header

        private Grid BuildHeader()
        {
            var header = new Grid { Focusable = false };

            var glyph = new Grid
            {
                Width = GlyphDip,
                Height = GlyphDip,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(HeaderInsetDip, 0d, 0d, 0d),
                IsHitTestVisible = false
            };
            var lens = new Ellipse
            {
                Width = 11d,
                Height = 11d,
                Stroke = WpfTheme.Brush(UiTone.Hint),
                StrokeThickness = 1.5d,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0.5d, 0.5d, 0d, 0d)
            };
            var handle = new Line
            {
                X1 = 10.2d,
                Y1 = 10.2d,
                X2 = 14.4d,
                Y2 = 14.4d,
                Stroke = WpfTheme.Brush(UiTone.Hint),
                StrokeThickness = 1.5d,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            glyph.Children.Add(lens);
            glyph.Children.Add(handle);
            header.Children.Add(glyph);

            SolidColorBrush idle = WpfTheme.MutableBrush(UiTone.Surface);
            var close = new Border
            {
                Width = CloseDip,
                Height = CloseDip,
                CornerRadius = new CornerRadius(7d),
                Background = idle,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0d, 0d, HeaderInsetDip, 0d),
                Focusable = false,
                Cursor = Cursors.Hand
            };
            Path cross = WpfTheme.Icon(UiIcon.Close, UiTone.SecondaryText, 14d);
            cross.IsHitTestVisible = false;
            close.Child = cross;
            close.MouseEnter += delegate { WpfMotion.Tint(idle, UiTone.Control); };
            close.MouseLeave += delegate { WpfMotion.Tint(idle, UiTone.Surface); };
            close.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                e.Handled = true;
                RaiseAction(CardHit.Close);
            };
            header.Children.Add(close);

            return header;
        }

        /// <summary>
        /// A left press that no child claimed — header padding, divider, hint row or panel
        /// margins — starts the drag. The close button and card buttons mark it handled.
        /// </summary>
        private void OnSurfacePressed(object sender, MouseButtonEventArgs e)
        {
            if (e.Handled) return;
            e.Handled = true;
            RaiseAction(CardHit.Header);
        }

        private void OnWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta == 0) return;
            if (_card.ScrollBy(e.Delta > 0 ? (int)-WheelStepPx : (int)WheelStepPx)) e.Handled = true;
        }

        private void OnCardAction(CardHit hit)
        {
            RaiseAction(hit);
        }

        private void OnCardResultRendered(int generation, long timestamp)
        {
            Action<int, long> handler = ResultRendered;
            if (handler != null) handler(generation, timestamp);
        }

        private void RaiseAction(CardHit hit)
        {
            Action<CardHit> handler = ActionRequested;
            if (handler != null) handler(hit);
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            // A hidden overlay never reports a first paint and never keeps animating.
            if (!IsVisible) _card.CancelPendingPaint();
        }

        /// <summary>
        /// Scale this island really renders with. WPF does not follow per-monitor DPI inside an
        /// ElementHost, so sizing the window from the monitor DPI would clip the content or push
        /// the native query box out of the header slot.
        /// </summary>
        private double RenderScaleFor(int fallbackDpi)
        {
            PresentationSource source = PresentationSource.FromVisual(this);
            if (source != null && source.CompositionTarget != null)
            {
                double scale = source.CompositionTarget.TransformToDevice.M11;
                if (scale > 0.1 && scale < 8d) return scale;
            }
            return (fallbackDpi > 0 ? fallbackDpi : 96) / 96d;
        }

        private static int DpiFor(double scale)
        {
            int dpi = (int)Math.Round(scale * 96d);
            return dpi <= 0 ? 96 : dpi;
        }
    }
}