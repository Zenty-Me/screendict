using System;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ScreenDict.Core;

namespace ScreenDict.UI.Popup
{
    /// <summary>
    /// WPF presentation of the shared lookup card. <see cref="LookupCardRenderer"/> owns the
    /// state (and keeps its GDI+ painter until the hosts switch over); this view only reads it
    /// and reports user intent through <see cref="ActionRequested"/>.
    /// </summary>
    internal sealed class WpfLookupCard : Grid, IDisposable
    {
        private const double PadDip = 16d;
        private const double FooterDip = 30d;
        private const double SurfaceBorderDip = 2d;
        private const double MaxHeightDip = 480d;
        private const double MinHeightDip = 100d;
        private const double ButtonDip = 28d;
        private const double ButtonGapDip = 4d;
        private const double SectionGapDip = 8d;
        private const double BodyBottomDip = 12d;
        private const double ScrollBarWidthDip = 8d;
        private const double ScrollerRightMarginDip = 6d;
        private const double BodyRightMarginDip = 10d;

        /// <summary>One wheel notch moves the content 40 physical pixels, like the GDI card.</summary>
        private const double WheelStepPx = 40d;

        private readonly LookupCardRenderer _card;

        private Border _surface;
        private Grid _header;
        private ScrollViewer _scroller;
        private StackPanel _body;
        private Border _footer;
        private TextBlock _footerText;
        private Border _badgePill;
        private TextBlock _badgeText;
        private Path _starIcon;
        private FrameworkElement _spinner;

        private static Style _scrollBarStyle;

        private string _contentKey = "";
        private int _armedGeneration = -1;
        private int _renderGeneration = -1;
        private int _pendingGeneration = -1;
        private int _reportedGeneration = -1;
        private DispatcherOperation _pendingPaint;
        private double _scale = 1d;
        private double _scrollTarget;
        private bool _canScroll;
        // A target handed to the viewer this frame is not visible in VerticalOffset until the next
        // layout pass, so a second wheel notch must build on it instead of re-seeding from 0.
        private bool _scrollPending;
        private bool _disposed;

        internal WpfLookupCard(LookupCardRenderer card)
        {
            if (card == null) throw new ArgumentNullException("card");
            _card = card;
            Background = Brushes.Transparent;
            Focusable = false;
            Loaded += OnLoaded;
            IsVisibleChanged += OnIsVisibleChanged;
            PreviewMouseWheel += OnMouseWheel;
        }

        /// <summary>
        /// Raised on a non-action press anywhere on the card (the host starts a drag) or on an
        /// action button press.
        /// </summary>
        internal event Action<CardHit> ActionRequested;

        /// <summary>
        /// Raised once per generation, after the frame that painted it, and only while the card
        /// is visible and connected to a presentation source.
        /// </summary>
        internal event Action<int, long> ResultRendered;

        internal bool CanScroll
        {
            get { return _scroller != null && (_scroller.ScrollableHeight > 0.5d || _canScroll); }
        }

        /// <summary>Rebuilds the visual tree for the current card state; chrome changes update in place.</summary>
        internal void Refresh(int generation, bool finalResult)
        {
            if (_disposed) return;
            InvalidatePendingPaint();
            _renderGeneration = -1;
            EnsureContent();

            if (finalResult && generation >= 0)
            {
                // Arm the report and force a real render pass; the callback is only queued from
                // OnRender, so a card that never painted can never claim a first paint.
                _armedGeneration = generation;
                InvalidateVisual();
            }
            else
            {
                _armedGeneration = -1;
            }
        }

        /// <summary>
        /// Pushes saved state, status message and badge into the live tree. Unlike
        /// <see cref="Refresh"/> this keeps the armed generation and any pending paint report,
        /// so a status change never steals the first-paint timing of the result being shown.
        /// </summary>
        internal void SyncChrome()
        {
            if (_disposed || _surface == null) return;
            UpdateChrome();
        }

        /// <summary>
        /// Drops the visual tree and stops its animations. The warm-up probe uses this so its
        /// throwaway loading card leaves no animation clock or visuals alive behind it.
        /// </summary>
        internal void ClearVisual()
        {
            if (_disposed) return;
            DropVisual();
        }

        /// <summary>
        /// Lays the card out in device independent pixels and returns the physical size the host
        /// needs for its window. Call after <see cref="Refresh"/>; the result is deterministic for
        /// the same state, so collapse returns exactly the compact size again.
        /// </summary>
        internal System.Drawing.Size MeasurePixels(int dpi, int widthPx, int maxHeightPx)
        {
            if (_disposed || _card.Mode == LookupCardMode.None) return System.Drawing.Size.Empty;

            EnsureContent();

            double scale = dpi <= 0 ? 1d : dpi / 96d;
            if (scale < 0.5d) scale = 0.5d;
            _scale = scale;

            double availableWidth = Math.Max(200d, widthPx / scale);
            double widthDip = Math.Min(DesiredWidthDip(), availableWidth);
            if (widthDip < 220d) widthDip = Math.Min(220d, availableWidth);

            double maxHeightDip = Math.Min(maxHeightPx / scale, MaxHeightDip);
            if (maxHeightDip < MinHeightDip) maxHeightDip = MinHeightDip;

            double innerWidthDip = Math.Max(0d, widthDip - SurfaceBorderDip);
            _header.Measure(new Size(innerWidthDip, double.PositiveInfinity));
            double headerHeight = _header.DesiredSize.Height;

            double bodyInsetDip = PadDip + ScrollerRightMarginDip + BodyRightMarginDip;
            _body.Measure(new Size(Math.Max(0d, innerWidthDip - bodyInsetDip), double.PositiveInfinity));
            double bodyHeight = _body.DesiredSize.Height;

            double viewport = Math.Min(bodyHeight, Math.Max(0d, maxHeightDip - headerHeight - FooterDip - SurfaceBorderDip));
            if (viewport < 0d) viewport = 0d;
            _scroller.Height = viewport;
            _canScroll = bodyHeight > viewport + 0.5d;

            double total = headerHeight + viewport + FooterDip + SurfaceBorderDip;
            if (Parent == null)
            {
                _surface.Measure(new Size(widthDip, total));
                Measure(new Size(widthDip, total));
                Arrange(new Rect(0d, 0d, widthDip, total));
                // The scroll extent only reaches the ScrollViewer after a real layout pass, and the
                // host asks CanScroll as soon as this returns.
                UpdateLayout();
            }
            else
            {
                // Hosted inside a parent panel (QuickLauncherView): never call Measure/Arrange
                // directly on a child behind its parent's back, or WPF skips parent invalidation
                // and clips the card to the previous height.
                Width = widthDip;
                Height = total;
            }
            ApplyScroll();

            return new System.Drawing.Size(
                (int)Math.Ceiling(widthDip * scale),
                (int)Math.Ceiling(total * scale));
        }

