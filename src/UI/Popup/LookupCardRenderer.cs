using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using ScreenDict.Core;

namespace ScreenDict.UI.Popup
{
    /// <summary>Which window owns the card; only the chrome details differ.</summary>
    internal enum CardHost
    {
        CapturePopup,
        QuickLauncher
    }

    /// <summary>Hit-test result, in card-local coordinates.</summary>
    internal enum CardHit
    {
        None,
        Header,
        Close,
        Copy,
        Retry,
        Expand,
        Save,
        Audio
    }

    /// <summary>Content mode of the card; shared by the GDI renderer and the WPF view.</summary>
    internal enum LookupCardMode
    {
        None,
        Word,
        Sentence,
        Error,
        Loading
    }

    /// <summary>
    /// Handle-less lookup card: layout, measurement, painting, hit-testing, scrolling and
    /// expand/collapse. The card origin is (0, 0); the host positions the window, clips the
    /// Graphics and converts mouse points to card-local coordinates.
    /// </summary>
    internal sealed class LookupCardRenderer : IDisposable
    {
        private sealed class DrawItem
        {
            public readonly string Text;
            public readonly Font Font;
            public readonly Color Color;
            public readonly RectangleF Bounds;

            public DrawItem(string text, Font font, Color color, RectangleF bounds)
            {
                Text = text;
                Font = font;
                Color = color;
                Bounds = bounds;
            }
        }

        private readonly CardHost _host;
        private readonly List<DrawItem> _contentItems = new List<DrawItem>();

        private LookupCardMode _mode;
        private WordEntry _word;
        private string _rawContext = "";
        private string _sentenceOriginal = "";
        private string _sentenceTranslation = "";
        private ErrorCode _errorCode;
        private string _errorMessage = "";
        private string _errorOriginal = "";
        private string _badge = "";
        private string _status = "";
        private string _loadingMessage = "";
        private bool _expanded;
        private bool _saved;
        private bool _stale;
        private bool _wordFallback;
        private bool _canRetry;
        private bool _retryDown;
        private bool _retrySubmitted;

        private int _dpi = 96;
        private float _scale = 1f;
        private int _clientWidth;
        private int _headerHeight;
        private int _contentHeight;
        private int _viewportHeight;
        private int _totalHeight;
        private int _maxHeight;
        private int _scroll;
        private int _titleHeight;
        private int _subHeight;
        private int _titleTop;
        private CardHit _hover = CardHit.None;

        private Rectangle _contentRect;
        private Rectangle _footerRect;
        private Rectangle _starRect;
        private Rectangle _audioRect;
        private Rectangle _expandRect;
        private Rectangle _retryRect;
        private Rectangle _closeRect;
        private Rectangle _copyRect;

        private PopupFonts _fonts;
        private Bitmap _measureBitmap;
        private Graphics _measureGraphics;

        private StringFormat _formatLeft;
        private StringFormat _formatCenter;
        private StringFormat _formatLeftMiddle;

        internal LookupCardRenderer(CardHost host)
        {
            _host = host;
            _formatLeft = CreateFormat(StringAlignment.Near, StringAlignment.Near);
            _formatCenter = CreateFormat(StringAlignment.Center, StringAlignment.Center);
            _formatLeftMiddle = CreateFormat(StringAlignment.Near, StringAlignment.Center);
        }

        internal void Reset(int generation)
        {
            // The host owns staleness checks; the renderer holds no pending work.
            _mode = LookupCardMode.None;
            _word = null;
            _rawContext = "";
            _sentenceOriginal = "";
            _sentenceTranslation = "";
            _errorCode = ErrorCode.None;
            _errorMessage = "";
            _errorOriginal = "";
            _badge = "";
            _status = "";
            _loadingMessage = "";
            _expanded = false;
            _saved = false;
            _stale = false;
            _wordFallback = false;
            _canRetry = false;
            _retryDown = false;
            _retrySubmitted = false;
            _scroll = 0;
            _hover = CardHit.None;
            _contentItems.Clear();
            _starRect = Rectangle.Empty;
            _audioRect = Rectangle.Empty;
            _expandRect = Rectangle.Empty;
            _retryRect = Rectangle.Empty;
            _closeRect = Rectangle.Empty;
            _copyRect = Rectangle.Empty;
        }

        internal void SetLoading(string message)
        {
            _mode = LookupCardMode.Loading;
            _loadingMessage = string.IsNullOrEmpty(message) ? "正在查询…" : message;
        }

        internal void SetWord(WordEntry word, string context, bool saved, string source, bool isStale)
        {
            _mode = LookupCardMode.Word;
            _word = word;
            _rawContext = context ?? "";
            _badge = source ?? "";
            _saved = saved;
            _stale = isStale || IsStaleBadge(_badge);
            _canRetry = false;
        }

        internal void SetSentence(string original, string translation, string source, bool isStale, bool wordFallback)
        {
            _mode = LookupCardMode.Sentence;
            _word = null;
            _sentenceOriginal = original ?? "";
            _sentenceTranslation = translation ?? "";
            _badge = source ?? "";
            _stale = isStale || IsStaleBadge(_badge);
            _wordFallback = wordFallback;
            _canRetry = false;
        }

