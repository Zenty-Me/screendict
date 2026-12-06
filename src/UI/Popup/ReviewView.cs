using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using WinForms = System.Windows.Forms;

namespace ScreenDict.UI.Popup
{
    /// <summary>Commands the view asks the form to run; every input path funnels into one handler.</summary>
    internal enum ReviewCommand
    {
        None = 0,
        Reveal,
        GradeAgain,
        GradeFuzzy,
        GradeKnown,
        Undo,
        ToggleAutoAudio,
        ShowReview,
        ShowVocab,
        PlayAudio,
        Delete,
        Close,
        SearchChanged,
        SelectWord
    }

    /// <summary>One word projected into the flashcard or the vocabulary detail panel.</summary>
    internal sealed class ReviewCardState
    {
        internal string Word = "";
        internal string Phone = "";
        internal string Context = "";
        internal string Meta = "";
        internal string[] Definitions;
        internal bool Requeued;
        internal bool Answered;
        internal string Fuzzy = "";
        internal string Known = "";
    }

    /// <summary>Snapshot of everything the view paints; built by ReviewForm on every change.</summary>
    internal sealed class ReviewState
    {
        internal bool VocabMode;
        internal string Error;
        internal string AudioStatus;
        internal string Hint;
        internal string SessionText;
        internal int NewUsed;
        internal int NewLimit;
        internal int ReviewUsed;
        internal int ReviewLimit;
        internal bool UndoEnabled;
        internal bool AutoAudio;
        internal bool Busy;
        internal int QueueCount;
        internal bool Finished;
        internal int CountAgain;
        internal int CountFuzzy;
        internal int CountKnown;
        internal string SearchText;
        internal int VocabCount;
        internal string[] Words;
        internal string SelectedWord;
        internal ReviewCardState Card;
        internal ReviewCardState Detail;
    }

    /// <summary>
    /// Plain contract the form holds. No WPF type appears here, so ReviewForm never touches the
    /// presentation assemblies until the surface is created on first use.
    /// </summary>
    internal interface IReviewSurface : IDisposable
    {
        WinForms.Control Host { get; }

        Func<ReviewCommand, string, bool> Dispatch { get; set; }

        void Render(ReviewState state);
    }

    internal static class ReviewSurface
    {
        /// <summary>Delayed factory: keeps WPF out of the form's JIT path until first show.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static IReviewSurface Create()
        {
            return new ReviewView();
        }
    }

    /// <summary>
    /// Porcelain review sheet: segmented tabs and quota pills above an elevated flashcard with a
    /// reveal gate and three tactile grade buttons, plus a vocabulary browser with its own search.
    /// </summary>
    internal sealed class ReviewView : Grid, IReviewSurface
    {
        private const double LayoutPad = 24d;

        private static readonly ControlTemplate Flat = BuildTemplate(9d);
        private static readonly ControlTemplate Pill = BuildTemplate(13d);

        private readonly WinForms.Control _host;
        private readonly List<WordRow> _rows = new List<WordRow>();

        private Button _tabReview;
        private Button _tabVocab;
        private TextBlock _tabReviewLabel;
        private TextBlock _tabVocabLabel;
        private SolidColorBrush _tabReviewFill;
        private SolidColorBrush _tabVocabFill;
        private Button _undo;
        private Button _auto;
        private SolidColorBrush _autoFill;
        private TextBlock _autoLabel;
        private TextBlock _newLabel;
        private TextBlock _reviewLabel;
        private TextBlock _sessionText;
        private Border _newTrack;
        private Border _newFill;
        private Border _reviewTrack;
        private Border _reviewFill;
        private Border _errorBanner;
        private TextBlock _errorText;
        private Grid _reviewPanel;
        private Grid _vocabPanel;

        private Grid _cardContent;
        private Grid _summary;
        private TextBlock _summaryTitle;
        private TextBlock _summaryStats;
        private TextBlock _summaryHint;
        private Button _summaryVocab;
        private TextBlock _word;
        private Border _badge;
        private TextBlock _phone;
        private Grid _contextPanel;
        private TextBlock _contextText;
        private Grid _revealArea;
        private Grid _answerArea;
        private ScrollViewer _defsScroll;
        private StackPanel _defsPanel;
        private string[] _defsSource;
        private Grid _gradeRow;
        private Border _saving;
        private Tactile _grade1;
        private Tactile _grade2;
        private Tactile _grade3;

        private TextBox _search;
        private TextBlock _searchHint;
        private ScrollViewer _listScroll;
        private StackPanel _listPanel;
        private TextBlock _listEmpty;
        private Grid _detailBody;
        private TextBlock _detailEmpty;
        private TextBlock _detailWord;
        private TextBlock _detailPhone;
        private TextBlock _detailMeta;
        private Grid _detailContext;
        private TextBlock _detailContextText;
        private ScrollViewer _detailScroll;
        private StackPanel _detailDefs;
        private string[] _detailDefsSource;
        private Button _delete;
        private TextBlock _hint;
        private TextBlock _audio;

        private bool _syncingSearch;
        private string _lastWord = "";
        private bool _lastAnswered;
        private string _lastDetailWord = "";
        private string[] _words;
        private bool _lastVocabMode;

        internal ReviewView()
        {
            Focusable = true;
            FocusVisualStyle = null;
            ClipToBounds = true;
            Background = WpfTheme.Brush(UiTone.SecondarySurface);

            BuildTree();
            PreviewKeyDown += OnPreviewKeyDown;
            PreviewMouseDown += OnPreviewMouseDown;

            _host = WpfChrome.CreateHost(this, false);
        }

        public WinForms.Control Host
        {
            get { return _host; }
        }

        public Func<ReviewCommand, string, bool> Dispatch { get; set; }

        public void Dispose()
        {
            PreviewKeyDown -= OnPreviewKeyDown;
            PreviewMouseDown -= OnPreviewMouseDown;
            if (_host != null) _host.Dispose();
        }

        // ------------------------------------------------------------------ tree

        private void BuildTree()
        {
            var layout = new Grid();
            layout.Margin = new Thickness(LayoutPad, 16d, LayoutPad, 12d);
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Children.Add(layout);

            BuildHeader(layout);
            BuildQuota(layout);
            BuildError(layout);
            BuildBody(layout);
            BuildFooter(layout);
        }

