using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScreenDict.UI.Popup;
using WinForms = System.Windows.Forms;

namespace ScreenDict.App
{
    /// <summary>
    /// WPF visual tree for <see cref="HotkeyDialog"/>. Everything here is created on first
    /// handle creation through the dialog's no-inline factory, so normal startup never loads
    /// PresentationFramework.
    /// </summary>
    internal sealed class HotkeyDialogView : Grid, IHotkeyDialogView
    {
        private const double PanelWidth = 520d;
        private const double RowHeight = 66d;
        private const double BandHeight = 44d;

        private const int VkTab = 0x09;
        private const int VkEnter = 0x0D;
        private const int VkEscape = 0x1B;
        private const int VkSpace = 0x20;

        private const string RecordingPlaceholder = "按下组合键…";
        private const string CaptureCaption = "截屏翻译快捷键";
        private const string QuickCaption = "快捷查词框快捷键";
        private const string Intro =
            "点击下方快捷键开始录制，组合键需包含 Ctrl、Alt 或 Shift。Tab 切换，Enter 保存，Esc 取消。";

        private static readonly FontFamily ChordFont = new FontFamily("Segoe UI");
        private static readonly SolidColorBrush RecordingRingBrush = Frozen(WpfTheme.WpfColor(UiTone.Accent));
        private static readonly SolidColorBrush ErrorBandBrush =
            Frozen(System.Windows.Media.Color.FromArgb(0x14, 0xFF, 0x3B, 0x30));
        private static readonly SolidColorBrush WarningBandBrush =
            Frozen(System.Windows.Media.Color.FromArgb(0x1F, 0xFF, 0x9F, 0x0A));
        private static readonly SolidColorBrush TransparentBrush = Frozen(System.Windows.Media.Color.FromArgb(0, 0, 0, 0));

        private readonly Border _surface;
        private readonly Border _card;
        private readonly SlotRow _captureRow;
        private readonly SlotRow _quickRow;
        private readonly Border _separator;
        private readonly Border _statusBand;
        private readonly TextBlock _statusText;
        private readonly Button _restoreButton;
        private readonly Button _cancelButton;
        private readonly Button _saveButton;

        private bool _busy;
        private bool _legacy;
        private bool _disposed;

        public HotkeyDialogView()
        {
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            Focusable = false;
            Background = WpfTheme.Brush(UiTone.SecondarySurface);
            KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);

            _captureRow = new SlotRow(this, 0, CaptureCaption);
            _quickRow = new SlotRow(this, 1, QuickCaption);
            _separator = new Border
            {
                Height = 1d,
                Background = WpfTheme.Brush(UiTone.Border),
                Margin = new Thickness(18d, 0d, 18d, 0d)
            };

            var rows = new StackPanel();
            rows.Children.Add(_captureRow);
            rows.Children.Add(_separator);
            rows.Children.Add(_quickRow);

            _card = new Border
            {
                CornerRadius = new CornerRadius(12d),
                Background = WpfTheme.Brush(UiTone.Surface),
                BorderBrush = WpfTheme.Brush(UiTone.Border),
                BorderThickness = new Thickness(1d),
                Child = rows
            };

            TextBlock intro = WpfTheme.Text(Intro, UiText.Caption);
            intro.Foreground = WpfTheme.Brush(UiTone.SecondaryText);
            intro.Margin = new Thickness(2d, 0d, 2d, 10d);

            _statusText = WpfTheme.Text(string.Empty, UiText.Caption);
            _statusText.VerticalAlignment = VerticalAlignment.Center;
            _statusText.TextWrapping = TextWrapping.Wrap;
            _statusText.Foreground = WpfTheme.Brush(UiTone.SecondaryText);

            _statusBand = new Border
            {
                Height = BandHeight,
                CornerRadius = new CornerRadius(8d),
                Padding = new Thickness(18d, 0d, 18d, 0d),
                Margin = new Thickness(0d, 10d, 0d, 0d),
                Background = TransparentBrush,
                ClipToBounds = true,
                Child = _statusText
            };