        /// <summary>Moves the content by a physical pixel delta; positive scrolls down.</summary>
        internal bool ScrollBy(int deltaPx)
        {
            if (_disposed || _scroller == null || deltaPx == 0) return false;

            double scale = _scale <= 0d ? 1d : _scale;
            double max = Math.Max(0d, _scroller.ScrollableHeight);
            // Scrollbar paging and thumb drags move the viewer without touching the target; re-seed
            // from the real offset so the next step is relative to what the user sees. A target
            // still pending in the viewer must not be re-seeded from the offset it has not reached.
            if (!_scrollPending && !WpfMotion.IsScrollAnimating(_scroller))
                _scrollTarget = _scroller.VerticalOffset;
            double target = _scrollTarget + deltaPx / scale;
            if (target < 0d) target = 0d;
            if (target > max) target = max;
            if (Math.Abs(target - _scrollTarget) < 0.01d) return false;

            _scrollTarget = target;
            _scrollPending = true;
            WpfMotion.ScrollTo(_scroller, target);
            return true;
        }

        /// <summary>Drops a pending paint report and stops every running card animation.</summary>
        internal void CancelPendingPaint()
        {
            _armedGeneration = -1;
            _renderGeneration = -1;
            InvalidatePendingPaint();
            StopSpinner();
            StopEnter();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Loaded -= OnLoaded;
            IsVisibleChanged -= OnIsVisibleChanged;
            PreviewMouseWheel -= OnMouseWheel;
            ActionRequested = null;
            ResultRendered = null;
            DropVisual();
        }

        private void DropVisual()
        {
            CancelPendingPaint();
            _scrollPending = false;
            Children.Clear();
            _surface = null;
            _header = null;
            _scroller = null;
            _body = null;
            _footer = null;
            _footerText = null;
            _badgePill = null;
            _badgeText = null;
            _starIcon = null;
            _contentKey = "";
        }

        // ---------------------------------------------------------------- content

        private void EnsureContent()
        {
            LookupCardMode mode = _card.Mode;
            if (mode == LookupCardMode.None) return;

            string key = BuildContentKey();
            // A loading tree whose spinner was stopped (hide / cancel) must not be reused: the
            // identical key would hand back a frozen spinner instead of a running one.
            bool staleLoading = mode == LookupCardMode.Loading && _spinner == null;
            if (!staleLoading && _surface != null &&
                string.Equals(key, _contentKey, StringComparison.Ordinal))
            {
                UpdateChrome();
                return;
            }

            _contentKey = key;
            Rebuild();
        }

        /// <summary>
        /// Everything the visual tree depends on. Saved state and the status message are
        /// deliberately absent: refreshing them must not rebuild the body or reset the scroll.
        /// </summary>
        private string BuildContentKey()
        {
            WordEntry word = _card.CurrentWord;
            string definitions = "-";
            if (word != null && word.Definitions != null)
            {
                string[] parts = new string[word.Definitions.Length];
                for (int i = 0; i < parts.Length; i++) parts[i] = word.Definitions[i] ?? "";
                definitions = string.Join("\u0002", parts);
            }

            string[] fields =
            {
                ((int)_card.Mode).ToString(),
                _card.Expanded ? "1" : "0",
                word == null ? "-" : word.GetHashCode().ToString(),
                word == null ? "" : (word.Word ?? ""),
                definitions,
                _card.Context ?? "",
                _card.SentenceOriginal ?? "",
                _card.SentenceTranslation ?? "",
                ((int)_card.Error).ToString(),
                _card.ErrorMessage ?? "",
                _card.ErrorOriginal ?? "",
                _card.SourceBadge ?? "",
                _card.LoadingMessage ?? "",
                _card.IsStale ? "1" : "0",
                _card.WordFallback ? "1" : "0",
                _card.CanRetry ? "1" : "0",
                _card.RetrySubmitted ? "1" : "0"
            };
            return string.Join("\u0001", fields);
        }