        private void BuildHeader(Grid layout)
        {
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetRow(header, 0);
            layout.Children.Add(header);

            var tabBar = new Border();
            tabBar.Background = WpfTheme.Brush(UiTone.Control);
            tabBar.CornerRadius = new CornerRadius(10d);
            tabBar.Padding = new Thickness(3d);
            tabBar.HorizontalAlignment = HorizontalAlignment.Left;
            tabBar.VerticalAlignment = VerticalAlignment.Center;

            var tabRow = new StackPanel();
            tabRow.Orientation = Orientation.Horizontal;
            tabBar.Child = tabRow;

            _tabReviewFill = new SolidColorBrush(Colors.Transparent);
            _tabReview = TabButton("复习", _tabReviewFill, out _tabReviewLabel);
            _tabReview.Click += delegate { Raise(ReviewCommand.ShowReview, ""); };

            _tabVocabFill = new SolidColorBrush(Colors.Transparent);
            _tabVocab = TabButton("词库", _tabVocabFill, out _tabVocabLabel);
            _tabVocab.Margin = new Thickness(2d, 0d, 0d, 0d);
            _tabVocab.Click += delegate { Raise(ReviewCommand.ShowVocab, ""); };

            tabRow.Children.Add(_tabReview);
            tabRow.Children.Add(_tabVocab);
            header.Children.Add(tabBar);

            var actions = new StackPanel();
            actions.Orientation = Orientation.Horizontal;
            actions.HorizontalAlignment = HorizontalAlignment.Right;
            actions.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(actions, 1);

            _undo = TextButton("撤销", UiText.Body, UiTone.Text, UiTone.Control, UiTone.Hairline,
                14d, 6d, Flat, out _);
            _undo.Height = 30d;
            _undo.Margin = new Thickness(0d, 0d, 8d, 0d);
            _undo.Click += delegate { Raise(ReviewCommand.Undo, ""); };

            _autoFill = WpfTheme.MutableBrush(UiTone.Control);
            _autoLabel = Label(UiText.Caption, UiTone.SecondaryText);
            _autoLabel.Text = "自动发音: 开";
            _autoLabel.HorizontalAlignment = HorizontalAlignment.Center;
            _auto = new Button();
            _auto.Content = _autoLabel;
            _auto.Template = Pill;
            _auto.Background = _autoFill;
            _auto.BorderThickness = new Thickness(0d);
            _auto.Padding = new Thickness(14d, 6d, 14d, 6d);
            _auto.Height = 30d;
            _auto.MinWidth = 116d;
            _auto.Focusable = false;
            _auto.Cursor = Cursors.Hand;
            _auto.Click += delegate { Raise(ReviewCommand.ToggleAutoAudio, ""); };

            actions.Children.Add(_undo);
            actions.Children.Add(_auto);
            header.Children.Add(actions);
        }

        private void BuildQuota(Grid layout)
        {
            var quota = new Grid();
            quota.Margin = new Thickness(0d, 14d, 0d, 0d);
            quota.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            quota.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            quota.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            Grid.SetRow(quota, 1);
            layout.Children.Add(quota);

            _newLabel = Label(UiText.Caption, UiTone.SecondaryText);
            _reviewLabel = Label(UiText.Caption, UiTone.SecondaryText);

            Border newPill = QuotaPill(_newLabel, out _newTrack, out _newFill);
            Border reviewPill = QuotaPill(_reviewLabel, out _reviewTrack, out _reviewFill);
            reviewPill.Margin = new Thickness(8d, 0d, 0d, 0d);
            Grid.SetColumn(reviewPill, 1);
            quota.Children.Add(newPill);
            quota.Children.Add(reviewPill);

            _sessionText = Label(UiText.Caption, UiTone.Hint);
            _sessionText.HorizontalAlignment = HorizontalAlignment.Right;
            _sessionText.TextAlignment = TextAlignment.Right;
            _sessionText.Margin = new Thickness(16d, 0d, 0d, 0d);
            Grid.SetColumn(_sessionText, 2);
            quota.Children.Add(_sessionText);
        }

        private void BuildError(Grid layout)
        {
            _errorBanner = new Border();
            _errorBanner.Background = new SolidColorBrush(Color.FromRgb(253, 240, 240));
            _errorBanner.CornerRadius = new CornerRadius(8d);
            _errorBanner.Padding = new Thickness(12d, 7d, 12d, 7d);
            _errorBanner.Margin = new Thickness(0d, 10d, 0d, 0d);
            _errorBanner.Visibility = Visibility.Collapsed;
            Grid.SetRow(_errorBanner, 2);

            _errorText = Label(UiText.Body, UiTone.Error);
            _errorText.TextWrapping = TextWrapping.Wrap;
            _errorText.TextTrimming = TextTrimming.None;
            _errorBanner.Child = _errorText;
            layout.Children.Add(_errorBanner);
        }

        private void BuildBody(Grid layout)
        {
            var body = new Grid();
            body.Margin = new Thickness(0d, 12d, 0d, 0d);
            Grid.SetRow(body, 3);
            layout.Children.Add(body);

            var card = new Border();
            card.Background = WpfTheme.Brush(UiTone.Surface);
            card.BorderBrush = WpfTheme.Brush(UiTone.Border);
            card.BorderThickness = new Thickness(1d);
            card.CornerRadius = new CornerRadius(14d);
            card.Padding = new Thickness(16d);
            card.SnapsToDevicePixels = true;
            var shadow = new DropShadowEffect();
            shadow.BlurRadius = 16d;
            shadow.ShadowDepth = 2d;
            shadow.Direction = 270d;
            shadow.Opacity = 0.06d;
            shadow.Color = Colors.Black;
            card.Effect = shadow;

            var cardRoot = new Grid();
            card.Child = cardRoot;

            _reviewPanel = new Grid();
            _reviewPanel.Children.Add(card);
            body.Children.Add(_reviewPanel);

            BuildCard(cardRoot);
            BuildSummary(cardRoot);
            BuildVocab(body);
        }

        private void BuildCard(Grid cardRoot)
        {
            _cardContent = new Grid();
            _cardContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _cardContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _cardContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _cardContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });
            cardRoot.Children.Add(_cardContent);

            var head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _cardContent.Children.Add(head);

            _word = Label(UiText.Heading, UiTone.Text, true);
            _word.TextTrimming = TextTrimming.None;
            head.Children.Add(_word);