            _restoreButton = CreateActionButton("恢复默认", false, 0d);
            _restoreButton.Background = TransparentBrush;
            _restoreButton.BorderThickness = new Thickness(0d);
            _restoreButton.Padding = new Thickness(10d, 0d, 10d, 0d);
            var restoreText = (TextBlock)_restoreButton.Content;
            restoreText.Foreground = WpfTheme.Brush(UiTone.Accent);
            _restoreButton.HorizontalAlignment = HorizontalAlignment.Left;
            _restoreButton.Click += delegate { OnRestoreRequested(); };

            _cancelButton = CreateActionButton("取消", false, 88d);
            _cancelButton.Margin = new Thickness(0d, 0d, 8d, 0d);
            _cancelButton.Click += delegate { Raise(CancelRequested); };

            _saveButton = CreateActionButton("保存", true, 88d);
            _saveButton.Click += delegate { Raise(SaveRequested); };

            var actions = new Grid { Margin = new Thickness(0d, 14d, 0d, 0d) };
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_restoreButton, 0);
            Grid.SetColumn(_cancelButton, 2);
            Grid.SetColumn(_saveButton, 3);
            actions.Children.Add(_restoreButton);
            actions.Children.Add(_cancelButton);
            actions.Children.Add(_saveButton);

            var panel = new StackPanel
            {
                Width = PanelWidth,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
            panel.Children.Add(intro);
            panel.Children.Add(_card);
            panel.Children.Add(_statusBand);
            panel.Children.Add(actions);

            _surface = new Border
            {
                Padding = new Thickness(20d),
                Background = WpfTheme.Brush(UiTone.SecondarySurface),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Child = panel
            };
            Children.Add(_surface);

            _captureRow.Activated += OnRowActivated;
            _quickRow.Activated += OnRowActivated;
            _captureRow.FocusLost += OnRowFocusLost;
            _quickRow.FocusLost += OnRowFocusLost;

            Loaded += OnLoaded;
            PreviewKeyDown += OnPreviewKeyDown;

            Host = WpfChrome.CreateHost(this, false);
        }

        public WinForms.Control Host { get; private set; }

        public bool HasKeyboardFocus
        {
            get { return IsKeyboardFocusWithin; }
        }

        public event Action<int> SlotActivated;
        public event Action<int> SlotFocusLost;
        public event Action RestoreRequested;
        public event Action SaveRequested;
        public event Action CancelRequested;
        public event Action EscapeRequested;
        public event Action<HotkeyChord> ChordEntered;

        // ------------------------------------------------------------------ measurements

        public System.Drawing.Size MeasurePixels(int dpi)
        {
            _surface.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size desired = _surface.DesiredSize;
            double scale = RenderScale(dpi);
            return new System.Drawing.Size(
                (int)Math.Ceiling(desired.Width * scale),
                (int)Math.Ceiling(desired.Height * scale));
        }

        /// <summary>
        /// Scale this island really renders with. WPF does not follow per-monitor DPI inside an
        /// ElementHost, so sizing the window from the monitor DPI would clip the content.
        /// </summary>
        private double RenderScale(int dpi)
        {
            PresentationSource source = PresentationSource.FromVisual(this);
            if (source != null && source.CompositionTarget != null)
            {
                double scale = source.CompositionTarget.TransformToDevice.M11;
                if (scale > 0.1 && scale < 8d) return scale;
            }
            return (dpi > 0 ? dpi : 96) / 96d;
        }

        // ------------------------------------------------------------------ content

        public void SetChords(string captureChord, string captureHint, string quickChord, string quickHint, bool legacy)
        {
            _captureRow.SetContent(CaptureCaption, captureHint, captureChord);
            _quickRow.SetContent(QuickCaption, quickHint, quickChord);

            if (_legacy == legacy) return;
            _legacy = legacy;
            _quickRow.Visibility = legacy ? Visibility.Collapsed : Visibility.Visible;
            _separator.Visibility = legacy ? Visibility.Collapsed : Visibility.Visible;
            _captureRow.SetCornerRadius(legacy ? new CornerRadius(11d) : new CornerRadius(11d, 11d, 0d, 0d));
        }

        public void SetRecording(int slot)
        {
            _captureRow.SetRecording(slot == 0);
            _quickRow.SetRecording(slot == 1);
        }

        public void FocusSlot(int slot)
        {
            SlotRow row = slot == 1 ? _quickRow : _captureRow;
            if (!row.IsVisible) row = _captureRow;

            WinForms.Control host = Host;
            // host.Focus() would pull WPF focus out of the rows and read as a recording cancel.
            if (host != null && host.IsHandleCreated && !host.IsDisposed && !IsKeyboardFocusWithin) host.Focus();
            row.Focus();
        }