        private void Rebuild()
        {
            double restoreScroll = _card.Mode == LookupCardMode.Word && _card.Expanded ? _scrollTarget : 0d;
            StopSpinner();
            StopEnter();
            Children.Clear();

            _surface = new Border
            {
                Background = WpfTheme.Brush(UiTone.Surface),
                BorderBrush = WpfTheme.Brush(UiTone.Border),
                BorderThickness = new Thickness(1d),
                CornerRadius = new CornerRadius(10d),
                Focusable = false
            };

            var layout = new Grid();
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            _header = BuildHeader();
            _scroller = BuildScroller();
            _footer = BuildFooter();

            Grid.SetRow(_header, 0);
            Grid.SetRow(_scroller, 1);
            Grid.SetRow(_footer, 2);
            layout.Children.Add(_header);
            layout.Children.Add(_scroller);
            layout.Children.Add(_footer);

            _surface.Child = layout;
            // Every press that no action control or scrollbar part claimed starts the drag, so the
            // body and footer behave like the header instead of swallowing the press.
            _surface.MouseLeftButtonDown += OnSurfaceMouseDown;
            Children.Add(_surface);

            _scrollTarget = restoreScroll;
            UpdateChrome();
            WpfMotion.Enter(_surface);
        }

        private Grid BuildHeader()
        {
            var header = new Grid { Margin = new Thickness(PadDip, 12d, PadDip, 8d) };
            var dock = new DockPanel();
            header.Children.Add(dock);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            if (_card.Mode == LookupCardMode.Word)
            {
                buttons.Children.Add(MakeIconButton(UiIcon.Star,
                    _card.Saved ? UiTone.Star : UiTone.SecondaryText, CardHit.Save));
                buttons.Children.Add(MakeIconButton(UiIcon.Speaker, UiTone.SecondaryText, CardHit.Audio));
                buttons.Children.Add(MakeIconButton(UiIcon.Chevron, UiTone.SecondaryText, CardHit.Expand));
            }
            else if (_card.Mode == LookupCardMode.Error && _card.CanRetry && !_card.RetrySubmitted)
            {
                buttons.Children.Add(MakePrimaryButton("重试", CardHit.Retry, 58d));
            }

            buttons.Children.Add(MakeIconButton(UiIcon.Copy,
                CanCopy() ? UiTone.SecondaryText : UiTone.Hint, CardHit.Copy));
            if (_card.Host != CardHost.QuickLauncher)
            {
                buttons.Children.Add(MakeIconButton(UiIcon.Close, UiTone.SecondaryText, CardHit.Close));
            }

            DockPanel.SetDock(buttons, Dock.Right);
            dock.Children.Add(buttons);

            StackPanel pills = BuildPills();
            if (pills != null)
            {
                DockPanel.SetDock(pills, Dock.Right);
                dock.Children.Add(pills);
            }

            dock.Children.Add(BuildTitle());
            return header;
        }

        private StackPanel BuildPills()
        {
            if (_card.Mode != LookupCardMode.Word) return null;

            var pills = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0d, 3d, 6d, 0d),
                Focusable = false
            };

            // Right aligned in GDI terms, so the fallback pill sits left of the stale one.
            if (_card.WordFallback) pills.Children.Add(MakePill("已回退翻译", UiTone.Control, UiTone.SecondaryText));
            if (_card.IsStale) pills.Children.Add(MakePill("可能过期", UiTone.AccentSoft, UiTone.Accent));