            _badge = new Border();
            _badge.Background = WpfTheme.Brush(UiTone.AccentSoft);
            _badge.CornerRadius = new CornerRadius(6d);
            _badge.Padding = new Thickness(8d, 1d, 8d, 1d);
            _badge.Margin = new Thickness(10d, 0d, 0d, 0d);
            _badge.VerticalAlignment = VerticalAlignment.Center;
            _badge.Visibility = Visibility.Collapsed;
            TextBlock badgeText = Label(UiText.Caption, UiTone.Accent);
            badgeText.Text = "回炉重练";
            _badge.Child = badgeText;
            Grid.SetColumn(_badge, 1);
            head.Children.Add(_badge);

            SolidColorBrush speakerFill = WpfTheme.MutableBrush(UiTone.Control);
            var speaker = new Button();
            speaker.Content = WpfTheme.Icon(UiIcon.Speaker, UiTone.SecondaryText, 16d);
            speaker.Template = Flat;
            speaker.Background = speakerFill;
            speaker.BorderThickness = new Thickness(0d);
            speaker.Padding = new Thickness(0d);
            speaker.Width = 34d;
            speaker.Height = 34d;
            speaker.Focusable = false;
            speaker.Cursor = Cursors.Hand;
            speaker.Margin = new Thickness(12d, 0d, 0d, 0d);
            HoverTint(speaker, speakerFill, WpfTheme.WpfColor(UiTone.Control), UiTone.Hairline);
            speaker.Click += delegate { Raise(ReviewCommand.PlayAudio, ""); };
            Grid.SetColumn(speaker, 2);
            head.Children.Add(speaker);

            _phone = Label(UiText.Phonetic, UiTone.SecondaryText, true);
            _phone.Margin = new Thickness(0d, 2d, 0d, 0d);
            Grid.SetRow(_phone, 1);
            _cardContent.Children.Add(_phone);