        public void SetStatus(string text, HotkeyDialogTone tone)
        {
            _statusText.Text = text ?? string.Empty;
            _statusBand.ToolTip = text;

            switch (tone)
            {
                case HotkeyDialogTone.Error:
                    _statusBand.Background = ErrorBandBrush;
                    _statusText.Foreground = WpfTheme.Brush(UiTone.Error);
                    break;
                case HotkeyDialogTone.Warning:
                    _statusBand.Background = WarningBandBrush;
                    _statusText.Foreground = WpfTheme.Brush(UiTone.Star);
                    break;
                default:
                    _statusBand.Background = TransparentBrush;
                    _statusText.Foreground = WpfTheme.Brush(UiTone.SecondaryText);
                    break;
            }
        }

        public void SetBusy(bool busy)
        {
            _busy = busy;
            _captureRow.IsEnabled = !busy;
            _quickRow.IsEnabled = !busy;
            _restoreButton.IsEnabled = !busy;
            _cancelButton.IsEnabled = !busy;
            _saveButton.IsEnabled = !busy;
            if (!busy) FocusSlot(0);
        }

        public void ApplyCorners(IntPtr hwnd)
        {
            WpfChrome.TryApplyCorners(hwnd);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Loaded -= OnLoaded;
            PreviewKeyDown -= OnPreviewKeyDown;
            _captureRow.Activated -= OnRowActivated;
            _quickRow.Activated -= OnRowActivated;
            _captureRow.FocusLost -= OnRowFocusLost;
            _quickRow.FocusLost -= OnRowFocusLost;

            _surface.BeginAnimation(UIElement.OpacityProperty, null);
            _surface.RenderTransform = null;
            Children.Clear();
        }

        // ------------------------------------------------------------------ keyboard

        /// <summary>
        /// Semantic key routing, shared by the real key handler and the out-of-repo harness.
        /// Returns true when the key was consumed by the dialog.
        /// </summary>
        internal bool HandleKey(int virtualKey, int modifiers)
        {
            if (_busy) return true;
            if (virtualKey <= 0) return false;

            int mods = modifiers & (HotkeyWindow.ModControl | HotkeyWindow.ModAlt | HotkeyWindow.ModShift | HotkeyWindow.ModWin);

            if (virtualKey == VkEscape)
            {
                Raise(EscapeRequested);
                return true;
            }

            if (virtualKey == VkEnter && mods == 0)
            {
                Raise(SaveRequested);
                return true;
            }

            if (!_captureRow.IsRecording && !_quickRow.IsRecording) return false;

            // Modifiers alone are not a chord; wait for the real key.
            if (HotkeyChord.IsModifierKey(virtualKey)) return true;

            // Plain Tab moves focus and plain Space re-activates the focused row (stops recording).
            if (virtualKey == VkTab && mods == 0) return false;
            if (virtualKey == VkSpace && mods == 0) return false;

            var handler = ChordEntered;
            if (handler != null) handler(new HotkeyChord(mods, virtualKey));
            return true;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            int virtualKey = KeyInterop.VirtualKeyFromKey(key);
            int modifiers = 0;
            ModifierKeys keys = Keyboard.Modifiers;
            if ((keys & ModifierKeys.Control) != 0) modifiers |= HotkeyWindow.ModControl;
            if ((keys & ModifierKeys.Alt) != 0) modifiers |= HotkeyWindow.ModAlt;
            if ((keys & ModifierKeys.Shift) != 0) modifiers |= HotkeyWindow.ModShift;
            if ((keys & ModifierKeys.Windows) != 0) modifiers |= HotkeyWindow.ModWin;

            if (HandleKey(virtualKey, modifiers)) e.Handled = true;
        }

        private void OnRowActivated(int slot)
        {
            var handler = SlotActivated;
            if (handler != null) handler(slot);
        }

        private void OnRowFocusLost(int slot)
        {
            var handler = SlotFocusLost;
            if (handler != null) handler(slot);
        }

        private void OnRestoreRequested()
        {
            if (_busy) return;
            Raise(RestoreRequested);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            WpfMotion.Enter(_surface);
        }