            return pills.Children.Count == 0 ? null : pills;
        }

        private FrameworkElement BuildTitle()
        {
            var stack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0d, 0d, 8d, 0d),
                Focusable = false
            };

            switch (_card.Mode)
            {
                case LookupCardMode.Word:
                {
                    WordEntry word = _card.CurrentWord;
                    TextBlock heading = Line(word == null || word.Word == null ? "" : word.Word,
                        UiText.Heading, UiTone.Text, true);
                    heading.TextWrapping = TextWrapping.NoWrap;
                    heading.TextTrimming = TextTrimming.CharacterEllipsis;
                    stack.Children.Add(heading);

                    string phone = LookupCardRenderer.BuildPhoneText(word);
                    if (phone.Length > 0)
                    {
                        TextBlock phonetic = Line(phone, UiText.Phonetic, UiTone.SecondaryText, true);
                        phonetic.TextWrapping = TextWrapping.NoWrap;
                        phonetic.TextTrimming = TextTrimming.CharacterEllipsis;
                        phonetic.Margin = new Thickness(0d, 2d, 0d, 0d);
                        stack.Children.Add(phonetic);
                    }
                    break;
                }
                case LookupCardMode.Loading:
                {
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Focusable = false };
                    _spinner = MakeSpinner();
                    row.Children.Add(_spinner);

                    TextBlock message = Line(_card.LoadingMessage, UiText.Body, UiTone.Text);
                    message.TextWrapping = TextWrapping.NoWrap;
                    message.TextTrimming = TextTrimming.CharacterEllipsis;
                    message.VerticalAlignment = VerticalAlignment.Center;
                    message.Margin = new Thickness(9d, 0d, 0d, 0d);
                    row.Children.Add(message);

                    stack.Children.Add(row);
                    WpfMotion.SetSpinning(_spinner, true);
                    break;
                }
                default:
                {
                    bool error = _card.Mode == LookupCardMode.Error;
                    TextBlock title = Line(error ? "查询失败" : "句子翻译", UiText.Body,
                        error ? UiTone.Error : UiTone.Text);
                    title.FontWeight = FontWeights.SemiBold;
                    title.TextWrapping = TextWrapping.NoWrap;
                    title.TextTrimming = TextTrimming.CharacterEllipsis;
                    title.Margin = new Thickness(0d, 4d, 0d, 0d);
                    stack.Children.Add(title);
                    break;
                }
            }

            return stack;
        }

        private ScrollViewer BuildScroller()
        {
            _body = new StackPanel
            {
                Focusable = false,
                Margin = _card.Mode == LookupCardMode.Loading
                    ? new Thickness(0d)
                    : new Thickness(0d, 0d, BodyRightMarginDip, BodyBottomDip)
            };
            BuildBody();

            var scroller = new ScrollViewer
            {
                Margin = new Thickness(PadDip, 0d, ScrollerRightMarginDip, 0d),
                // Auto brings the baseline page-scroll track back, and only when the body
                // overflows; the slim template below keeps it passive instead of WPF chrome.
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                CanContentScroll = false,
                Focusable = false,
                Content = _body
            };
            scroller.Resources.Add(typeof(ScrollBar), ScrollBarStyle());
            // The passive scrollbar owns the offset once the user pages or drags; the wheel target
            // has to follow it or the next notch would jump back to a stale offset.
            scroller.PreviewMouseLeftButtonDown += delegate
            {
                WpfMotion.CancelScroll(scroller);
                _scrollPending = false;
                _scrollTarget = scroller.VerticalOffset;
            };
            scroller.ScrollChanged += delegate(object sender, ScrollChangedEventArgs e)
            {
                // An extent-only change is the rebuild whose restore ApplyScroll is about to run,
                // and a running animation already owns the target until it lands.
                if (e.VerticalChange == 0d || WpfMotion.IsScrollAnimating(scroller)) return;
                // The viewer reached the pending target, so the offset is the truth again.
                _scrollPending = false;
                _scrollTarget = scroller.VerticalOffset;
            };
            return scroller;
        }

        private void BuildBody()
        {
            switch (_card.Mode)
            {
                case LookupCardMode.Word:
                    BuildWordBody();
                    break;
                case LookupCardMode.Sentence:
                    AddSection("原文");
                    AddProse(_card.SentenceOriginal, 13.5d, 20d, UiTone.SecondaryText, new Thickness(0d));
                    AddSection("译文");
                    bool translated = !string.IsNullOrEmpty(_card.SentenceTranslation);
                    AddProse(translated ? _card.SentenceTranslation : "（无译文）", 15d, 23d,
                        translated ? UiTone.Text : UiTone.Hint, new Thickness(0d));
                    break;
                case LookupCardMode.Error:
                    string reason = string.IsNullOrEmpty(_card.ErrorMessage)
                        ? PopupForm.ErrorText(_card.Error)
                        : _card.ErrorMessage;
                    AddProse(reason, 14d, 21d, UiTone.Error, new Thickness(0d));
                    if (!string.IsNullOrEmpty(_card.ErrorOriginal))
                    {
                        AddSection("原文");
                        AddProse(_card.ErrorOriginal, 12.5d, 19d, UiTone.SecondaryText, new Thickness(0d));
                    }
                    break;
            }
        }

        private void BuildWordBody()
        {
            WordEntry word = _card.CurrentWord;
            if (word == null)
            {
                AddProse("未找到该词", 14d, 21d, UiTone.Hint, new Thickness(0d));
                return;
            }

            if (!_card.Expanded)
            {
                BuildCompactWord(word);
                return;
            }

            bool wrote = false;

            if (HasText(word.Definitions))
            {
                foreach (string definition in word.Definitions)
                {
                    if (string.IsNullOrEmpty(definition)) continue;
                    string trimmed = definition.Trim();
                    if (trimmed.Length == 0) continue;
                    AddDefinitionRow(trimmed, 6d);
                    wrote = true;
                }
            }

            if (word.Forms != null && word.Forms.Length > 0)
            {
                var labels = new System.Collections.Generic.List<string>();
                foreach (TextPair form in word.Forms)
                {
                    if (form == null || string.IsNullOrEmpty(form.Text)) continue;
                    string item = string.IsNullOrEmpty(form.Meaning)
                        ? form.Text.Trim()
                        : form.Text.Trim() + " " + form.Meaning.Trim();
                    labels.Add(item);
                }
                if (labels.Count > 0)
                {
                    AddSection("词形");
                    AddPillWrap(labels.ToArray(), UiTone.SecondaryText);
                    wrote = true;
                }
            }

            if (word.Examples != null && word.Examples.Length > 0)
            {
                bool section = false;
                foreach (TextPair example in word.Examples)
                {
                    if (example == null || string.IsNullOrEmpty(example.Text)) continue;
                    if (!section)
                    {
                        AddSection("例句");
                        section = true;
                    }
                    AddPairedItem(example.Text.Trim(), example.Meaning, 8d);
                    wrote = true;
                }
            }

            if (HasText(word.Synonyms))
            {
                AddSection("同义词");
                AddPillWrap(Filtered(word.Synonyms), UiTone.Text);
                wrote = true;
            }

            if (word.Phrases != null && word.Phrases.Length > 0)
            {
                bool section = false;
                foreach (TextPair phrase in word.Phrases)
                {
                    if (phrase == null || string.IsNullOrEmpty(phrase.Text)) continue;
                    if (!section)
                    {
                        AddSection("短语");
                        section = true;
                    }
                    AddPairedItem(phrase.Text.Trim(), phrase.Meaning, 6d);
                    wrote = true;
                }
            }

            string context = (_card.Context ?? "").Trim();
            string headword = (word.Word ?? "").Trim();
            if (context.Length > 0 && !string.Equals(context, headword, StringComparison.OrdinalIgnoreCase))
            {
                AddSection("语境");
                AddProse(context, 12.5d, 19d, UiTone.SecondaryText, new Thickness(0d));
                wrote = true;
            }

            if (!wrote) AddProse("暂无更多内容", 14d, 21d, UiTone.Hint, new Thickness(0d));
        }

        private void BuildCompactWord(WordEntry word)
        {
            int shown = 0;
            if (word.Definitions != null)
            {
                foreach (string definition in word.Definitions)
                {
                    if (string.IsNullOrEmpty(definition)) continue;
                    string trimmed = definition.Trim();
                    if (trimmed.Length == 0) continue;
                    AddDefinitionRow(trimmed, 4d);
                    if (++shown >= 3) break;
                }
            }

            if (shown == 0) AddProse("暂无释义", 14d, 21d, UiTone.Hint, new Thickness(0d));

            string forms = LookupCardRenderer.BuildCompactForms(word);
            if (forms.Length > 0)
            {
                AddProse(forms, 12d, 18d, UiTone.SecondaryText, new Thickness(0d, 4d, 0d, 0d));
            }
        }

        private Border BuildFooter()
        {
            var footer = new Border
            {
                Height = FooterDip,
                Background = WpfTheme.Brush(UiTone.SecondarySurface),
                BorderBrush = WpfTheme.Brush(UiTone.Hairline),
                BorderThickness = new Thickness(0d, 1d, 0d, 0d),
                Focusable = false
            };

            var row = new Grid { Margin = new Thickness(PadDip, 0d, PadDip, 0d) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _footerText = Line("", UiText.Caption, UiTone.Hint);
            _footerText.FontSize = 11.5d;
            _footerText.TextWrapping = TextWrapping.NoWrap;
            _footerText.TextTrimming = TextTrimming.CharacterEllipsis;
            _footerText.VerticalAlignment = VerticalAlignment.Center;
            _footerText.Margin = new Thickness(0d, 0d, 8d, 0d);
            Grid.SetColumn(_footerText, 0);
            row.Children.Add(_footerText);

            _badgeText = Line("", UiText.Caption, UiTone.SecondaryText);
            _badgeText.TextWrapping = TextWrapping.NoWrap;
            _badgeText.FontSize = 11d;
            _badgeText.VerticalAlignment = VerticalAlignment.Center;

            _badgePill = new Border
            {
                Background = WpfTheme.Brush(UiTone.Control),
                CornerRadius = new CornerRadius(4d),
                Padding = new Thickness(7d, 2d, 7d, 2d),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Focusable = false,
                Child = _badgeText
            };
            Grid.SetColumn(_badgePill, 1);
            row.Children.Add(_badgePill);

            footer.Child = row;
            return footer;
        }

        /// <summary>Updates saved state, status message and badge without touching the body.</summary>
        private void UpdateChrome()
        {
            if (_footerText == null) return;

            if (_starIcon != null)
            {
                bool saved = _card.Saved;
                _starIcon.Fill = saved ? WpfTheme.Brush(UiTone.Star) : null;
                _starIcon.Stroke = WpfTheme.Brush(saved ? UiTone.Star : UiTone.SecondaryText);
            }

            string status = _card.StatusMessage;
            bool hasStatus = !string.IsNullOrEmpty(status);
            _footerText.Text = hasStatus ? status : _card.HintText();
            _footerText.Foreground = WpfTheme.Brush(hasStatus ? UiTone.Accent : UiTone.Hint);

            string badge = _card.SourceBadge;
            bool showBadge = !string.IsNullOrEmpty(badge) && !LookupCardRenderer.IsStaleBadge(badge);
            _badgePill.Visibility = showBadge ? Visibility.Visible : Visibility.Collapsed;
            if (showBadge) _badgeText.Text = badge;
        }

        // --------------------------------------------------------------- elements

        private Border MakeIconButton(UiIcon icon, UiTone tone, CardHit hit)
        {
            SolidColorBrush fill = WpfTheme.MutableBrush(UiTone.Control);
            var button = new Border
            {
                Width = ButtonDip,
                Height = ButtonDip,
                CornerRadius = new CornerRadius(6d),
                Background = fill,
                Focusable = false,
                Cursor = Cursors.Hand,
                Margin = new Thickness(ButtonGapDip, 0d, 0d, 0d),
                Tag = hit
            };

            Path path = WpfTheme.Icon(icon, tone, 15d);
            path.IsHitTestVisible = false;
            path.HorizontalAlignment = HorizontalAlignment.Center;
            path.VerticalAlignment = VerticalAlignment.Center;

            var iconHost = new Grid { Focusable = false, RenderTransformOrigin = new Point(0.5d, 0.5d) };
            iconHost.Children.Add(path);
            button.Child = iconHost;

            if (hit == CardHit.Save) _starIcon = path;
            if (hit == CardHit.Expand && _card.Expanded) iconHost.RenderTransform = new RotateTransform(180d);

            button.MouseEnter += delegate { WpfMotion.Tint(fill, UiTone.AccentSoft); };
            button.MouseLeave += delegate { WpfMotion.Tint(fill, UiTone.Control); };
            button.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                e.Handled = true;
                WpfMotion.Tint(fill, UiTone.Border);
                RaiseAction(hit);
            };
            button.MouseLeftButtonUp += delegate { WpfMotion.Tint(fill, UiTone.AccentSoft); };
            return button;
        }

        private Border MakePrimaryButton(string text, CardHit hit, double widthDip)
        {
            SolidColorBrush fill = WpfTheme.MutableBrush(UiTone.Accent);
            var button = new Border
            {
                Width = widthDip,
                Height = ButtonDip,
                CornerRadius = new CornerRadius(6d),
                Background = fill,
                Focusable = false,
                Cursor = Cursors.Hand,
                Margin = new Thickness(ButtonGapDip, 0d, 0d, 0d),
                Tag = hit
            };

            TextBlock label = Line(text, UiText.Body, UiTone.Text);
            label.Foreground = Brushes.White;
            label.TextWrapping = TextWrapping.NoWrap;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.VerticalAlignment = VerticalAlignment.Center;
            button.Child = label;

            button.MouseEnter += delegate { WpfMotion.Tint(fill, UiTone.Hover); };
            button.MouseLeave += delegate { WpfMotion.Tint(fill, UiTone.Accent); };
            button.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                e.Handled = true;
                WpfMotion.Tint(fill, UiTone.Pressed);
                RaiseAction(hit);
            };
            button.MouseLeftButtonUp += delegate { WpfMotion.Tint(fill, UiTone.Accent); };
            return button;
        }

        private static Border MakePill(string text, UiTone fill, UiTone foreground)
        {
            TextBlock label = Line(text, UiText.Caption, foreground);
            label.TextWrapping = TextWrapping.NoWrap;
            label.FontSize = 11d;

            return new Border
            {
                Background = WpfTheme.Brush(fill),
                CornerRadius = new CornerRadius(9d),
                Padding = new Thickness(8d, 2d, 8d, 2d),
                Margin = new Thickness(0d, 0d, 6d, 0d),
                VerticalAlignment = VerticalAlignment.Center,
                Focusable = false,
                IsHitTestVisible = false,
                Child = label
            };
        }

        /// <summary>16 DIP accent arc with a rounded cap, like the GDI spinner.</summary>
        private static FrameworkElement MakeSpinner()
        {
            var geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                var center = new Point(8d, 8d);
                const double radius = 6.6d;
                context.BeginFigure(PointOnCircle(center, radius, -90d), false, false);
                context.ArcTo(PointOnCircle(center, radius, 195d), new Size(radius, radius), 0d,
                    true, SweepDirection.Clockwise, true, false);
            }
            geometry.Freeze();

            var arc = new Path
            {
                Data = geometry,
                Stroke = WpfTheme.Brush(UiTone.Accent),
                StrokeThickness = 2.2d,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Width = 16d,
                Height = 16d,
                Focusable = false,
                IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Center
            };

            var host = new Grid
            {
                Width = 16d,
                Height = 16d,
                Focusable = false,
                IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Center
            };
            host.Children.Add(arc);
            return host;
        }

        private static Point PointOnCircle(Point center, double radius, double degrees)
        {
            double radians = degrees * Math.PI / 180d;
            return new Point(center.X + radius * Math.Cos(radians), center.Y + radius * Math.Sin(radians));
        }

        private static TextBlock Line(string text, UiText role, UiTone tone, bool latin = false)
        {
            TextBlock block = WpfTheme.Text(text, role, latin);
            block.Foreground = WpfTheme.Brush(tone);
            block.Focusable = false;
            return block;
        }

        private void AddProse(string text, double fontSize, double lineHeight, UiTone tone,
            Thickness margin, bool latin = false)
        {
            TextBlock block = Line(text, UiText.Body, tone, latin);
            block.FontSize = fontSize;
            block.LineHeight = lineHeight;
            block.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            block.Margin = margin;
            _body.Children.Add(block);
        }

        private void AddDefinitionRow(string definition, double bottomGap)
        {
            string pos;
            string body;
            SplitPartOfSpeech(definition, out pos, out body);

            var row = new Grid { Margin = new Thickness(0d, 0d, 0d, bottomGap), Focusable = false };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });

            UIElement marker;
            if (pos.Length > 0)
            {
                TextBlock tag = Line(pos, UiText.Caption, UiTone.SecondaryText, true);
                tag.FontSize = 11d;
                tag.FontWeight = FontWeights.SemiBold;
                tag.TextWrapping = TextWrapping.NoWrap;
                tag.HorizontalAlignment = HorizontalAlignment.Center;
                marker = new Border
                {
                    Background = WpfTheme.Brush(UiTone.Control),
                    CornerRadius = new CornerRadius(4d),
                    MinWidth = 34d,
                    Padding = new Thickness(6d, 1d, 6d, 1d),
                    Margin = new Thickness(0d, 2d, 8d, 0d),
                    VerticalAlignment = VerticalAlignment.Top,
                    Focusable = false,
                    Child = tag
                };
            }
            else
            {
                TextBlock dot = Line("·", UiText.Body, UiTone.Hint);
                dot.FontSize = 14d;
                dot.LineHeight = 22d;
                dot.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                dot.MinWidth = 34d;
                dot.TextAlignment = TextAlignment.Center;
                dot.Margin = new Thickness(0d, 0d, 8d, 0d);
                dot.VerticalAlignment = VerticalAlignment.Top;
                marker = dot;
            }

            TextBlock meaning = Line(body, UiText.Body, UiTone.Text);
            meaning.FontSize = 14d;
            meaning.LineHeight = 22d;
            meaning.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;

            Grid.SetColumn(marker, 0);
            Grid.SetColumn(meaning, 1);
            row.Children.Add(marker);
            row.Children.Add(meaning);
            _body.Children.Add(row);
        }

        private void AddPairedItem(string primary, string secondary, double bottomGap)
        {
            var stack = new StackPanel { Focusable = false };
            TextBlock top = Line(primary, UiText.Body, UiTone.Text, true);
            top.FontSize = 13.5d;
            top.LineHeight = 20d;
            top.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            stack.Children.Add(top);

            if (!string.IsNullOrEmpty(secondary))
            {
                string meaning = secondary.Trim();
                if (meaning.Length > 0)
                {
                    TextBlock sub = Line(meaning, UiText.Caption, UiTone.SecondaryText);
                    sub.FontSize = 12.5d;
                    sub.LineHeight = 18d;
                    sub.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                    sub.Margin = new Thickness(0d, 2d, 0d, 0d);
                    stack.Children.Add(sub);
                }
            }

            var bar = new Border
            {
                BorderBrush = WpfTheme.Brush(UiTone.Hairline),
                BorderThickness = new Thickness(2d, 0d, 0d, 0d),
                Padding = new Thickness(10d, 1d, 0d, 1d),
                Margin = new Thickness(0d, 0d, 0d, bottomGap),
                Focusable = false,
                Child = stack
            };
            _body.Children.Add(bar);
        }

        private void AddPillWrap(string[] items, UiTone tone)
        {
            var wrap = new WrapPanel { Focusable = false };
            foreach (string item in items)
            {
                if (string.IsNullOrEmpty(item)) continue;
                TextBlock label = Line(item, UiText.Caption, tone);
                label.FontSize = 12d;
                label.TextWrapping = TextWrapping.NoWrap;
                wrap.Children.Add(new Border
                {
                    Background = WpfTheme.Brush(UiTone.Control),
                    CornerRadius = new CornerRadius(4d),
                    Padding = new Thickness(7d, 2d, 7d, 2d),
                    Margin = new Thickness(0d, 0d, 6d, 5d),
                    Focusable = false,
                    Child = label
                });
            }
            _body.Children.Add(wrap);
        }

        /// <summary>Splits a leading part-of-speech marker ("n.", "adj.", "【名】") from a definition.</summary>
        private static void SplitPartOfSpeech(string text, out string pos, out string body)
        {
            pos = "";
            body = text;
            if (string.IsNullOrEmpty(text)) return;

            if (text[0] == '【')
            {
                int close = text.IndexOf('】');
                if (close > 1 && close <= 6 && close + 1 < text.Length)
                {
                    string rest = text.Substring(close + 1).Trim();
                    if (rest.Length > 0)
                    {
                        pos = text.Substring(1, close - 1);
                        body = rest;
                        return;
                    }
                }
            }

            int dot = text.IndexOf('.');
            if (dot >= 1 && dot <= 6 && dot + 1 < text.Length)
            {
                bool allLetters = true;
                for (int i = 0; i < dot; i++)
                {
                    char c = text[i];
                    if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '&'))
                    {
                        allLetters = false;
                        break;
                    }
                }
                if (allLetters && char.IsWhiteSpace(text[dot + 1]))
                {
                    string rest = text.Substring(dot + 1).Trim();
                    if (rest.Length > 0)
                    {
                        pos = text.Substring(0, dot + 1);
                        body = rest;
                    }
                }
            }
        }

        private void AddSection(string title)
        {
            if (_body.Children.Count > 0)
            {
                _body.Children.Add(new Border
                {
                    Height = 1d,
                    Background = WpfTheme.Brush(UiTone.Hairline),
                    Margin = new Thickness(0d, SectionGapDip, 0d, SectionGapDip),
                    Focusable = false
                });
            }

            TextBlock block = Line(title, UiText.Caption, UiTone.SecondaryText);
            block.FontSize = 11.5d;
            block.FontWeight = FontWeights.SemiBold;
            block.Margin = new Thickness(0d, 0d, 0d, 5d);
            _body.Children.Add(block);
        }

        private static bool HasText(string[] values)
        {
            if (values == null) return false;
            foreach (string value in values)
            {
                if (!string.IsNullOrEmpty(value) && value.Trim().Length > 0) return true;
            }
            return false;
        }

        private static string[] Filtered(string[] values)
        {
            var parts = new System.Collections.Generic.List<string>();
            if (values != null)
            {
                foreach (string value in values)
                {
                    if (string.IsNullOrEmpty(value)) continue;
                    string trimmed = value.Trim();
                    if (trimmed.Length > 0) parts.Add(trimmed);
                }
            }
            return parts.ToArray();
        }

        private bool CanCopy()
        {
            return _card.GetCopyText().Length > 0;
        }

        private void RaiseAction(CardHit hit)
        {
            if (_disposed) return;
            Action<CardHit> handler = ActionRequested;
            if (handler != null) handler(hit);
        }

        private double DesiredWidthDip()
        {
            switch (_card.Mode)
            {
                case LookupCardMode.Sentence: return 460d;
                case LookupCardMode.Error: return 430d;
                case LookupCardMode.Loading: return 240d;
                default: return 440d;
            }
        }

        // ------------------------------------------------------------ input/scroll

        /// <summary>
        /// A left press that no child claimed — header, body text or footer — starts the drag.
        /// Action buttons and the scrollbar mark the press handled, so they never reach here.
        /// </summary>
        private void OnSurfaceMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.Handled) return;
            e.Handled = true;
            RaiseAction(CardHit.Header);
        }

        /// <summary>
        /// Slim passive scrollbar built once: transparent track that still pages on click, a
        /// rounded thumb, and no focus so the card never pulls focus from the host.
        /// </summary>
        private static Style ScrollBarStyle()
        {
            if (_scrollBarStyle != null) return _scrollBarStyle;

            System.Drawing.Color thumb = WpfTheme.ColorOf(UiTone.Hint);
            string fill = string.Format(CultureInfo.InvariantCulture,
                "#{0:X2}{1:X2}{2:X2}{3:X2}", 110, thumb.R, thumb.G, thumb.B);
            string xaml = ScrollBarStyleXaml
                .Replace("__WIDTH__", ScrollBarWidthDip.ToString("0.##", CultureInfo.InvariantCulture))
                .Replace("__THUMB__", fill);
            _scrollBarStyle = (Style)XamlReader.Parse(xaml);
            return _scrollBarStyle;
        }

        private const string ScrollBarStyleXaml =