        internal void SetError(ErrorCode error, string message, string original, bool canRetry)
        {
            _mode = LookupCardMode.Error;
            _word = null;
            _errorCode = error;
            _errorMessage = message ?? "";
            _errorOriginal = original ?? "";
            _badge = "";
            _stale = false;
            _canRetry = canRetry;
            _retryDown = false;
        }

        /// <summary>
        /// Lays the card out for the given monitor DPI. <paramref name="widthPx"/> is the width
        /// budget (work area minus the host margin) and <paramref name="maxHeightPx"/> the height
        /// budget; returns the size the host must give the card.
        /// </summary>
        internal Size Measure(int dpi, int widthPx, int maxHeightPx)
        {
            _dpi = dpi <= 0 ? 96 : dpi;
            _scale = Math.Max(0.5f, _dpi / 96f);
            if (_fonts == null) _fonts = new PopupFonts(_scale);
            _fonts.Rebuild(_scale);

            int available = Math.Max(S(200), widthPx);
            _maxHeight = Math.Min(maxHeightPx, S(480));
            if (_maxHeight < S(100)) _maxHeight = S(100);

            _clientWidth = Math.Min(S(DesiredWidth()), available);
            if (_clientWidth < S(220)) _clientWidth = Math.Min(S(220), available);

            BuildLayout();
            return new Size(_clientWidth, _totalHeight);
        }

        internal void Paint(Graphics graphics)
        {
            if (_mode == LookupCardMode.None || _fonts == null || _clientWidth <= 0 || _totalHeight <= 0) return;

            Graphics g = graphics;
            PopupTheme.Prepare(g);
            g.Clear(PopupTheme.Background);

            if (_viewportHeight > 0)
            {
                g.SetClip(_contentRect, CombineMode.Intersect);
                foreach (DrawItem item in _contentItems)
                {
                    if (item.Bounds.Bottom < _contentRect.Top - 2 || item.Bounds.Top > _contentRect.Bottom + 2) continue;
                    using (var brush = new SolidBrush(item.Color))
                    {
                        g.DrawString(item.Text, item.Font, brush, item.Bounds, PopupTheme.LineFormat);
                    }
                }
                g.ResetClip();
            }

            PaintFooter(g);
            PaintHeader(g);
            PaintChromeButtons(g);
            PaintRetryButton(g);
            PaintScrollbar(g);
            PaintBorder(g);
        }

        internal CardHit HitTest(Point cardPoint)
        {
            if (_closeRect.Contains(cardPoint)) return CardHit.Close;
            // Hit even when the payload is empty: the host must not start a drag there.
            if (_copyRect.Contains(cardPoint)) return CardHit.Copy;
            if (_mode == LookupCardMode.Error && _canRetry && !_retrySubmitted && _retryRect.Contains(cardPoint))
            {
                return CardHit.Retry;
            }
            if (_mode == LookupCardMode.Word)
            {
                if (_starRect.Contains(cardPoint)) return CardHit.Save;
                if (_audioRect.Contains(cardPoint)) return CardHit.Audio;
                if (_expandRect.Contains(cardPoint)) return CardHit.Expand;
            }
            return CardHit.Header;
        }

        /// <summary>True when the point lands on the scrollbar track (page-scroll, not drag).</summary>
        internal bool IsScrollbarHit(Point cardPoint)
        {
            return ScrollbarRect.Contains(cardPoint);
        }

        internal bool SetHover(CardHit hit)
        {
            if (_hover == hit) return false;
            _hover = hit;
            return true;
        }

        internal bool SetRetryDown(bool down)
        {
            if (_retryDown == down) return false;
            _retryDown = down;
            return true;
        }

        /// <summary>One shot: a double click must not queue a second retry generation.</summary>
        internal void MarkRetrySubmitted()
        {
            _retrySubmitted = true;
            _retryDown = false;
            _hover = CardHit.None;
        }

        internal bool RetryDown
        {
            get { return _retryDown; }
        }

        internal bool Saved
        {
            get { return _saved; }
        }

        internal bool IsLoading
        {
            get { return _mode == LookupCardMode.Loading; }
        }

        internal bool IsWord
        {
            get { return _mode == LookupCardMode.Word; }
        }

        internal LookupCardMode Mode
        {
            get { return _mode; }
        }

        /// <summary>Which host owns the card; the WPF view uses it for chrome details.</summary>
        internal CardHost Host
        {
            get { return _host; }
        }

        /// <summary>Raw context (selection or supplied text) behind the card.</summary>
        internal string Context
        {
            get { return _rawContext; }
        }

        internal string SentenceOriginal
        {
            get { return _sentenceOriginal; }
        }

        internal string SentenceTranslation
        {
            get { return _sentenceTranslation; }
        }

        internal ErrorCode Error
        {
            get { return _errorCode; }
        }

        internal string ErrorMessage
        {
            get { return _errorMessage; }
        }

        internal string ErrorOriginal
        {
            get { return _errorOriginal; }
        }

        /// <summary>Raw source badge; "stale" is rendered as the 可能过期 pill.</summary>
        internal string SourceBadge
        {
            get { return _badge; }
        }