            _contextPanel = new Grid();
            _contextPanel.Margin = new Thickness(0d, 8d, 0d, 0d);
            _contextPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _contextPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });

            var bar = new Border();
            bar.Width = 3d;
            bar.CornerRadius = new CornerRadius(1.5d);
            bar.Background = WpfTheme.Brush(UiTone.Accent);
            bar.Opacity = 0.7d;
            bar.VerticalAlignment = VerticalAlignment.Stretch;
            _contextPanel.Children.Add(bar);

            _contextText = Label(UiText.Body, UiTone.SecondaryText);
            _contextText.TextWrapping = TextWrapping.Wrap;
            _contextText.TextTrimming = TextTrimming.None;
            _contextText.VerticalAlignment = VerticalAlignment.Top;
            _contextText.Margin = new Thickness(12d, 0d, 0d, 0d);
            Grid.SetColumn(_contextText, 1);
            _contextPanel.Children.Add(_contextText);

            Grid.SetRow(_contextPanel, 2);
            _cardContent.Children.Add(_contextPanel);

            var answerHost = new Grid();
            answerHost.Margin = new Thickness(0d, 12d, 0d, 0d);
            Grid.SetRow(answerHost, 3);
            _cardContent.Children.Add(answerHost);

            _revealArea = new Grid();
            Button reveal = BuildRevealButton();
            reveal.HorizontalAlignment = HorizontalAlignment.Center;
            reveal.VerticalAlignment = VerticalAlignment.Center;
            _revealArea.Children.Add(reveal);
            answerHost.Children.Add(_revealArea);

            _answerArea = new Grid();
            _answerArea.Visibility = Visibility.Collapsed;
            answerHost.Children.Add(_answerArea);
            _answerArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _answerArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });
            _answerArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock defsCap = Label(UiText.Caption, UiTone.Hint);
            defsCap.Text = "释义";
            defsCap.Margin = new Thickness(0d, 0d, 0d, 6d);
            _answerArea.Children.Add(defsCap);

            _defsScroll = new ScrollViewer();
            _defsScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _defsScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _defsScroll.Focusable = false;
            _defsPanel = new StackPanel();
            _defsScroll.Content = _defsPanel;
            Grid.SetRow(_defsScroll, 1);
            _answerArea.Children.Add(_defsScroll);

            _gradeRow = new Grid();
            _gradeRow.Margin = new Thickness(0d, 12d, 0d, 0d);
            _gradeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            _gradeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            _gradeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });

            _grade1 = new Tactile("1  忘记", "本轮重练", WpfTheme.Brush(UiTone.Error), UiTone.Control, UiTone.Hairline);
            _grade2 = new Tactile("2  模糊", "", WpfTheme.Brush(UiTone.Text), UiTone.Control, UiTone.Hairline);
            _grade3 = new Tactile("3  认识", "", WpfTheme.Brush(UiTone.Surface), UiTone.Accent, UiTone.Hover);
            _grade1.Button.Margin = new Thickness(0d, 0d, 8d, 0d);
            _grade2.Button.Margin = new Thickness(0d, 0d, 8d, 0d);
            _grade1.Button.Click += delegate { Raise(ReviewCommand.GradeAgain, ""); };
            _grade2.Button.Click += delegate { Raise(ReviewCommand.GradeFuzzy, ""); };
            _grade3.Button.Click += delegate { Raise(ReviewCommand.GradeKnown, ""); };
            Grid.SetColumn(_grade2.Button, 1);
            Grid.SetColumn(_grade3.Button, 2);
            _gradeRow.Children.Add(_grade1.Button);
            _gradeRow.Children.Add(_grade2.Button);
            _gradeRow.Children.Add(_grade3.Button);
            Grid.SetRow(_gradeRow, 2);
            _answerArea.Children.Add(_gradeRow);

            _saving = new Border();
            _saving.Background = WpfTheme.Brush(UiTone.Control);
            _saving.CornerRadius = new CornerRadius(9d);
            _saving.Margin = new Thickness(0d, 12d, 0d, 0d);
            _saving.Height = 52d;
            _saving.Visibility = Visibility.Collapsed;
            TextBlock savingText = Label(UiText.Body, UiTone.SecondaryText);
            savingText.Text = "保存中...";
            savingText.HorizontalAlignment = HorizontalAlignment.Center;
            savingText.VerticalAlignment = VerticalAlignment.Center;
            _saving.Child = savingText;
            Grid.SetRow(_saving, 2);
            _answerArea.Children.Add(_saving);
        }

        private void BuildSummary(Grid cardRoot)
        {
            _summary = new Grid();
            _summary.Visibility = Visibility.Collapsed;
            cardRoot.Children.Add(_summary);

            var stack = new StackPanel();
            stack.HorizontalAlignment = HorizontalAlignment.Center;
            stack.VerticalAlignment = VerticalAlignment.Center;
            stack.MaxWidth = 460d;
            _summary.Children.Add(stack);

            _summaryTitle = Label(UiText.Heading, UiTone.Text);
            _summaryTitle.HorizontalAlignment = HorizontalAlignment.Center;
            _summaryTitle.TextAlignment = TextAlignment.Center;
            stack.Children.Add(_summaryTitle);

            _summaryStats = Label(UiText.Body, UiTone.SecondaryText);
            _summaryStats.HorizontalAlignment = HorizontalAlignment.Center;
            _summaryStats.TextAlignment = TextAlignment.Center;
            _summaryStats.Margin = new Thickness(0d, 10d, 0d, 0d);
            stack.Children.Add(_summaryStats);

            _summaryHint = Label(UiText.Caption, UiTone.Hint);
            _summaryHint.HorizontalAlignment = HorizontalAlignment.Center;
            _summaryHint.TextAlignment = TextAlignment.Center;
            _summaryHint.TextWrapping = TextWrapping.Wrap;
            _summaryHint.TextTrimming = TextTrimming.None;
            _summaryHint.Margin = new Thickness(0d, 6d, 0d, 0d);
            stack.Children.Add(_summaryHint);

            var buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Center;
            buttons.Margin = new Thickness(0d, 20d, 0d, 0d);

            _summaryVocab = TextButton("去词库看看", UiText.Body, UiTone.Surface, UiTone.Accent, UiTone.Hover,
                18d, 9d, Flat, out _);
            _summaryVocab.Click += delegate { Raise(ReviewCommand.ShowVocab, ""); };
            Button close = TextButton("关闭", UiText.Body, UiTone.Text, UiTone.Control, UiTone.Hairline,
                18d, 9d, Flat, out _);
            close.Margin = new Thickness(8d, 0d, 0d, 0d);
            close.Click += delegate { Raise(ReviewCommand.Close, ""); };

            buttons.Children.Add(_summaryVocab);
            buttons.Children.Add(close);
            stack.Children.Add(buttons);
        }

        private void BuildVocab(Grid body)
        {
            _vocabPanel = new Grid();
            _vocabPanel.Visibility = Visibility.Collapsed;
            _vocabPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _vocabPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });
            body.Children.Add(_vocabPanel);

            var searchFrame = new Border();
            searchFrame.Background = WpfTheme.Brush(UiTone.Surface);
            searchFrame.BorderBrush = WpfTheme.Brush(UiTone.Border);
            searchFrame.BorderThickness = new Thickness(1d);
            searchFrame.CornerRadius = new CornerRadius(9d);
            searchFrame.Height = 38d;
            searchFrame.Padding = new Thickness(12d, 0d, 12d, 0d);
            searchFrame.MouseLeftButtonDown += delegate { _search.Focus(); };
            _vocabPanel.Children.Add(searchFrame);

            var searchGrid = new Grid();
            searchFrame.Child = searchGrid;

            TextBlock probe = WpfTheme.Text("", UiText.Body);
            _search = new TextBox();
            _search.Background = Brushes.Transparent;
            _search.BorderThickness = new Thickness(0d);
            _search.Padding = new Thickness(0d);
            _search.FontFamily = probe.FontFamily;
            _search.FontSize = probe.FontSize;
            _search.Foreground = WpfTheme.Brush(UiTone.Text);
            _search.CaretBrush = WpfTheme.Brush(UiTone.Accent);
            _search.VerticalContentAlignment = VerticalAlignment.Center;
            _search.FocusVisualStyle = null;
            _search.TextChanged += OnSearchTextChanged;
            searchGrid.Children.Add(_search);

            _searchHint = Label(UiText.Body, UiTone.Hint);
            _searchHint.Text = "搜索单词、释义或例句";
            _searchHint.Margin = new Thickness(2d, 0d, 0d, 0d);
            _searchHint.IsHitTestVisible = false;
            searchGrid.Children.Add(_searchHint);

            var content = new Grid();
            content.Margin = new Thickness(0d, 12d, 0d, 0d);
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(236d) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            Grid.SetRow(content, 1);
            _vocabPanel.Children.Add(content);

            var listFrame = new Border();
            listFrame.Background = WpfTheme.Brush(UiTone.Surface);
            listFrame.BorderBrush = WpfTheme.Brush(UiTone.Border);
            listFrame.BorderThickness = new Thickness(1d);
            listFrame.CornerRadius = new CornerRadius(12d);
            listFrame.Padding = new Thickness(6d);
            content.Children.Add(listFrame);

            var listRoot = new Grid();
            listFrame.Child = listRoot;

            _listScroll = new ScrollViewer();
            _listScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _listScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _listScroll.Focusable = false;
            _listPanel = new StackPanel();
            _listScroll.Content = _listPanel;
            listRoot.Children.Add(_listScroll);

            _listEmpty = Label(UiText.Body, UiTone.Hint);
            _listEmpty.Text = "词库还是空的";
            _listEmpty.HorizontalAlignment = HorizontalAlignment.Center;
            _listEmpty.VerticalAlignment = VerticalAlignment.Center;
            _listEmpty.TextAlignment = TextAlignment.Center;
            _listEmpty.TextWrapping = TextWrapping.Wrap;
            _listEmpty.Visibility = Visibility.Collapsed;
            listRoot.Children.Add(_listEmpty);

            var detailFrame = new Border();
            detailFrame.Background = WpfTheme.Brush(UiTone.Surface);
            detailFrame.BorderBrush = WpfTheme.Brush(UiTone.Border);
            detailFrame.BorderThickness = new Thickness(1d);
            detailFrame.CornerRadius = new CornerRadius(12d);
            detailFrame.Padding = new Thickness(16d);
            detailFrame.Margin = new Thickness(12d, 0d, 0d, 0d);
            Grid.SetColumn(detailFrame, 1);
            content.Children.Add(detailFrame);

            var detailRoot = new Grid();
            detailFrame.Child = detailRoot;

            _detailBody = new Grid();
            _detailBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _detailBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _detailBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _detailBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _detailBody.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });
            _detailBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            detailRoot.Children.Add(_detailBody);

            _detailWord = Label(UiText.Heading, UiTone.Text, true);
            _detailWord.TextTrimming = TextTrimming.None;
            _detailBody.Children.Add(_detailWord);

            _detailPhone = Label(UiText.Phonetic, UiTone.SecondaryText, true);
            _detailPhone.Margin = new Thickness(0d, 2d, 0d, 0d);
            Grid.SetRow(_detailPhone, 1);
            _detailBody.Children.Add(_detailPhone);

            _detailMeta = Label(UiText.Caption, UiTone.Hint);
            _detailMeta.TextWrapping = TextWrapping.Wrap;
            _detailMeta.TextTrimming = TextTrimming.None;
            _detailMeta.VerticalAlignment = VerticalAlignment.Top;
            _detailMeta.Margin = new Thickness(0d, 6d, 0d, 0d);
            Grid.SetRow(_detailMeta, 2);
            _detailBody.Children.Add(_detailMeta);

            _detailContext = new Grid();
            _detailContext.Margin = new Thickness(0d, 10d, 0d, 0d);
            _detailContext.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _detailContext.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            var detailBar = new Border();
            detailBar.Width = 3d;
            detailBar.CornerRadius = new CornerRadius(1.5d);
            detailBar.Background = WpfTheme.Brush(UiTone.Accent);
            detailBar.Opacity = 0.7d;
            detailBar.VerticalAlignment = VerticalAlignment.Stretch;
            _detailContext.Children.Add(detailBar);
            _detailContextText = Label(UiText.Body, UiTone.SecondaryText);
            _detailContextText.TextWrapping = TextWrapping.Wrap;
            _detailContextText.TextTrimming = TextTrimming.None;
            _detailContextText.VerticalAlignment = VerticalAlignment.Top;
            _detailContextText.Margin = new Thickness(12d, 0d, 0d, 0d);
            Grid.SetColumn(_detailContextText, 1);
            _detailContext.Children.Add(_detailContextText);
            Grid.SetRow(_detailContext, 3);
            _detailBody.Children.Add(_detailContext);

            _detailScroll = new ScrollViewer();
            _detailScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _detailScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _detailScroll.Focusable = false;
            _detailScroll.Margin = new Thickness(0d, 10d, 0d, 0d);
            _detailDefs = new StackPanel();
            _detailScroll.Content = _detailDefs;
            Grid.SetRow(_detailScroll, 4);
            _detailBody.Children.Add(_detailScroll);

            var detailActions = new StackPanel();
            detailActions.Orientation = Orientation.Horizontal;
            detailActions.HorizontalAlignment = HorizontalAlignment.Right;
            detailActions.Margin = new Thickness(0d, 12d, 0d, 0d);
            Button play = TextButton("发音", UiText.Body, UiTone.Accent, UiTone.AccentSoft, UiTone.Control,
                16d, 7d, Flat, out _);
            play.Click += delegate { Raise(ReviewCommand.PlayAudio, ""); };
            _delete = TextButton("删除单词", UiText.Body, UiTone.Error, UiTone.Control, UiTone.Hairline,
                16d, 7d, Flat, out _);
            _delete.Margin = new Thickness(8d, 0d, 0d, 0d);
            _delete.Click += delegate { Raise(ReviewCommand.Delete, ""); };
            detailActions.Children.Add(play);
            detailActions.Children.Add(_delete);
            Grid.SetRow(detailActions, 5);
            _detailBody.Children.Add(detailActions);

            _detailEmpty = Label(UiText.Body, UiTone.Hint);
            _detailEmpty.Text = "从左侧选择一个单词";
            _detailEmpty.HorizontalAlignment = HorizontalAlignment.Center;
            _detailEmpty.VerticalAlignment = VerticalAlignment.Center;
            _detailEmpty.TextAlignment = TextAlignment.Center;
            _detailEmpty.TextWrapping = TextWrapping.Wrap;
            detailRoot.Children.Add(_detailEmpty);
        }

        private void BuildFooter(Grid layout)
        {
            var footer = new Grid();
            footer.Margin = new Thickness(0d, 10d, 0d, 0d);
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetRow(footer, 4);
            layout.Children.Add(footer);

            _hint = Label(UiText.Caption, UiTone.Hint);
            footer.Children.Add(_hint);

            _audio = Label(UiText.Caption, UiTone.Accent);
            _audio.HorizontalAlignment = HorizontalAlignment.Right;
            _audio.Margin = new Thickness(16d, 0d, 0d, 0d);
            _audio.Visibility = Visibility.Collapsed;
            Grid.SetColumn(_audio, 1);
            footer.Children.Add(_audio);
        }

        // ------------------------------------------------------------------ render

        public void Render(ReviewState state)
        {
            if (state == null) return;

            bool vocab = state.VocabMode;
            _tabReviewFill.Color = vocab ? Colors.Transparent : WpfTheme.WpfColor(UiTone.AccentSoft);
            _tabVocabFill.Color = vocab ? WpfTheme.WpfColor(UiTone.AccentSoft) : Colors.Transparent;
            _tabReviewLabel.Foreground = WpfTheme.Brush(vocab ? UiTone.SecondaryText : UiTone.Accent);
            _tabVocabLabel.Foreground = WpfTheme.Brush(vocab ? UiTone.Accent : UiTone.SecondaryText);
            SetEnabled(_tabReview, !state.Busy);
            SetEnabled(_tabVocab, !state.Busy);

            SetEnabled(_undo, state.UndoEnabled);
            _autoLabel.Text = state.AutoAudio ? "自动发音: 开" : "自动发音: 关";
            _autoLabel.Foreground = WpfTheme.Brush(state.AutoAudio ? UiTone.Accent : UiTone.SecondaryText);
            WpfMotion.Tint(_autoFill, state.AutoAudio ? UiTone.AccentSoft : UiTone.Control);

            _newLabel.Text = "新词 " + state.NewUsed + "/" + state.NewLimit;
            _reviewLabel.Text = "复习 " + state.ReviewUsed + "/" + state.ReviewLimit;
            FillProgress(_newTrack, _newFill, state.NewUsed, state.NewLimit);
            FillProgress(_reviewTrack, _reviewFill, state.ReviewUsed, state.ReviewLimit);
            _sessionText.Text = state.SessionText ?? "";

            bool hasError = !string.IsNullOrEmpty(state.Error);
            _errorBanner.Visibility = hasError ? Visibility.Visible : Visibility.Collapsed;
            _errorText.Text = state.Error ?? "";

            _hint.Text = state.Hint ?? "";
            _audio.Text = state.AudioStatus ?? "";
            _audio.Visibility = string.IsNullOrEmpty(state.AudioStatus) ? Visibility.Collapsed : Visibility.Visible;

            _reviewPanel.Visibility = vocab ? Visibility.Collapsed : Visibility.Visible;
            _vocabPanel.Visibility = vocab ? Visibility.Visible : Visibility.Collapsed;

            if (vocab) RenderVocab(state);
            else RenderReview(state);

            if (vocab && !_lastVocabMode)
            {
                _lastVocabMode = true;
                _search.Focus();
            }
            else if (!vocab && _lastVocabMode)
            {
                _lastVocabMode = false;
                Focus();
            }
        }

        private void RenderReview(ReviewState s)
        {
            ReviewCardState card = s.Card;
            bool summary = card == null;
            _cardContent.Visibility = summary ? Visibility.Collapsed : Visibility.Visible;
            _summary.Visibility = summary ? Visibility.Visible : Visibility.Collapsed;
            if (summary)
            {
                RenderSummary(s);
                return;
            }

            _word.Text = card.Word ?? "";
            _phone.Text = card.Phone ?? "";
            _phone.Visibility = string.IsNullOrEmpty(card.Phone) ? Visibility.Collapsed : Visibility.Visible;
            _contextText.Text = card.Context ?? "";
            _contextPanel.Visibility = string.IsNullOrEmpty(card.Context) ? Visibility.Collapsed : Visibility.Visible;
            _badge.Visibility = card.Requeued ? Visibility.Visible : Visibility.Collapsed;

            _revealArea.Visibility = card.Answered ? Visibility.Collapsed : Visibility.Visible;
            _answerArea.Visibility = card.Answered ? Visibility.Visible : Visibility.Collapsed;

            if (!ReferenceEquals(_defsSource, card.Definitions) || _lastWord != card.Word)
            {
                _defsSource = card.Definitions;
                FillDefinitions(_defsPanel, card.Definitions);
                _defsScroll.ScrollToTop();
            }

            _grade2.Sub.Text = card.Fuzzy ?? "";
            _grade2.Sub.Visibility = string.IsNullOrEmpty(card.Fuzzy) ? Visibility.Collapsed : Visibility.Visible;
            _grade3.Sub.Text = card.Known ?? "";
            _grade3.Sub.Visibility = string.IsNullOrEmpty(card.Known) ? Visibility.Collapsed : Visibility.Visible;

            _gradeRow.Visibility = s.Busy ? Visibility.Collapsed : Visibility.Visible;
            _saving.Visibility = s.Busy ? Visibility.Visible : Visibility.Collapsed;
            SetEnabled(_grade1.Button, !s.Busy);
            SetEnabled(_grade2.Button, !s.Busy);
            SetEnabled(_grade3.Button, !s.Busy);

            if (_lastWord != card.Word || _lastAnswered != card.Answered)
            {
                _lastWord = card.Word;
                _lastAnswered = card.Answered;
                WpfMotion.Enter(_cardContent);
            }
        }

        private void RenderSummary(ReviewState s)
        {
            _summaryTitle.Text = s.Finished ? "本轮复习完成" : "今天没有待复习的单词";
            if (s.Finished)
            {
                _summaryStats.Text = "重来 " + s.CountAgain + "     模糊 " + s.CountFuzzy + "     认识 " + s.CountKnown;
                _summaryHint.Text = s.UndoEnabled ? "Ctrl+Z 可以撤销上一张" : "可以关闭窗口，稍后再来";
            }
            else
            {
                _summaryStats.Text = "新词 " + s.NewUsed + "/" + s.NewLimit +
                                     "     复习 " + s.ReviewUsed + "/" + s.ReviewLimit;
                _summaryHint.Text = "去词库复习或清理单词，也可以继续积累新词";
            }
            _summaryVocab.Visibility = s.Finished ? Visibility.Collapsed : Visibility.Visible;
        }

        private void RenderVocab(ReviewState s)
        {
            _syncingSearch = true;
            string text = s.SearchText ?? "";
            if (_search.Text != text)
            {
                _search.Text = text;
                _search.CaretIndex = text.Length;
            }
            _syncingSearch = false;
            UpdateSearchHint();

            string[] words = s.Words ?? new string[0];
            if (!SameWords(words, _words))
            {
                _words = words;
                RebuildRows(words);
            }

            bool any = words.Length > 0;
            _listScroll.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            _listEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            _listEmpty.Text = string.IsNullOrEmpty(text) ? "词库还是空的" : "没有匹配的单词";

            string selected = s.SelectedWord ?? "";
            for (int i = 0; i < _rows.Count; i++)
            {
                WordRow row = _rows[i];
                row.Selected = row.Word == selected;
                row.Fill.Color = row.Selected ? WpfTheme.WpfColor(UiTone.AccentSoft) : Colors.Transparent;
                row.Label.Foreground = WpfTheme.Brush(row.Selected ? UiTone.Accent : UiTone.Text);
            }

            ReviewCardState detail = s.Detail;
            _detailBody.Visibility = detail == null ? Visibility.Collapsed : Visibility.Visible;
            _detailEmpty.Visibility = detail == null ? Visibility.Visible : Visibility.Collapsed;
            if (detail == null)
            {
                _detailEmpty.Text = s.VocabCount == 0 ? "词库还是空的" : "从左侧选择一个单词";
                return;
            }

            _detailWord.Text = detail.Word ?? "";
            _detailPhone.Text = detail.Phone ?? "";
            _detailPhone.Visibility = string.IsNullOrEmpty(detail.Phone) ? Visibility.Collapsed : Visibility.Visible;
            _detailMeta.Text = detail.Meta ?? "";
            _detailContextText.Text = detail.Context ?? "";
            _detailContext.Visibility = string.IsNullOrEmpty(detail.Context) ? Visibility.Collapsed : Visibility.Visible;

            if (!ReferenceEquals(_detailDefsSource, detail.Definitions) || _lastDetailWord != detail.Word)
            {
                _detailDefsSource = detail.Definitions;
                _lastDetailWord = detail.Word;
                FillDefinitions(_detailDefs, detail.Definitions);
                _detailScroll.ScrollToTop();
                WpfMotion.Enter(_detailBody);
            }

            SetEnabled(_delete, !s.Busy);
        }

        // ------------------------------------------------------------------ input

        private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!IsKeyboardFocusWithin) Focus();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e == null) return;

            if (_search.IsKeyboardFocusWithin)
            {
                OnSearchKey(e);
                return;
            }

            ModifierKeys modifiers = Keyboard.Modifiers;
            if ((modifiers & ModifierKeys.Alt) == ModifierKeys.Alt) return;
            if ((modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (e.Key == Key.Z && Raise(ReviewCommand.Undo, "")) e.Handled = true;
                return;
            }

            switch (e.Key)
            {
                case Key.Escape:
                    e.Handled = Raise(ReviewCommand.Close, "");
                    return;
                case Key.Space:
                case Key.Enter:
                    e.Handled = Raise(ReviewCommand.Reveal, "");
                    return;
                case Key.D1:
                case Key.NumPad1:
                    e.Handled = Raise(ReviewCommand.GradeAgain, "");
                    return;
                case Key.D2:
                case Key.NumPad2:
                    e.Handled = Raise(ReviewCommand.GradeFuzzy, "");
                    return;
                case Key.D3:
                case Key.NumPad3:
                    e.Handled = Raise(ReviewCommand.GradeKnown, "");
                    return;
                case Key.P:
                    e.Handled = Raise(ReviewCommand.PlayAudio, "");
                    return;
                case Key.Up:
                    e.Handled = Navigate(-1);
                    return;
                case Key.Down:
                    e.Handled = Navigate(1);
                    return;
            }
        }

        private void OnSearchKey(KeyEventArgs e)
        {
            ModifierKeys modifiers = Keyboard.Modifiers;
            if ((modifiers & ModifierKeys.Control) == ModifierKeys.Control && e.Key == Key.Z)
            {
                if (Raise(ReviewCommand.Undo, "")) e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (!string.IsNullOrEmpty(_search.Text))
                {
                    _search.Text = "";
                    return;
                }
                Raise(ReviewCommand.Close, "");
                return;
            }

            // Arrows pick another word while the search box keeps the focus.
            if (e.Key == Key.Up || e.Key == Key.Down)
            {
                if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
                {
                    e.Handled = Navigate(e.Key == Key.Up ? -1 : 1);
                }
                return;
            }

            // Enter plays the selected word, as the old list did; digits stay ordinary text.
            if (e.Key == Key.Enter && Raise(ReviewCommand.PlayAudio, "")) e.Handled = true;
        }

        /// <summary>
        /// In vocab mode the arrows walk the filtered list and keep the selected row in view; on the
        /// flashcard they only scroll the answer, so a card can never lose its place.
        /// </summary>
        private bool Navigate(int step)
        {
            if (_vocabPanel.Visibility != Visibility.Visible)
            {
                _defsScroll.ScrollToVerticalOffset(_defsScroll.VerticalOffset + 42d * step);
                return true;
            }

            if (_rows.Count == 0) return false;

            int index = -1;
            for (int i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].Selected)
                {
                    index = i;
                    break;
                }
            }

            int target = index < 0
                ? 0
                : Math.Min(_rows.Count - 1, Math.Max(0, index + step));
            if (target != index)
            {
                Raise(ReviewCommand.SelectWord, _rows[target].Word);
                for (int i = 0; i < _rows.Count; i++)
                {
                    if (!_rows[i].Selected) continue;
                    _rows[i].Button.BringIntoView();
                    break;
                }
            }
            return true;
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateSearchHint();
            if (_syncingSearch) return;
            Raise(ReviewCommand.SearchChanged, _search.Text ?? "");
        }

        private void UpdateSearchHint()
        {
            bool empty = string.IsNullOrEmpty(_search.Text);
            _searchHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnRowClick(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null) return;
            Raise(ReviewCommand.SelectWord, button.Tag as string ?? "");
        }

        private bool Raise(ReviewCommand command, string arg)
        {
            Func<ReviewCommand, string, bool> handler = Dispatch;
            return handler != null && handler(command, arg);
        }

        // ------------------------------------------------------------------ pieces

        private void RebuildRows(string[] words)
        {
            _listPanel.Children.Clear();
            _rows.Clear();

            for (int i = 0; i < words.Length; i++)
            {
                WordRow row = new WordRow();
                row.Word = words[i] ?? "";
                row.Fill = new SolidColorBrush(Colors.Transparent);
                row.Label = Label(UiText.Body, UiTone.Text);
                row.Label.Text = row.Word;

                Button button = new Button();
                button.Content = row.Label;
                button.Template = Flat;
                button.Background = row.Fill;
                button.BorderThickness = new Thickness(0d);
                button.Padding = new Thickness(10d, 6d, 10d, 6d);
                button.Focusable = false;
                button.Cursor = Cursors.Hand;
                button.Tag = row.Word;
                button.Margin = new Thickness(0d, 1d, 0d, 0d);
                button.Click += OnRowClick;

                WordRow captured = row;
                button.MouseEnter += delegate
                {
                    if (!captured.Selected) WpfMotion.Tint(captured.Fill, UiTone.Control);
                };
                button.MouseLeave += delegate
                {
                    captured.Fill.Color = captured.Selected
                        ? WpfTheme.WpfColor(UiTone.AccentSoft)
                        : Colors.Transparent;
                };

                row.Button = button;
                _listPanel.Children.Add(button);
                _rows.Add(row);
            }
        }

        private static bool SameWords(string[] left, string[] right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null) return false;
            if (left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i]) return false;
            }
            return true;
        }

        private static void FillDefinitions(StackPanel panel, string[] definitions)
        {
            panel.Children.Clear();
            if (definitions == null) return;
            for (int i = 0; i < definitions.Length; i++)
            {
                string line = definitions[i];
                if (string.IsNullOrEmpty(line)) continue;
                TextBlock block = WpfTheme.Text("·  " + line, UiText.Body);
                block.Foreground = WpfTheme.Brush(UiTone.Text);
                block.Margin = new Thickness(0d, 0d, 0d, 7d);
                panel.Children.Add(block);
            }
        }

        private Button BuildRevealButton()
        {
            SolidColorBrush fill = WpfTheme.MutableBrush(UiTone.Accent);

            var content = new StackPanel();
            content.Orientation = Orientation.Horizontal;
            content.HorizontalAlignment = HorizontalAlignment.Center;
            content.VerticalAlignment = VerticalAlignment.Center;

            TextBlock label = Label(UiText.Body, UiTone.Surface);
            label.Text = "显示答案";
            content.Children.Add(label);

            var cap = new Border();
            cap.Background = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
            cap.CornerRadius = new CornerRadius(5d);
            cap.Padding = new Thickness(7d, 1d, 7d, 1d);
            cap.Margin = new Thickness(10d, 0d, 0d, 0d);
            cap.VerticalAlignment = VerticalAlignment.Center;
            TextBlock capText = Label(UiText.Caption, UiTone.Surface);
            capText.Text = "Space";
            cap.Child = capText;
            content.Children.Add(cap);

            var button = new Button();
            button.Content = content;
            button.Template = Flat;
            button.Background = fill;
            button.BorderThickness = new Thickness(0d);
            button.Padding = new Thickness(22d, 10d, 18d, 10d);
            button.MinWidth = 190d;
            button.Focusable = false;
            button.Cursor = Cursors.Hand;
            HoverTint(button, fill, WpfTheme.WpfColor(UiTone.Accent), UiTone.Hover);
            button.Click += delegate { Raise(ReviewCommand.Reveal, ""); };
            return button;
        }

        private static TextBlock Label(UiText role, UiTone tone, bool latin = false)
        {
            TextBlock block = WpfTheme.Text("", role, latin);
            block.Foreground = WpfTheme.Brush(tone);
            block.TextWrapping = TextWrapping.NoWrap;
            block.TextTrimming = TextTrimming.CharacterEllipsis;
            block.VerticalAlignment = VerticalAlignment.Center;
            return block;
        }

        private static Button TabButton(string text, SolidColorBrush fill, out TextBlock label)
        {
            label = Label(UiText.Body, UiTone.SecondaryText);
            label.Text = text;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.TextAlignment = TextAlignment.Center;

            var button = new Button();
            button.Content = label;
            button.Template = Flat;
            button.Background = fill;
            button.BorderThickness = new Thickness(0d);
            button.Padding = new Thickness(18d, 4d, 18d, 4d);
            button.MinWidth = 68d;
            button.Height = 26d;
            button.Focusable = false;
            button.Cursor = Cursors.Hand;
            return button;
        }

        private static Button TextButton(string text, UiText role, UiTone textTone, UiTone idle, UiTone hover,
            double padX, double padY, ControlTemplate template, out SolidColorBrush fill)
        {
            fill = WpfTheme.MutableBrush(idle);
            TextBlock label = Label(role, textTone);
            label.Text = text;
            label.HorizontalAlignment = HorizontalAlignment.Center;

            var button = new Button();
            button.Content = label;
            button.Template = template;
            button.Background = fill;
            button.BorderThickness = new Thickness(0d);
            button.Padding = new Thickness(padX, padY, padX, padY);
            button.Focusable = false;
            button.Cursor = Cursors.Hand;
            HoverTint(button, fill, WpfTheme.WpfColor(idle), hover);
            return button;
        }

        private static Border QuotaPill(TextBlock label, out Border track, out Border fill)
        {
            track = new Border();
            track.Width = 54d;
            track.Height = 4d;
            track.CornerRadius = new CornerRadius(2d);
            track.Background = WpfTheme.Brush(UiTone.Hairline);
            track.VerticalAlignment = VerticalAlignment.Center;
            track.Margin = new Thickness(7d, 0d, 0d, 0d);

            fill = new Border();
            fill.Width = 0d;
            fill.Height = 4d;
            fill.CornerRadius = new CornerRadius(2d);
            fill.Background = WpfTheme.Brush(UiTone.Accent);
            fill.HorizontalAlignment = HorizontalAlignment.Left;
            track.Child = fill;

            var row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            row.Children.Add(label);
            row.Children.Add(track);

            var pill = new Border();
            pill.Background = WpfTheme.Brush(UiTone.Control);
            pill.CornerRadius = new CornerRadius(11d);
            pill.Padding = new Thickness(10d, 2d, 12d, 2d);
            pill.Child = row;
            pill.HorizontalAlignment = HorizontalAlignment.Left;
            pill.VerticalAlignment = VerticalAlignment.Center;
            return pill;
        }

        private static void FillProgress(Border track, Border fill, int used, int limit)
        {
            if (track == null || fill == null) return;
            double width = track.Width;
            if (double.IsNaN(width) || width <= 0d) width = 54d;
            double fraction = limit <= 0 ? 0d : Math.Min(1d, Math.Max(0d, used / (double)limit));
            fill.Width = Math.Round(width * fraction);
        }

        private static void SetEnabled(Button button, bool enabled)
        {
            if (button == null) return;
            button.IsEnabled = enabled;
            button.Opacity = enabled ? 1d : 0.45d;
        }

        private static void HoverTint(UIElement element, SolidColorBrush fill, Color idle, UiTone hover)
        {
            element.MouseEnter += delegate { WpfMotion.Tint(fill, hover); };
            element.MouseLeave += delegate { fill.Color = idle; };
        }

        private static ControlTemplate BuildTemplate(double radius)
        {
            var border = new FrameworkElementFactory(typeof(Border));
            border.Name = "Chrome";
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
            border.SetValue(UIElement.SnapsToDevicePixelsProperty, true);

            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
            presenter.SetValue(FrameworkElement.MarginProperty, new TemplateBindingExtension(Control.PaddingProperty));
            border.AppendChild(presenter);

            var template = new ControlTemplate(typeof(Button));
            template.VisualTree = border;
            template.Seal();
            return template;
        }

        // ------------------------------------------------------------------ parts

        private sealed class WordRow
        {
            internal string Word = "";
            internal Button Button;
            internal SolidColorBrush Fill;
            internal TextBlock Label;
            internal bool Selected;
        }

        private sealed class Tactile
        {
            internal Button Button;
            internal SolidColorBrush Fill;
            internal TextBlock Sub;

            internal Tactile(string title, string subtitle, Brush text, UiTone idle, UiTone hover)
            {
                Fill = WpfTheme.MutableBrush(idle);

                var stack = new StackPanel();
                stack.HorizontalAlignment = HorizontalAlignment.Center;
                stack.VerticalAlignment = VerticalAlignment.Center;

                TextBlock head = Label(UiText.Body, UiTone.Text);
                head.Text = title;
                head.Foreground = text;
                head.TextAlignment = TextAlignment.Center;
                head.HorizontalAlignment = HorizontalAlignment.Center;
                stack.Children.Add(head);

                Sub = Label(UiText.Caption, UiTone.Text);
                Sub.Text = subtitle;
                Sub.Foreground = text;
                Sub.Opacity = 0.72d;
                Sub.TextAlignment = TextAlignment.Center;
                Sub.HorizontalAlignment = HorizontalAlignment.Center;
                Sub.Margin = new Thickness(0d, 1d, 0d, 0d);
                stack.Children.Add(Sub);

                Button = new Button();
                Button.Content = stack;
                Button.Template = Flat;
                Button.Background = Fill;
                Button.BorderThickness = new Thickness(0d);
                Button.Padding = new Thickness(10d, 8d, 10d, 8d);
                Button.MinHeight = 52d;
                Button.Focusable = false;
                Button.Cursor = Cursors.Hand;
                HoverTint(Button, Fill, WpfTheme.WpfColor(idle), hover);
            }
        }
    }
}