@"<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
        xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
        TargetType='{x:Type ScrollBar}'>
    <Setter Property='Width' Value='__WIDTH__'/>
    <Setter Property='MinWidth' Value='0'/>
    <Setter Property='Margin' Value='2,2,0,2'/>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='Template'>
        <Setter.Value>
            <ControlTemplate TargetType='{x:Type ScrollBar}'>
                <Grid Background='Transparent'>
                    <Track x:Name='PART_Track' Orientation='Vertical' IsDirectionReversed='True'>
                        <Track.DecreaseRepeatButton>
                            <RepeatButton Command='{x:Static ScrollBar.PageUpCommand}'
                                          CommandTarget='{Binding RelativeSource={RelativeSource TemplatedParent}}'
                                          Focusable='False'>
                                <RepeatButton.Template>
                                    <ControlTemplate TargetType='{x:Type RepeatButton}'>
                                        <Border Background='Transparent'/>
                                    </ControlTemplate>
                                </RepeatButton.Template>
                            </RepeatButton>
                        </Track.DecreaseRepeatButton>
                        <Track.Thumb>
                            <Thumb Focusable='False' MinHeight='20'>
                                <Thumb.Template>
                                    <ControlTemplate TargetType='{x:Type Thumb}'>
                                        <Border Background='__THUMB__' CornerRadius='3' Margin='1'/>
                                    </ControlTemplate>
                                </Thumb.Template>
                            </Thumb>
                        </Track.Thumb>
                        <Track.IncreaseRepeatButton>
                            <RepeatButton Command='{x:Static ScrollBar.PageDownCommand}'
                                          CommandTarget='{Binding RelativeSource={RelativeSource TemplatedParent}}'
                                          Focusable='False'>
                                <RepeatButton.Template>
                                    <ControlTemplate TargetType='{x:Type RepeatButton}'>
                                        <Border Background='Transparent'/>
                                    </ControlTemplate>
                                </RepeatButton.Template>
                            </RepeatButton>
                        </Track.IncreaseRepeatButton>
                    </Track>
                </Grid>
            </ControlTemplate>
        </Setter.Value>
    </Setter>