        internal string StatusMessage
        {
            get { return _status; }
        }

        internal string LoadingMessage
        {
            get { return _loadingMessage; }
        }

        internal bool IsStale
        {
            get { return _stale; }
        }

        internal bool WordFallback
        {
            get { return _wordFallback; }
        }

        internal bool CanRetry
        {
            get { return _canRetry; }
        }

        internal bool RetrySubmitted
        {
            get { return _retrySubmitted; }
        }

        internal bool CanScroll
        {
            get { return _contentHeight > _viewportHeight + 1; }
        }

        /// <summary>Visible content band in card coordinates; its height is one scroll page.</summary>
        internal Rectangle ContentRect
        {
            get { return _contentRect; }
        }

        internal void ResetScroll()
        {
            _scroll = 0;
        }

        internal bool Scroll(int deltaPx)
        {
            if (!CanScroll) return false;
            int max = _contentHeight - _viewportHeight;
            int next = _scroll + deltaPx;
            if (next < 0) next = 0;
            if (next > max) next = max;
            if (next == _scroll) return false;
            _scroll = next;
            BuildLayout();
            return true;
        }

        internal bool SetExpanded(bool expanded)
        {
            if (_mode != LookupCardMode.Word || _expanded == expanded) return false;
            _expanded = expanded;
            if (!expanded) _scroll = 0;
            return true;
        }

        internal string GetCopyText()
        {
            switch (_mode)
            {
                case LookupCardMode.Word:
                    if (_word == null) return "";
                    var lines = new List<string>();
                    // The launcher copies the meanings only; the capture card keeps the headword.
                    if (_host == CardHost.CapturePopup && !string.IsNullOrEmpty(_word.Word))
                    {
                        lines.Add(_word.Word);
                    }
                    string[] definitions = _word.Definitions;
                    if (definitions != null)
                    {
                        for (int i = 0; i < definitions.Length; i++)
                        {
                            string definition = definitions[i];
                            if (!string.IsNullOrEmpty(definition) && definition.Trim().Length > 0)
                            {
                                lines.Add(definition.Trim());
                            }
                        }
                    }
                    return string.Join("\r\n", lines.ToArray());
                case LookupCardMode.Sentence:
                    return _sentenceTranslation ?? "";
                case LookupCardMode.Error:
                    // The capture card copies the failed selection; the launcher keeps the clipboard.
                    return _host == CardHost.CapturePopup ? (_errorOriginal ?? "") : "";
                default:
                    return "";
            }
        }

        internal WordEntry CurrentWord
        {
            get { return _word; }
        }

        internal bool Expanded
        {
            get { return _expanded; }
        }

        internal void SetSavedState(bool saved)
        {
            _saved = saved;
        }

        internal void SetStatusMessage(string message)
        {
            _status = message ?? "";
        }

        private bool CanCopy
        {
            get { return GetCopyText().Length > 0; }
        }

        private Rectangle ScrollbarRect
        {
            get
            {
                if (!CanScroll || _viewportHeight <= S(10)) return Rectangle.Empty;
                return new Rectangle(_clientWidth - S(12), _contentRect.Top, S(12), _viewportHeight);
            }
        }

        private int DesiredWidth()
        {
            switch (_mode)
            {
                case LookupCardMode.Sentence:
                    return 460;
                case LookupCardMode.Error:
                    return 430;
                case LookupCardMode.Loading:
                    return 240;
                default:
                    // Wide enough for a word title next to five chrome buttons.
                    return 440;
            }
        }