        private void Raise(Action handler)
        {
            if (handler != null) handler();
        }

        // ------------------------------------------------------------------ construction helpers

        private static Button CreateActionButton(string text, bool primary, double minWidth)
        {
            TextBlock label = WpfTheme.Text(text, UiText.Body);
            label.Foreground = primary ? Brushes.White : WpfTheme.Brush(UiTone.Text);

            var button = new Button
            {
                Content = label,
                Height = 36d,
                MinWidth = minWidth,
                Padding = new Thickness(16d, 0d, 16d, 0d),
                BorderThickness = new Thickness(1d),
                BorderBrush = primary ? TransparentBrush : WpfTheme.Brush(UiTone.Border),
                Background = WpfTheme.MutableBrush(primary ? UiTone.Accent : UiTone.Control),
                Cursor = Cursors.Hand,
                FocusVisualStyle = null,
                Template = ChromeTemplate(typeof(Button), new CornerRadius(8d), false, false)
            };

            if (primary)
            {
                button.MouseEnter += delegate { WpfMotion.Tint((SolidColorBrush)button.Background, UiTone.Hover); };
                button.MouseLeave += delegate { WpfMotion.Tint((SolidColorBrush)button.Background, UiTone.Accent); };
            }
            else
            {
                var idle = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF2, 0xF4, 0xF7));
                var hover = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE9, 0xEC, 0xF1));
                button.MouseEnter += delegate { button.Background = hover; };
                button.MouseLeave += delegate { button.Background = idle; };
            }

            return button;
        }

        private static ControlTemplate ChromeTemplate(Type targetType, CornerRadius radius, bool stretchContent, bool withRing)
        {
            var surface = new FrameworkElementFactory(typeof(Border), "Surface");
            surface.SetValue(Border.CornerRadiusProperty, radius);
            surface.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            surface.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            surface.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));

            var content = new FrameworkElementFactory(typeof(ContentPresenter), "Content");
            content.SetValue(FrameworkElement.MarginProperty, new TemplateBindingExtension(Control.PaddingProperty));
            content.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
            content.SetValue(ContentPresenter.ContentTemplateProperty, new TemplateBindingExtension(ContentControl.ContentTemplateProperty));
            content.SetValue(FrameworkElement.HorizontalAlignmentProperty,
                stretchContent ? HorizontalAlignment.Stretch : HorizontalAlignment.Center);
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

            var grid = new FrameworkElementFactory(typeof(Grid));
            grid.AppendChild(surface);
            grid.AppendChild(content);

            if (withRing)
            {
                var ring = new FrameworkElementFactory(typeof(Border), "Ring");
                ring.SetValue(Border.CornerRadiusProperty, radius);
                ring.SetValue(Border.BackgroundProperty, TransparentBrush);
                ring.SetValue(Border.BorderBrushProperty, TransparentBrush);
                ring.SetValue(Border.BorderThicknessProperty, new Thickness(2d));
                ring.SetValue(UIElement.IsHitTestVisibleProperty, false);
                grid.AppendChild(ring);
            }

            var template = new ControlTemplate(targetType) { VisualTree = grid };
            var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45d));
            template.Triggers.Add(disabled);
            return template;
        }

        private static SolidColorBrush Frozen(System.Windows.Media.Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        // ------------------------------------------------------------------ row

        /// <summary>
        /// One hotkey row: a focusable button so Tab/Space work naturally, with a fixed-height
        /// surface, a hover tint, and a 2 DIP ring showing recording and keyboard focus.
        /// </summary>
        private sealed class SlotRow : Button
        {
            private static readonly SolidColorBrush ChordIdleBrush = WpfTheme.Brush(UiTone.Text);
            private static readonly SolidColorBrush ChordRecordingBrush = WpfTheme.Brush(UiTone.Accent);

            private readonly int _slot;
            private readonly HotkeyDialogView _owner;
            private readonly SolidColorBrush _background;
            private TextBlock _captionText;
            private TextBlock _hintText;
            private TextBlock _chordText;
            private readonly Thickness _padding = new Thickness(18d, 0d, 18d, 0d);

            private Border _ring;
            private string _caption;
            private string _chord = string.Empty;
            private bool _recording;

            internal SlotRow(HotkeyDialogView owner, int slot, string caption)
            {
                _owner = owner;
                _slot = slot;
                _caption = caption;
                Height = RowHeight;
                Padding = _padding;
                HorizontalContentAlignment = HorizontalAlignment.Stretch;
                VerticalContentAlignment = VerticalAlignment.Center;
                Cursor = Cursors.Hand;
                FocusVisualStyle = null;
                Focusable = true;
                _background = WpfTheme.MutableBrush(UiTone.Surface);
                Background = _background;
                BorderThickness = new Thickness(0d);
                Template = ChromeTemplate(typeof(SlotRow), new CornerRadius(11d, 11d, 0d, 0d), true, true);
                BuildContent();
                AutomationProperties.SetName(this, caption);

                Click += delegate
                {
                    var handler = Activated;
                    if (handler != null) handler(_slot);
                };
                MouseEnter += delegate { UpdateBackground(); };
                MouseLeave += delegate { UpdateBackground(); };
                GotKeyboardFocus += delegate { UpdateBackground(); UpdateRing(); };
                LostKeyboardFocus += delegate
                {
                    UpdateBackground();
                    UpdateRing();
                    // Focus moving inside the dialog (e.g. to the other row or to Save) must not
                    // cancel recording; only focus leaving the view does.
                    if (_owner != null && _owner.IsKeyboardFocusWithin) return;
                    var handler = FocusLost;
                    if (handler != null) handler(_slot);
                };
            }

            internal event Action<int> Activated;
            internal event Action<int> FocusLost;

            internal bool IsRecording
            {
                get { return _recording; }
            }

            internal void SetContent(string caption, string hint, string chord)
            {
                _caption = caption;
                _chord = chord ?? string.Empty;
                _captionText.Text = caption;
                _hintText.Text = hint ?? string.Empty;
                _hintText.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
                if (!_recording) _chordText.Text = _chord;
                AutomationProperties.SetName(this, caption);
            }

            internal void SetRecording(bool recording)
            {
                _recording = recording;
                UpdateBackground();
                UpdateRing();
                _chordText.Text = recording ? RecordingPlaceholder : _chord;
                _chordText.Foreground = recording ? ChordRecordingBrush : ChordIdleBrush;
            }

            // Keyboard focus reads as the same quiet tint as hover; the accent ring means recording.
            private void UpdateBackground()
            {
                WpfMotion.Tint(_background, _recording
                    ? UiTone.AccentSoft
                    : (IsMouseOver || IsKeyboardFocused ? UiTone.Control : UiTone.Surface));
            }

            internal void SetCornerRadius(CornerRadius radius)
            {
                Template = ChromeTemplate(typeof(SlotRow), radius, true, true);
            }

            public override void OnApplyTemplate()
            {
                base.OnApplyTemplate();
                _ring = GetTemplateChild("Ring") as Border;
                UpdateRing();
            }

            private void BuildContent()
            {
                _captionText = WpfTheme.Text(_caption, UiText.Body);
                _captionText.Foreground = WpfTheme.Brush(UiTone.Text);
                _captionText.TextWrapping = TextWrapping.NoWrap;
                _captionText.TextTrimming = TextTrimming.CharacterEllipsis;

                _hintText = WpfTheme.Text(string.Empty, UiText.Caption);
                _hintText.Foreground = WpfTheme.Brush(UiTone.Hint);
                _hintText.Margin = new Thickness(0d, 3d, 0d, 0d);
                _hintText.TextWrapping = TextWrapping.NoWrap;
                _hintText.TextTrimming = TextTrimming.CharacterEllipsis;

                var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(_captionText);
                left.Children.Add(_hintText);

                _chordText = new TextBlock
                {
                    FontFamily = ChordFont,
                    FontSize = 20d,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ChordIdleBrush,
                    Margin = new Thickness(16d, 0d, 0d, 0d),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap
                };
                TextOptions.SetTextFormattingMode(_chordText, TextFormattingMode.Display);

                var content = new Grid();
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(left, 0);
                Grid.SetColumn(_chordText, 1);
                content.Children.Add(left);
                content.Children.Add(_chordText);

                Content = content;
            }

            private void UpdateRing()
            {
                if (_ring == null) return;
                _ring.BorderThickness = new Thickness(2d);
                _ring.BorderBrush = _recording ? RecordingRingBrush : TransparentBrush;
            }
        }
    }
}