</Style>";

        private void OnMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta == 0) return;
            if (ScrollBy(e.Delta > 0 ? (int)-WheelStepPx : (int)WheelStepPx)) e.Handled = true;
        }

        private void ApplyScroll()
        {
            _scrollPending = false;
            if (_scroller == null || _scrollTarget <= 0.01d) return;
            WpfMotion.ScrollTo(_scroller, _scrollTarget);
        }

        // ----------------------------------------------------------- paint report

        /// <summary>
        /// Marks the generation as rendered by WPF itself and reports it after the frame. A report
        /// is queued only from here, so a hidden or unconnected card cannot fake a first paint.
        /// </summary>
        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);

            if (_disposed || _armedGeneration < 0) return;
            if (_renderGeneration == _armedGeneration) return;
            if (_reportedGeneration == _armedGeneration) return;
            if (!IsVisible || PresentationSource.FromVisual(this) == null) return;
            if (_card.IsLoading) return;

            _renderGeneration = _armedGeneration;
            QueuePaint(_armedGeneration);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            TrySchedulePaint();
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsVisible) TrySchedulePaint();
        }

        /// <summary>Asks WPF for a render pass once the card is visible; the report waits for OnRender.</summary>
        private void TrySchedulePaint()
        {
            if (_disposed || _armedGeneration < 0) return;
            if (_reportedGeneration == _armedGeneration) return;
            if (!IsVisible) return;

            InvalidateVisual();
        }

        private void QueuePaint(int generation)
        {
            if (_pendingPaint != null) return;

            _pendingGeneration = generation;
            _pendingPaint = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(OnPaintCommitted));
        }

        private void OnPaintCommitted()
        {
            _pendingPaint = null;
            int generation = _pendingGeneration;
            _pendingGeneration = -1;

            if (_disposed || generation < 0 || generation != _armedGeneration) return;
            if (_reportedGeneration == generation) return;
            if (!IsVisible || PresentationSource.FromVisual(this) == null) return;
            if (_card.IsLoading) return;

            _reportedGeneration = generation;
            _armedGeneration = -1;

            Action<int, long> handler = ResultRendered;
            if (handler != null) handler(generation, Stopwatch.GetTimestamp());
        }

        private void InvalidatePendingPaint()
        {
            if (_pendingPaint != null)
            {
                _pendingPaint.Abort();
                _pendingPaint = null;
            }
            _pendingGeneration = -1;
        }

        private void StopSpinner()
        {
            if (_spinner == null) return;
            WpfMotion.SetSpinning(_spinner, false);
            _spinner = null;
        }

        private void StopEnter()
        {
            if (_surface == null) return;
            _surface.BeginAnimation(UIElement.OpacityProperty, null);
            var translate = _surface.RenderTransform as TranslateTransform;
            if (translate != null) translate.BeginAnimation(TranslateTransform.YProperty, null);
        }
    }
}