        private void BuildLayout()
        {
            EnsureMeasure();
            if (_fonts == null) _fonts = new PopupFonts(_scale);
            _fonts.Rebuild(_scale);

            Graphics g = _measureGraphics;
            _contentItems.Clear();

            int pad = S(14);
            int inner = _clientWidth - pad * 2;
            int footerHeight = S(28);
            int y = 0;

            _starRect = Rectangle.Empty;
            _audioRect = Rectangle.Empty;
            _expandRect = Rectangle.Empty;
            _retryRect = Rectangle.Empty;

            // Close (x) is always right-most; the copy button sits next to it. The launcher
            // already owns a close button, so its card starts with copy.
            int btnWidth = S(30);
            int btnHeight = S(26);
            int gap = S(4);
            int buttonTop = S(10);
            if (_host == CardHost.QuickLauncher)
            {
                _closeRect = Rectangle.Empty;
                _copyRect = new Rectangle(_clientWidth - pad - btnWidth, buttonTop, btnWidth, btnHeight);
            }
            else
            {
                _closeRect = new Rectangle(_clientWidth - pad - btnWidth, buttonTop, btnWidth, btnHeight);
                _copyRect = new Rectangle(_closeRect.X - gap - btnWidth, buttonTop, btnWidth, btnHeight);
            }

            if (_mode == LookupCardMode.Word)
            {
                buttonTop = S(12);
                _closeRect.Y = buttonTop;
                _copyRect.Y = buttonTop;
                _expandRect = new Rectangle(_copyRect.X - gap - btnWidth, buttonTop, btnWidth, btnHeight);
                _audioRect = new Rectangle(_expandRect.X - gap - btnWidth, buttonTop, btnWidth, btnHeight);
                _starRect = new Rectangle(_audioRect.X - gap - btnWidth, buttonTop, btnWidth, btnHeight);

                _titleTop = S(10);
                _titleHeight = LineHeight(g, _fonts.Word);
                _subHeight = LineHeight(g, _fonts.Phone);

                int header = _titleTop + _titleHeight + S(2);
                if (BuildPhoneText(_word).Length > 0) header += _subHeight + S(2);
                header += S(8);
                _headerHeight = Math.Max(header, buttonTop + btnHeight + S(10));

                y = BuildWordContent(g, pad, inner);
            }
            else if (_mode == LookupCardMode.Loading)
            {
                // One-row card: indicator + message, no body to measure.
                buttonTop = S(8);
                _closeRect.Y = buttonTop;
                _copyRect.Y = buttonTop;
                _titleTop = S(10);
                _titleHeight = LineHeight(g, _fonts.Body);
                _subHeight = 0;
                _headerHeight = Math.Max(_titleTop * 2 + _titleHeight, buttonTop + btnHeight + S(8));
                y = 0;
            }
            else
            {
                _titleTop = S(12);
                _titleHeight = LineHeight(g, _fonts.Title);
                _subHeight = 0;
                _headerHeight = Math.Max(_titleTop + _titleHeight + S(10), buttonTop + btnHeight + S(10));

                if (_mode == LookupCardMode.Error && _canRetry)
                {
                    _retryRect = new Rectangle(_copyRect.X - S(8) - S(58), S(10), S(58), S(26));
                }

                if (_mode == LookupCardMode.Sentence)
                {
                    y = AddSection(g, "原文", y);
                    y = AddWrapped(g, _sentenceOriginal, _fonts.Sentence, PopupTheme.TextPrimary, pad, inner, 0, y, 2);
                    y += S(8);
                    y = AddSection(g, "译文", y);
                    bool hasTranslation = !string.IsNullOrEmpty(_sentenceTranslation);
                    y = AddWrapped(g, hasTranslation ? _sentenceTranslation : "（无译文）",
                        _fonts.Sentence, hasTranslation ? PopupTheme.TextPrimary : PopupTheme.Hint, pad, inner, 0, y, 2);
                }
                else
                {
                    string reason = !string.IsNullOrEmpty(_errorMessage) ? _errorMessage : PopupForm.ErrorText(_errorCode);
                    y = AddWrapped(g, reason, _fonts.Body, PopupTheme.Error, pad, inner, 0, y, 2);
                    if (!string.IsNullOrEmpty(_errorOriginal))
                    {
                        y += S(8);
                        y = AddSection(g, "原文", y);
                        y = AddWrapped(g, _errorOriginal, _fonts.BodySmall, PopupTheme.TextSecondary,
                            pad, inner, 6, y, 1);
                    }
                }
            }

            _contentHeight = y;
            int maxContent = _maxHeight - _headerHeight - footerHeight;
            if (maxContent < S(40)) maxContent = S(40);
            if (maxContent < _fonts.Body.Height * 2) maxContent = _fonts.Body.Height * 2;
            _viewportHeight = Math.Min(Math.Max(0, _contentHeight), maxContent);

            int maxScroll = Math.Max(0, _contentHeight - _viewportHeight);
            if (_scroll > maxScroll) _scroll = maxScroll;
            if (_scroll < 0) _scroll = 0;

            float offset = _headerHeight - _scroll;
            for (int i = 0; i < _contentItems.Count; i++)
            {
                DrawItem item = _contentItems[i];
                _contentItems[i] = new DrawItem(item.Text, item.Font, item.Color,
                    new RectangleF(item.Bounds.X, item.Bounds.Y + offset, item.Bounds.Width, item.Bounds.Height));
            }

            _contentRect = new Rectangle(0, _headerHeight, _clientWidth, _viewportHeight);
            _footerRect = new Rectangle(0, _headerHeight + _viewportHeight, _clientWidth, footerHeight);
            _totalHeight = _headerHeight + _viewportHeight + footerHeight;
            if (_totalHeight > _maxHeight) _totalHeight = _maxHeight;
        }

