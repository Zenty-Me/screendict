using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ScreenDict.UI.Popup
{
    /// <summary>
    /// Compact porcelain toolbar for the in-place overlay: loading status or spinner, an
    /// original/translated segmented toggle, copy, retry on failure and close. Every element
    /// is non-focusable; pressing a control raises an action, pressing anywhere else asks the
    /// form to start its own capture drag, so the passive host never activates.
    /// </summary>
    internal sealed class InPlaceToolbarView : Grid, IInPlaceToolbar
    {
        private const double BarHeight = 34d;
        private const double Inset = 8d;
        private const double Gap = 6d;
        private const double ButtonSide = 24d;
        private const double StatusSlot = 96d;
        private const double MessageMaxWidth = 220d;

        private readonly Border _bar;
        private readonly StackPanel _row;
        private readonly StackPanel _loading;
        private readonly Path _spinner;
        private readonly StackPanel _message;
        private readonly TextBlock _messageText;
        private readonly Border _toggle;
        private readonly Border _originalCell;
        private readonly Border _translatedCell;
        private readonly TextBlock _originalLabel;
        private readonly TextBlock _translatedLabel;
        private readonly SolidColorBrush _originalFill;
        private readonly SolidColorBrush _translatedFill;
        private readonly Border _copyButton;
        private readonly Path _copyIcon;
        private readonly SolidColorBrush _copyFill;
        private readonly Border _retryButton;
        private readonly TextBlock _retryLabel;
        private readonly SolidColorBrush _retryFill;
        private readonly TextBlock _status;
        private readonly Border _closeButton;
        private readonly SolidColorBrush _closeFill;
        private readonly SolidColorBrush _borderBrush;

        private bool _originalActive = true;
        private bool _translatedActive;
        private bool _retryEnabled;

        internal InPlaceToolbarView()
        {
            Focusable = false;

            _originalFill = WpfTheme.MutableBrush(UiTone.SecondarySurface);
            _translatedFill = WpfTheme.MutableBrush(UiTone.SecondarySurface);
            _copyFill = WpfTheme.MutableBrush(UiTone.SecondarySurface);
            _retryFill = WpfTheme.MutableBrush(UiTone.AccentSoft);
            _closeFill = WpfTheme.MutableBrush(UiTone.SecondarySurface);
            _borderBrush = WpfTheme.MutableBrush(UiTone.Border);

            _originalLabel = Caption("原文");
            _originalCell = SegmentCell(_originalLabel, _originalFill);
            _translatedLabel = Caption("译文");
            _translatedCell = SegmentCell(_translatedLabel, _translatedFill);

            _toggle = new Border
            {
                Background = WpfTheme.Brush(UiTone.Control),
                CornerRadius = new CornerRadius(7d),
                Padding = new Thickness(2d),
                Height = ButtonSide,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0d, 0d, Gap, 0d),
                Focusable = false,
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { _originalCell, _translatedCell }
                }
            };

            _spinner = CreateSpinner();
            TextBlock loadingLabel = Caption("正在翻译…");
            loadingLabel.Foreground = WpfTheme.Brush(UiTone.SecondaryText);
            loadingLabel.Margin = new Thickness(7d, 0d, 0d, 0d);
            _loading = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0d, 0d, Gap, 0d),
                Children = { _spinner, loadingLabel }
            };

            _messageText = Caption(string.Empty);
            _messageText.Foreground = WpfTheme.Brush(UiTone.Error);
            _messageText.MaxWidth = MessageMaxWidth;
            _messageText.TextTrimming = TextTrimming.CharacterEllipsis;
            var dot = new Ellipse
            {
                Width = 6d,
                Height = 6d,
                Fill = WpfTheme.Brush(UiTone.Error),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0d, 0d, 7d, 0d)
            };
            _message = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0d, 0d, 8d, 0d),
                Children = { dot, _messageText }
            };

            // Design units are 24 wide; a 17 DIP render keeps the stroke near 1.3 DIP.
            _copyIcon = WpfTheme.Icon(UiIcon.Copy, UiTone.SecondaryText, 17d);
            _copyButton = IconButton(_copyIcon, _copyFill);

            _status = Caption(string.Empty);
            _status.Width = StatusSlot;
            _status.TextAlignment = TextAlignment.Center;
            _status.TextTrimming = TextTrimming.CharacterEllipsis;
            _status.Foreground = WpfTheme.Brush(UiTone.Accent);
            _status.Margin = new Thickness(0d, 0d, Gap, 0d);

            _retryLabel = Caption("重试");
            _retryLabel.Foreground = WpfTheme.Brush(UiTone.Accent);
            _retryButton = new Border
            {
                Background = _retryFill,
                CornerRadius = new CornerRadius(7d),
                Padding = new Thickness(9d, 0d, 9d, 0d),
                Height = ButtonSide,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0d, 0d, Gap, 0d),
                Focusable = false,
                Cursor = Cursors.Hand,
                Child = _retryLabel
            };

            _closeButton = IconButton(WpfTheme.Icon(UiIcon.Close, UiTone.SecondaryText, 18d), _closeFill);

            _row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(Inset, 0d, Inset, 0d),
                Children = { _loading, _message, _toggle, _copyButton, _status, _retryButton, _closeButton }
            };

            _bar = new Border
            {
                Background = WpfTheme.Brush(UiTone.SecondarySurface),
                BorderBrush = _borderBrush,
                BorderThickness = new Thickness(1d),
                CornerRadius = new CornerRadius(9d),
                Focusable = false,
                Child = _row
            };

            Children.Add(_bar);

            _originalCell.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                Press(e, InPlaceToolbarAction.Original, true);
            };
            _translatedCell.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                Press(e, InPlaceToolbarAction.Translated, true);
            };
            _copyButton.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                Press(e, InPlaceToolbarAction.Copy, true);
            };
            _retryButton.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                Press(e, InPlaceToolbarAction.Retry, _retryEnabled);
            };
            _closeButton.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                Press(e, InPlaceToolbarAction.Close, true);
            };

            _originalCell.MouseEnter += delegate
            {
                if (!_originalActive) WpfMotion.Tint(_originalFill, UiTone.Control);
            };
            _originalCell.MouseLeave += delegate
            {
                if (!_originalActive) WpfMotion.Tint(_originalFill, UiTone.SecondarySurface);
            };
            _translatedCell.MouseEnter += delegate
            {
                if (!_translatedActive) WpfMotion.Tint(_translatedFill, UiTone.Control);
            };
            _translatedCell.MouseLeave += delegate
            {
                if (!_translatedActive) WpfMotion.Tint(_translatedFill, UiTone.SecondarySurface);
            };
            _copyButton.MouseEnter += delegate { WpfMotion.Tint(_copyFill, UiTone.Control); };
            _copyButton.MouseLeave += delegate { WpfMotion.Tint(_copyFill, UiTone.SecondarySurface); };
            _closeButton.MouseEnter += delegate { WpfMotion.Tint(_closeFill, UiTone.Control); };
            _closeButton.MouseLeave += delegate { WpfMotion.Tint(_closeFill, UiTone.SecondarySurface); };
            _retryButton.MouseEnter += delegate
            {
                if (_retryEnabled) WpfMotion.Tint(_retryFill, UiTone.Control);
            };
            _retryButton.MouseLeave += delegate
            {
                if (_retryEnabled) WpfMotion.Tint(_retryFill, UiTone.AccentSoft);
            };

            // Any press that no control handled becomes the form's capture drag.
            MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                e.Handled = true;
                Action handler = DragRequested;
                if (handler != null) handler();
            };
        }

        public event Action<int> ActionRequested;

        public event Action DragRequested;

        /// <summary>Width the bar wants for the current state, in DIP, rounded up.</summary>
        public double MeasureWidthDip()
        {
            Measure(new Size(double.PositiveInfinity, BarHeight));
            return Math.Ceiling(DesiredSize.Width);
        }

        public void Render(InPlaceToolbarState state)
        {
            bool loading = state.Mode == InPlaceToolbarMode.Loading;
            bool translated = state.Mode == InPlaceToolbarMode.Translated;
            bool error = state.Mode == InPlaceToolbarMode.Error;

            _loading.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            _message.Visibility = error ? Visibility.Visible : Visibility.Collapsed;
            _toggle.Visibility = translated ? Visibility.Visible : Visibility.Collapsed;
            _copyButton.Visibility = translated ? Visibility.Visible : Visibility.Collapsed;
            _status.Visibility = translated ? Visibility.Visible : Visibility.Collapsed;
            _retryButton.Visibility = error && state.CanRetry ? Visibility.Visible : Visibility.Collapsed;

            _messageText.Text = state.Label ?? string.Empty;
            _status.Text = state.Status ?? string.Empty;

            SetSegment(_originalCell, _originalLabel, _originalFill, !state.ShowTranslated);
            SetSegment(_translatedCell, _translatedLabel, _translatedFill, state.ShowTranslated);

            bool canCopy = translated && state.HasCopyText;
            _copyButton.IsHitTestVisible = canCopy;
            _copyIcon.Stroke = WpfTheme.Brush(canCopy ? UiTone.SecondaryText : UiTone.Hint);

            _retryEnabled = error && state.CanRetry && !state.RetrySubmitted;
            _retryLabel.Foreground = WpfTheme.Brush(_retryEnabled ? UiTone.Accent : UiTone.Hint);
            _retryFill.Color = WpfTheme.WpfColor(_retryEnabled ? UiTone.AccentSoft : UiTone.SecondarySurface);

            var border = state.Border;
            _borderBrush.Color = Color.FromArgb(border.A, border.R, border.G, border.B);

            WpfMotion.SetSpinning(_spinner, loading);
        }

        /// <summary>Stops the spinner clock; called when the overlay hides.</summary>
        public void StopAnimations()
        {
            WpfMotion.SetSpinning(_spinner, false);
        }

        public void Dispose()
        {
            StopAnimations();
            _bar.Child = null;
            Children.Clear();
        }

        private void Press(MouseButtonEventArgs e, int action, bool enabled)
        {
            e.Handled = true;
            if (!enabled) return;
            Action<int> handler = ActionRequested;
            if (handler != null) handler(action);
        }

        private void SetSegment(Border cell, TextBlock label, SolidColorBrush fill, bool active)
        {
            if (cell == _originalCell) _originalActive = active;
            else _translatedActive = active;

            // Active state switches instantly: the image beside it must stay bit-identical.
            fill.Color = WpfTheme.WpfColor(active ? UiTone.AccentSoft : UiTone.SecondarySurface);
            label.Foreground = WpfTheme.Brush(active ? UiTone.Accent : UiTone.SecondaryText);
        }

        private static TextBlock Caption(string text)
        {
            TextBlock block = WpfTheme.Text(text, UiText.Caption);
            block.TextWrapping = TextWrapping.NoWrap;
            block.VerticalAlignment = VerticalAlignment.Center;
            block.Focusable = false;
            return block;
        }

        private static Border SegmentCell(TextBlock label, SolidColorBrush fill)
        {
            return new Border
            {
                Background = fill,
                CornerRadius = new CornerRadius(5d),
                Padding = new Thickness(9d, 0d, 9d, 0d),
                Height = ButtonSide - 4d,
                Focusable = false,
                Cursor = Cursors.Hand,
                Child = label
            };
        }

        private static Border IconButton(Path icon, SolidColorBrush fill)
        {
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.VerticalAlignment = VerticalAlignment.Center;
            return new Border
            {
                Background = fill,
                CornerRadius = new CornerRadius(6d),
                Width = ButtonSide,
                Height = ButtonSide,
                VerticalAlignment = VerticalAlignment.Center,
                Focusable = false,
                Cursor = Cursors.Hand,
                Child = icon
            };
        }

        /// <summary>Open three-quarter ring; WpfMotion rotates it while loading.</summary>
        private static Path CreateSpinner()
        {
            var geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                const double cx = 6d;
                const double cy = 6d;
                const double radius = 4.8d;
                context.BeginFigure(new Point(cx, cy - radius), false, false);
                context.ArcTo(new Point(cx + radius, cy), new Size(radius, radius), 0d, false,
                    SweepDirection.Clockwise, true, false);
                context.ArcTo(new Point(cx, cy + radius), new Size(radius, radius), 0d, false,
                    SweepDirection.Clockwise, true, false);
                context.ArcTo(new Point(cx - radius, cy), new Size(radius, radius), 0d, false,
                    SweepDirection.Clockwise, true, false);
            }
            geometry.Freeze();

            var path = new Path
            {
                Data = geometry,
                Width = 12d,
                Height = 12d,
                Stretch = Stretch.None,
                Stroke = WpfTheme.Brush(UiTone.Accent),
                StrokeThickness = 1.7d,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                VerticalAlignment = VerticalAlignment.Center,
                Focusable = false
            };
            return path;
        }
    }
}