        private int BuildWordContent(Graphics g, int pad, int inner)
        {
            int y = 0;
            WordEntry word = _word;
            if (word == null)
            {
                return AddWrapped(g, "未找到该词", _fonts.Body, PopupTheme.Hint, pad, inner, 1, y, 1);
            }

            if (!_expanded)
            {
                int shown = 0;
                string[] definitions = word.Definitions;
                if (definitions != null)
                {
                    for (int i = 0; i < definitions.Length && shown < 3; i++)
                    {
                        string definition = definitions[i];
                        if (string.IsNullOrEmpty(definition) || definition.Trim().Length == 0) continue;
                        string line = PopupTheme.Ellipsize(g, "·  " + definition.Trim(), _fonts.Body, inner);
                        int lineHeight = LineHeight(g, _fonts.Body);
                        _contentItems.Add(new DrawItem(line, _fonts.Body, PopupTheme.TextPrimary,
                            new RectangleF(pad, y, inner, lineHeight)));
                        y += lineHeight + S(2);
                        shown++;
                    }
                }

                if (shown == 0)
                {
                    int lineHeight = LineHeight(g, _fonts.Body);
                    _contentItems.Add(new DrawItem("暂无释义", _fonts.Body, PopupTheme.Hint,
                        new RectangleF(pad, y, inner, lineHeight)));
                    y += lineHeight;
                }

                string forms = BuildCompactForms(word);
                if (forms.Length > 0)
                {
                    y += S(3);
                    int lineHeight = LineHeight(g, _fonts.BodySmall);
                    _contentItems.Add(new DrawItem(
                        PopupTheme.Ellipsize(g, forms, _fonts.BodySmall, inner), _fonts.BodySmall,
                        PopupTheme.TextSecondary, new RectangleF(pad, y, inner, lineHeight)));
                    y += lineHeight;
                }
                return y;
            }

            bool wroteSection = false;
            if (word.Definitions != null && word.Definitions.Length > 0)
            {
                y = AddSection(g, "释义", y);
                wroteSection = true;
                foreach (string definition in word.Definitions)
                {
                    if (string.IsNullOrEmpty(definition)) continue;
                    y = AddWrapped(g, "·  " + definition, _fonts.Body, PopupTheme.TextPrimary,
                        pad, inner, 0, y, 1);
                    y += S(4);
                }
            }

            if (word.Forms != null && word.Forms.Length > 0)
            {
                y = AddSection(g, "词形", y);
                wroteSection = true;
                foreach (TextPair form in word.Forms)
                {
                    string line = string.IsNullOrEmpty(form.Meaning)
                        ? form.Text
                        : form.Text + "  ·  " + form.Meaning;
                    y = AddWrapped(g, line, _fonts.Body, PopupTheme.TextPrimary, pad, inner, 2, y, 1);
                    y += S(2);
                }
            }

            if (word.Examples != null && word.Examples.Length > 0)
            {
                y = AddSection(g, "例句", y);
                wroteSection = true;
                foreach (TextPair example in word.Examples)
                {
                    y = AddWrapped(g, example.Text, _fonts.Body, PopupTheme.TextPrimary,
                        pad, inner, 3, y, 1);
                    y = AddWrapped(g, example.Meaning, _fonts.BodySmall, PopupTheme.TextSecondary,
                        pad + S(8), inner - S(8), 2, y, 1);
                    y += S(5);
                }
            }

            if (word.Synonyms != null && word.Synonyms.Length > 0)
            {
                y = AddSection(g, "同义词", y);
                wroteSection = true;
                y = AddWrapped(g, string.Join("、", word.Synonyms), _fonts.Body, PopupTheme.TextPrimary,
                    pad, inner, 3, y, 1);
            }

            if (word.Phrases != null && word.Phrases.Length > 0)
            {
                y = AddSection(g, "短语", y);
                wroteSection = true;
                foreach (TextPair phrase in word.Phrases)
                {
                    y = AddWrapped(g, phrase.Text, _fonts.Body, PopupTheme.TextPrimary, pad, inner, 2, y, 1);
                    y = AddWrapped(g, phrase.Meaning, _fonts.BodySmall, PopupTheme.TextSecondary,
                        pad + S(8), inner - S(8), 2, y, 1);
                    y += S(3);
                }
            }

            if (!string.IsNullOrEmpty(_rawContext))
            {
                y = AddSection(g, "语境", y);
                wroteSection = true;
                y = AddWrapped(g, _rawContext, _fonts.BodySmall, PopupTheme.TextSecondary, pad, inner, 4, y, 1);
            }

            if (!wroteSection)
            {
                y = AddWrapped(g, "暂无更多内容", _fonts.Body, PopupTheme.Hint, pad, inner, 1, y, 1);
            }
            return y;
        }

        private int AddSection(Graphics g, string title, int y)
        {
            y += S(7);
            int lineHeight = LineHeight(g, _fonts.Section);
            int pad = S(14);
            _contentItems.Add(new DrawItem(title, _fonts.Section, PopupTheme.TextSecondary,
                new RectangleF(pad, y, _clientWidth - pad * 2, lineHeight)));
            return y + lineHeight + S(3);
        }

        private int AddWrapped(Graphics g, string text, Font font, Color color, int x, int maxWidth,
            int maxLines, int y, int lineGap)
        {
            if (string.IsNullOrEmpty(text)) return y;
            List<string> lines = PopupTheme.Wrap(g, text, font, maxWidth, maxLines);
            int lineHeight = LineHeight(g, font);
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i];
                if (line.Length == 0)
                {
                    y += lineHeight;
                    continue;
                }
                _contentItems.Add(new DrawItem(line, font, color, new RectangleF(x, y, maxWidth, lineHeight)));
                y += lineHeight + (i < lines.Count - 1 ? lineGap : 0);
            }
            return y;
        }

        private static int LineHeight(Graphics g, Font font)
        {
            int height = (int)Math.Ceiling(g.MeasureString("国Ag", font, PointF.Empty, PopupTheme.LineFormat).Height);
            return Math.Max(height, font.Height);
        }

        internal static string BuildPhoneText(WordEntry word)
        {
            if (word == null) return "";
            string us = word.UsPhone == null ? "" : word.UsPhone.Trim();
            string uk = word.UkPhone == null ? "" : word.UkPhone.Trim();
            if (us.Length > 0 && uk.Length > 0 && us != uk)
            {
                return "US /" + us.Trim('/') + "/   UK /" + uk.Trim('/') + "/";
            }
            string phone = us.Length > 0 ? us : uk;
            return phone.Length == 0 ? "" : "/" + phone.Trim('/') + "/";
        }

        /// <summary>The app reports a stale cache hit as sourceBadge "stale"; it maps to the 可能过期 pill.</summary>
        internal static bool IsStaleBadge(string badge)
        {
            return string.Equals(badge, "stale", StringComparison.OrdinalIgnoreCase);
        }

        internal static string BuildCompactForms(WordEntry word)
        {
            if (word == null || word.Forms == null || word.Forms.Length == 0) return "";
            var parts = new List<string>();
            foreach (TextPair form in word.Forms)
            {
                if (form == null || string.IsNullOrEmpty(form.Text)) continue;
                parts.Add(string.IsNullOrEmpty(form.Meaning) ? form.Text : form.Text + " " + form.Meaning);
                if (parts.Count >= 4) break;
            }
            return string.Join("  ·  ", parts.ToArray());
        }

        internal string HintText()
        {
            if (_mode == LookupCardMode.Loading) return "Esc 取消";

            bool quick = _host == CardHost.QuickLauncher;
            var parts = new List<string>();
            // Copy is advertised only when something would actually reach the clipboard.
            if (CanCopy) parts.Add(quick ? "Ctrl+C 复制" : "C 复制");
            if (_mode == LookupCardMode.Word)
            {
                parts.Add(quick ? "Ctrl+S 收藏" : "S 收藏");
                parts.Add(quick ? "Ctrl+P 发音" : "P 发音");
                // The launcher has no expand button in its card chrome, so the hint stays static.
                parts.Add(quick ? "↑↓ 展开/滚动" : (_expanded ? "← 收起" : "→ 展开"));
            }
            parts.Add("Esc 关闭");
            return string.Join(" · ", parts.ToArray());
        }

        private void PaintHeader(Graphics g)
        {
            int pad = S(14);
            if (_mode == LookupCardMode.Loading)
            {
                int ring = S(14);
                int ringTop = _titleTop + Math.Max(0, (_titleHeight - ring) / 2);
                PopupTheme.DrawSpinner(g, new RectangleF(pad, ringTop, ring, ring), PopupTheme.Accent);

                int textX = pad + ring + S(9);
                int rightLimit = _copyRect.Width > 0 ? _copyRect.Left - S(6) : _clientWidth - pad;
                int textWidth = Math.Max(S(40), rightLimit - textX);
                using (var brush = new SolidBrush(PopupTheme.TextPrimary))
                {
                    g.DrawString(PopupTheme.Ellipsize(g, _loadingMessage, _fonts.Body, textWidth),
                        _fonts.Body, brush,
                        new RectangleF(textX, _titleTop, textWidth, _titleHeight), _formatLeftMiddle);
                }
                return;
            }

            if (_mode == LookupCardMode.Word)
            {
                float rightEdge = _starRect.Width > 0 ? _starRect.Left - S(8) : _clientWidth - pad;
                rightEdge -= PaintHeaderBadges(g, rightEdge);
                int titleMax = Math.Max(S(40), (int)Math.Round(rightEdge - pad));
                string title = _word != null && !string.IsNullOrEmpty(_word.Word) ? _word.Word : "未找到";
                using (var brush = new SolidBrush(PopupTheme.TextPrimary))
                {
                    g.DrawString(PopupTheme.Ellipsize(g, title, _fonts.Word, titleMax), _fonts.Word, brush,
                        new RectangleF(pad, _titleTop, titleMax, _titleHeight), _formatLeft);
                }

                string phone = BuildPhoneText(_word);
                if (phone.Length > 0)
                {
                    using (var brush = new SolidBrush(PopupTheme.TextSecondary))
                    {
                        g.DrawString(PopupTheme.Ellipsize(g, phone, _fonts.Phone, _clientWidth - pad * 2),
                            _fonts.Phone, brush,
                            new RectangleF(pad, _titleTop + _titleHeight + S(2), _clientWidth - pad * 2,
                                _subHeight), _formatLeft);
                    }
                }
                return;
            }

            bool isError = _mode == LookupCardMode.Error;
            float headerRight = _copyRect.Width > 0 ? _copyRect.Left - S(8) : _clientWidth - pad;
            headerRight -= PaintHeaderBadges(g, headerRight);
            string header = isError ? "查询失败" : "句子翻译";
            int headerWidth = Math.Max(S(40), (int)Math.Round(headerRight - pad));
            using (var brush = new SolidBrush(isError ? PopupTheme.Error : PopupTheme.TextPrimary))
            {
                g.DrawString(header, _fonts.Title, brush,
                    new RectangleF(pad, _titleTop, headerWidth, _titleHeight), _formatLeft);
            }
        }

        /// <summary>
        /// Draws the 可能过期 and 已回退翻译 pills right-aligned at <paramref name="rightEdge"/>,
        /// right to left; returns the total width they consumed.
        /// </summary>
        private float PaintHeaderBadges(Graphics g, float rightEdge)
        {
            float used = 0f;
            if (_stale)
            {
                used += PaintPill(g, "可能过期", rightEdge - used, PopupTheme.AccentSoft, PopupTheme.Accent);
            }
            if (_wordFallback)
            {
                used += PaintPill(g, "已回退翻译", rightEdge - used,
                    PopupTheme.ButtonBackground, PopupTheme.TextSecondary);
            }
            return used;
        }

        private float PaintPill(Graphics g, string text, float rightEdge, Color fill, Color textColor)
        {
            int padX = S(8);
            float width = PopupTheme.Measure(g, text, _fonts.Badge) + padX * 2;
            float height = S(18);
            float top = _titleTop + Math.Max(0f, (_titleHeight - height) / 2f);
            var pill = new Rectangle((int)Math.Round(rightEdge - width), (int)Math.Round(top),
                (int)Math.Round(width), (int)Math.Round(height));

            PopupTheme.FillRoundRect(g, pill, (int)Math.Round(height / 2f), fill);
            using (var brush = new SolidBrush(textColor))
            {
                g.DrawString(text, _fonts.Badge, brush, pill, _formatCenter);
            }
            return width + S(6);
        }

        private void PaintChromeButtons(Graphics g)
        {
            if (_mode == LookupCardMode.Word)
            {
                PaintIconButton(g, _starRect, CardHit.Save, _saved ? PopupTheme.Star : PopupTheme.TextSecondary);
                PaintIconButton(g, _audioRect, CardHit.Audio, PopupTheme.TextSecondary);
                PaintIconButton(g, _expandRect, CardHit.Expand, PopupTheme.TextSecondary);
            }
            bool canCopy = CanCopy;
            PaintIconButton(g, _copyRect, CardHit.Copy, canCopy ? PopupTheme.TextSecondary : PopupTheme.Hint);
            PaintIconButton(g, _closeRect, CardHit.Close, PopupTheme.TextSecondary);
        }

        private void PaintIconButton(Graphics g, Rectangle rect, CardHit kind, Color iconColor)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            Color fill = _hover == kind ? PopupTheme.ButtonHover : PopupTheme.ButtonBackground;
            PopupTheme.FillRoundRect(g, rect, S(6), fill);

            int iconSize = S(15);
            int iconX = rect.X + (rect.Width - iconSize) / 2;
            int iconY = rect.Y + (rect.Height - iconSize) / 2;
            var iconBox = new RectangleF(iconX, iconY, iconSize, iconSize);

            switch (kind)
            {
                case CardHit.Save:
                    PopupTheme.DrawStar(g, iconBox, iconColor, _saved);
                    break;
                case CardHit.Audio:
                    PopupTheme.DrawSpeaker(g, iconBox, iconColor);
                    break;
                case CardHit.Close:
                    DrawCloseGlyph(g, iconBox, iconColor);
                    break;
                case CardHit.Copy:
                    DrawCopyGlyph(g, iconBox, iconColor, fill);
                    break;
                default:
                    PopupTheme.DrawArrow(g, iconBox, iconColor, _expanded);
                    break;
            }
        }

        private static void DrawCloseGlyph(Graphics g, RectangleF box, Color color)
        {
            float size = Math.Min(box.Width, box.Height);
            float inset = size * 0.3f;
            float stroke = PopupTheme.StrokeFor(size);
            using (var pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, box.X + inset, box.Y + inset, box.Right - inset, box.Bottom - inset);
                g.DrawLine(pen, box.Right - inset, box.Y + inset, box.X + inset, box.Bottom - inset);
            }
        }

        /// <summary>Two offset rounded sheets; the front sheet is filled with the button surface.</summary>
        private static void DrawCopyGlyph(Graphics g, RectangleF box, Color color, Color surface)
        {
            float size = Math.Min(box.Width, box.Height);
            float sheet = size * 0.66f;
            float stroke = PopupTheme.StrokeFor(size);
            var back = new RectangleF(box.X + size * 0.02f, box.Y + size * 0.08f, sheet, sheet);
            var front = new RectangleF(box.X + size * 0.32f, box.Y + size * 0.32f, sheet, sheet);
            int radius = Math.Max(2, (int)Math.Round(size * 0.16f));

            using (var pen = new Pen(color, stroke))
            using (GraphicsPath backPath = PopupTheme.RoundedPath(Rectangle.Round(back), radius))
            using (GraphicsPath frontPath = PopupTheme.RoundedPath(Rectangle.Round(front), radius))
            {
                g.DrawPath(pen, backPath);
                using (var brush = new SolidBrush(surface)) g.FillPath(brush, frontPath);
                g.DrawPath(pen, frontPath);
            }
        }

        private void PaintRetryButton(Graphics g)
        {
            if (!_canRetry || _retryRect.Width <= 0) return;

            Color fill = _retryDown ? PopupTheme.AccentPressed
                : _hover == CardHit.Retry ? PopupTheme.AccentHover
                : PopupTheme.Accent;
            PopupTheme.FillRoundRect(g, _retryRect, S(6), fill);
            using (var brush = new SolidBrush(Color.White))
            {
                g.DrawString("重试", _fonts.Button, brush, _retryRect, _formatCenter);
            }
        }

        private void PaintFooter(Graphics g)
        {
            Rectangle footer = _footerRect;
            if (footer.Height <= 0) return;

            using (var brush = new SolidBrush(PopupTheme.FooterBackground))
            {
                g.FillRectangle(brush, footer);
            }
            using (var pen = new Pen(PopupTheme.Divider))
            {
                g.DrawLine(pen, footer.Left, footer.Top, footer.Right, footer.Top);
            }

            int pad = S(14);
            float badgeWidth = 0f;
            if (!string.IsNullOrEmpty(_badge) && !IsStaleBadge(_badge))
            {
                string badgeText = PopupTheme.Ellipsize(g, _badge, _fonts.Badge, S(140));
                badgeWidth = PopupTheme.Measure(g, badgeText, _fonts.Badge) + S(14);
                float pillHeight = S(18);
                var pill = new RectangleF(_clientWidth - pad - badgeWidth,
                    footer.Top + (footer.Height - pillHeight) / 2f, badgeWidth, pillHeight);
                PopupTheme.FillRoundRect(g, Rectangle.Round(pill), S(4), PopupTheme.ButtonBackground);
                using (var brush = new SolidBrush(PopupTheme.TextSecondary))
                {
                    g.DrawString(badgeText, _fonts.Badge, brush, pill, _formatCenter);
                }
            }

            float leftWidth = _clientWidth - pad * 2 - (badgeWidth > 0 ? badgeWidth + S(8) : 0);
            if (leftWidth <= S(40)) return;

            bool hasStatus = !string.IsNullOrEmpty(_status);
            string text = hasStatus ? _status : HintText();
            Color color = hasStatus ? PopupTheme.Accent : PopupTheme.Hint;
            using (var brush = new SolidBrush(color))
            {
                g.DrawString(PopupTheme.Ellipsize(g, text, _fonts.Hint, leftWidth), _fonts.Hint, brush,
                    new RectangleF(pad, footer.Top, leftWidth, footer.Height), _formatLeftMiddle);
            }
        }

        private void PaintScrollbar(Graphics g)
        {
            if (!CanScroll || _viewportHeight <= S(10)) return;
            int max = _contentHeight - _viewportHeight;
            if (max <= 0) return;

            int trackTop = _contentRect.Top + S(2);
            int trackHeight = _viewportHeight - S(4);
            if (trackHeight <= 0) return;

            int thumbHeight = Math.Max(S(18), (int)(trackHeight * (_viewportHeight / (float)_contentHeight)));
            if (thumbHeight > trackHeight) thumbHeight = trackHeight;
            int thumbTop = trackTop + (int)((trackHeight - thumbHeight) * (_scroll / (float)max));
            var thumb = new Rectangle(_clientWidth - S(6), thumbTop, S(3), thumbHeight);
            PopupTheme.FillRoundRect(g, thumb, S(2), Color.FromArgb(210, PopupTheme.Hint));
        }

        private void PaintBorder(Graphics g)
        {
            var bounds = new Rectangle(0, 0, _clientWidth - 1, _totalHeight - 1);
            using (GraphicsPath path = PopupTheme.RoundedPath(bounds, S(10)))
            using (var pen = new Pen(PopupTheme.Border))
            {
                g.DrawPath(pen, path);
            }
        }

        private static StringFormat CreateFormat(StringAlignment horizontal, StringAlignment vertical)
        {
            var format = new StringFormat(StringFormat.GenericTypographic);
            format.FormatFlags |= StringFormatFlags.NoWrap;
            format.Alignment = horizontal;
            format.LineAlignment = vertical;
            return format;
        }

        private void EnsureMeasure()
        {
            if (_measureGraphics != null) return;
            _measureBitmap = new Bitmap(1, 1);
            _measureGraphics = Graphics.FromImage(_measureBitmap);
            _measureGraphics.SmoothingMode = SmoothingMode.AntiAlias;
            _measureGraphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        }

        private int S(int logical)
        {
            int value = (int)Math.Round(logical * _scale);
            return value < 1 ? 1 : value;
        }

        public void Dispose()
        {
            if (_fonts != null)
            {
                _fonts.Dispose();
                _fonts = null;
            }
            if (_measureGraphics != null)
            {
                _measureGraphics.Dispose();
                _measureGraphics = null;
            }
            if (_measureBitmap != null)
            {
                _measureBitmap.Dispose();
                _measureBitmap = null;
            }
            if (_formatLeft != null)
            {
                _formatLeft.Dispose();
                _formatLeft = null;
            }
            if (_formatCenter != null)
            {
                _formatCenter.Dispose();
                _formatCenter = null;
            }
            if (_formatLeftMiddle != null)
            {
                _formatLeftMiddle.Dispose();
                _formatLeftMiddle = null;
            }
        }
    }
}