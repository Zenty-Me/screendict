using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ScreenDict.Core;

namespace ScreenDict.UI.Popup
{
    /// <summary>
    /// Non-activating lookup / translation popup. It never takes foreground:
    /// clicks and shortcuts are handled while the source application keeps focus.
    /// </summary>
    public sealed class PopupForm : Form
    {
        private enum Mode
        {
            Word,
            Sentence,
            Error,
            Loading
        }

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

        private readonly List<DrawItem> _contentItems = new List<DrawItem>();
        private readonly HashSet<int> _consumedKeys = new HashSet<int>();

        private Mode _mode;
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
        private bool _canRetry;
        private bool _retryDown;
        private bool _retrySubmitted;

        private Rectangle _anchor;
        private Rectangle _workArea;
        private int _dpi = 96;
        private float _scale = 1f;
        private int _clientWidth = 400;
        private int _headerHeight;
        private int _contentHeight;
        private int _viewportHeight;
        private int _totalHeight;
        private int _maxHeight;
        private int _scroll;
        private int _titleHeight;
        private int _subHeight;
        private int _titleTop;
        private bool _probe;
        private bool _pendingFirstPaint;
        private bool _closePosted;
        private int _hoverButton = -1;

        private const int AnchorGapPx = 8;

        private Rectangle _contentRect;
        private Rectangle _footerRect;
        private Rectangle _starRect;
        private Rectangle _audioRect;
        private Rectangle _expandRect;
        private Rectangle _retryRect;

        private PopupFonts _fonts;
        private Bitmap _measureBitmap;
        private Graphics _measureGraphics;

        private StringFormat _formatLeft;
        private StringFormat _formatCenter;
        private StringFormat _formatLeftMiddle;

        private IntPtr _sourceForeground;
        private IntPtr _kbHook;
        private IntPtr _mouseHook;
        private IntPtr _winEventHook;
        private PopupNative.LowLevelProc _kbProc;
        private PopupNative.LowLevelProc _mouseProc;
        private PopupNative.WinEventProc _winEventProc;
        private bool _swallowingEsc;
        private Timer _escTimer;

        public PopupForm()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = PopupTheme.Background;
            ForeColor = PopupTheme.TextPrimary;
            Text = "ScreenDict";

            _formatLeft = CreateFormat(StringAlignment.Near, StringAlignment.Near);
            _formatCenter = CreateFormat(StringAlignment.Center, StringAlignment.Center);
            _formatLeftMiddle = CreateFormat(StringAlignment.Near, StringAlignment.Center);
        }

        public event EventHandler SaveRequested;

        public event EventHandler AudioRequested;

        public event EventHandler Dismissed;

        public event EventHandler<long> FirstResultPainted;

        /// <summary>Raised by the error card's retry button; the app starts a new lookup generation.</summary>
        public event EventHandler RetryRequested;

        public bool IsExpanded
        {
            get { return _expanded; }
        }

        public bool IsSaved
        {
            get { return _saved; }
        }

        public WordEntry CurrentWord
        {
            get { return _word; }
        }

        public void ShowWord(WordEntry entry, string rawContext, Rectangle anchorPhysicalRect, bool alreadySaved,
            string sourceBadge = "", IntPtr sourceWindow = default(IntPtr))
        {
            ShowWord(entry, rawContext, anchorPhysicalRect, alreadySaved, sourceBadge, sourceWindow, false);
        }

        public void ShowWord(WordEntry entry, string rawContext, Rectangle anchorPhysicalRect, bool alreadySaved,
            string sourceBadge, IntPtr sourceWindow, bool isStale)
        {
            _mode = Mode.Word;
            _word = entry;
            _rawContext = rawContext ?? "";
            _badge = sourceBadge ?? "";
            _saved = alreadySaved;
            _stale = isStale || IsStaleBadge(_badge);
            _canRetry = false;
            _status = "";
            _expanded = false;
            _scroll = 0;
            ShowInternal(anchorPhysicalRect, sourceWindow);
        }

        /// <summary>Point-anchored overload: <paramref name="inVocab"/> is the saved-to-vocab flag.</summary>
        public void ShowWord(WordEntry entry, Point anchor, bool inVocab)
        {
            ShowWord(entry, anchor, inVocab, false);
        }

        public void ShowWord(WordEntry entry, Point anchor, bool inVocab, bool isStale)
        {
            ShowWord(entry, "", AtPoint(anchor), inVocab, "", IntPtr.Zero, isStale);
        }

        public void ShowSentence(string originalText, string translatedText, Rectangle anchorPhysicalRect,
            string sourceBadge = "", IntPtr sourceWindow = default(IntPtr))
        {
            ShowSentence(originalText, translatedText, anchorPhysicalRect, sourceBadge, sourceWindow, false);
        }

        public void ShowSentence(string originalText, string translatedText, Rectangle anchorPhysicalRect,
            string sourceBadge, IntPtr sourceWindow, bool isStale)
        {
            _mode = Mode.Sentence;
            _word = null;
            _sentenceOriginal = originalText ?? "";
            _sentenceTranslation = translatedText ?? "";
            _badge = sourceBadge ?? "";
            _stale = isStale || IsStaleBadge(_badge);
            _canRetry = false;
            _status = "";
            _expanded = false;
            _scroll = 0;
            ShowInternal(anchorPhysicalRect, sourceWindow);
        }

        public void ShowSentence(string source, string translation, Point anchor)
        {
            ShowSentence(source, translation, anchor, false);
        }

        public void ShowSentence(string source, string translation, Point anchor, bool isStale)
        {
            ShowSentence(source, translation, AtPoint(anchor), "", IntPtr.Zero, isStale);
        }

        public void ShowError(ErrorCode error, string message, string originalText, Rectangle anchorPhysicalRect,
            IntPtr sourceWindow = default(IntPtr))
        {
            ShowError(error, message, originalText, anchorPhysicalRect, sourceWindow, false);
        }

        public void ShowError(ErrorCode error, string message, string originalText, Rectangle anchorPhysicalRect,
            IntPtr sourceWindow, bool canRetry)
        {
            _mode = Mode.Error;
            _word = null;
            _errorCode = error;
            _errorMessage = message ?? "";
            _errorOriginal = originalText ?? "";
            _badge = "";
            _stale = false;
            _canRetry = canRetry;
            _retryDown = false;
            _status = "";
            _expanded = false;
            _scroll = 0;
            ShowInternal(anchorPhysicalRect, sourceWindow);
        }

        public void ShowError(ErrorCode error, string message, Point anchor)
        {
            ShowError(error, message, anchor, false);
        }

        public void ShowError(ErrorCode error, string message, Point anchor, bool canRetry)
        {
            ShowError(error, message, "", AtPoint(anchor), IntPtr.Zero, canRetry);
        }

        /// <summary>
        /// Lightweight placeholder shown while OCR/network work is still running. It never raises
        /// <see cref="FirstResultPainted"/>, so timing only records the card that actually carries a result.
        /// </summary>
        public void ShowLoading(Rectangle anchorPhysicalRect, IntPtr sourceWindow = default(IntPtr))
        {
            ShowLoadingCore(anchorPhysicalRect, sourceWindow, "正在查询…");
        }

        public void ShowLoading(Point anchor, string message = "正在查询…")
        {
            ShowLoadingCore(AtPoint(anchor), IntPtr.Zero,
                string.IsNullOrEmpty(message) ? "正在查询…" : message);
        }

        private void ShowLoadingCore(Rectangle anchor, IntPtr sourceWindow, string message)
        {
            _mode = Mode.Loading;
            _word = null;
            _loadingMessage = message;
            _badge = "";
            _stale = false;
            _canRetry = false;
            _retryDown = false;
            _status = "";
            _expanded = false;
            _scroll = 0;
            ShowInternal(anchor, sourceWindow);
        }

        private static Rectangle AtPoint(Point point)
        {
            return new Rectangle(point.X, point.Y, 0, 0);
        }

        public void SetSavedState(bool saved)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<bool>(SetSavedState), saved);
                return;
            }
            _saved = saved;
            Invalidate();
        }

        public void SetStatusMessage(string message)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(SetStatusMessage), message);
                return;
            }
            _status = message ?? "";
            Invalidate();
        }

        /// <summary>Hides the popup without raising Dismissed (used by the app itself).</summary>
        public void Dismiss()
        {
            HideInternal(false);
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
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                return cp;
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

        private void ShowInternal(Rectangle anchor, IntPtr sourceWindow)
        {
            StopEscSwallow(false);

            _anchor = anchor;
            if (_anchor.Width <= 0 && _anchor.Height <= 0)
            {
                PopupNative.POINT cursor;
                if (PopupNative.GetCursorPos(out cursor)) _anchor = new Rectangle(cursor.X, cursor.Y, 0, 0);
            }

            _closePosted = false;
            _hoverButton = -1;
            _retryDown = false;
            _retrySubmitted = false;
            Cursor = Cursors.Default;
            EnsureMeasure();

            // Results arrive after OCR/network waits. If the user moved to another window meanwhile,
            // a popup here would cover that window and steal its keys, so the result is dropped.
            IntPtr currentFg = PopupNative.GetForegroundWindow();
            bool explicitSource = sourceWindow != IntPtr.Zero && sourceWindow != Handle;
            if (explicitSource && currentFg != IntPtr.Zero && currentFg != Handle && currentFg != sourceWindow)
            {
                HideInternal(false);
                return;
            }

            IntPtr boundSource = explicitSource
                ? sourceWindow
                : (currentFg == Handle ? IntPtr.Zero : currentFg);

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

            ProbeMonitor();
            _dpi = PopupNative.GetDpiForWindowSafe(Handle);
            _scale = Math.Max(0.5f, _dpi / 96f);
            Reflow();
            PlaceWindow(false);

            _pendingFirstPaint = _mode != Mode.Loading;
            if (!Visible) Show();
            PlaceWindow(true);
            PopupNative.ExcludeFromCapture(Handle);
            UpdateRegion();
            InstallHooks(boundSource);
            Invalidate();
        }

        private void ProbeMonitor()
        {
            if (_anchor.Width <= 0 && _anchor.Height <= 0) return;
            int x = _anchor.Left + _anchor.Width / 2;
            int y = _anchor.Top + _anchor.Height / 2;
            _probe = true;
            try
            {
                PopupNative.SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0,
                    PopupNative.SWP_NOSIZE | PopupNative.SWP_NOZORDER | PopupNative.SWP_NOACTIVATE);
            }
            finally
            {
                _probe = false;
            }
        }

        private void Reflow()
        {
            EnsureMeasure();
            _scale = Math.Max(0.5f, _dpi / 96f);
            if (_fonts == null) _fonts = new PopupFonts(_scale);

            Point center = _anchor.Width <= 0 && _anchor.Height <= 0
                ? _anchor.Location
                : new Point(_anchor.Left + _anchor.Width / 2, _anchor.Top + _anchor.Height / 2);

            Rectangle work = PopupNative.GetWorkArea(center);
            if (work.Width <= 0 || work.Height <= 0)
            {
                work = Screen.FromPoint(center).WorkingArea;
            }
            _workArea = work;

            _maxHeight = Math.Min(work.Height - S(24), S(480));
            if (_maxHeight < S(100)) _maxHeight = S(100);

            int available = Math.Max(S(200), work.Width - S(16));
            _clientWidth = Math.Min(S(DesiredWidth()), available);
            if (_clientWidth < S(220)) _clientWidth = Math.Min(S(220), available);

            BuildLayout();
        }

        private int DesiredWidth()
        {
            switch (_mode)
            {
                case Mode.Sentence:
                    return 460;
                case Mode.Error:
                    return 430;
                case Mode.Loading:
                    return 240;
                default:
                    return 400;
            }
        }

        private void PlaceWindow(bool show)
        {
            if (!IsHandleCreated) return;
            Rectangle work = _workArea;
            int x = _anchor.Left + (_anchor.Width - _clientWidth) / 2;
            int y = _anchor.Bottom + AnchorGapPx;

            if (y + _totalHeight > work.Bottom)
            {
                int above = _anchor.Top - _totalHeight - AnchorGapPx;
                y = above >= work.Top ? above : work.Bottom - _totalHeight;
            }
            if (y < work.Top) y = work.Top;

            int maxX = work.Right - _clientWidth;
            if (x > maxX) x = maxX;
            if (x < work.Left) x = work.Left;
            if (x < work.Left) x = work.Left;

            uint flags = PopupNative.SWP_NOACTIVATE | (show ? PopupNative.SWP_SHOWWINDOW : 0);
            PopupNative.SetWindowPos(Handle, PopupNative.HWND_TOPMOST, x, y, _clientWidth, _totalHeight, flags);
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

            if (_mode == Mode.Word)
            {
                int btnWidth = S(30);
                int btnHeight = S(26);
                int gap = S(4);
                int buttonTop = S(12);
                _expandRect = new Rectangle(_clientWidth - pad - btnWidth, buttonTop, btnWidth, btnHeight);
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
            else if (_mode == Mode.Loading)
            {
                // One-row card: indicator + message, no body to measure.
                _titleTop = S(10);
                _titleHeight = LineHeight(g, _fonts.Body);
                _subHeight = 0;
                _headerHeight = _titleTop * 2 + _titleHeight;
                y = 0;
            }
            else
            {
                _titleTop = S(12);
                _titleHeight = LineHeight(g, _fonts.Title);
                _subHeight = 0;
                _headerHeight = _titleTop + _titleHeight + S(10);

                if (_mode == Mode.Error && _canRetry)
                {
                    _retryRect = new Rectangle(_clientWidth - pad - S(58), S(10), S(58), S(26));
                }

                if (_mode == Mode.Sentence)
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
                    string reason = !string.IsNullOrEmpty(_errorMessage) ? _errorMessage : ErrorText(_errorCode);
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

        private static string BuildPhoneText(WordEntry word)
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
        private static bool IsStaleBadge(string badge)
        {
            return string.Equals(badge, "stale", StringComparison.OrdinalIgnoreCase);
        }

        private static string BuildCompactForms(WordEntry word)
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

        private static string ErrorText(ErrorCode code)
        {
            switch (code)
            {
                case ErrorCode.Network:
                    return "网络连接失败，请检查网络后重试";
                case ErrorCode.Timeout:
                    return "请求超时，请重试";
                case ErrorCode.Parse:
                    return "返回数据解析失败";
                case ErrorCode.NotFound:
                    return "未找到该词";
                case ErrorCode.RateLimited:
                    return "请求过于频繁，请稍后再试";
                case ErrorCode.OcrEmpty:
                    return "未识别到文字，请重新框选";
                case ErrorCode.OcrUnavailable:
                    return "系统 OCR 不可用";
                case ErrorCode.AudioUnavailable:
                    return "发音暂不可用";
                case ErrorCode.KeyPoisoned:
                    return "翻译服务密钥异常，请稍后重试";
                case ErrorCode.HttpRejected:
                    return "翻译服务拒绝了请求";
                default:
                    return "服务暂时不可用，请重试";
            }
        }

        private string HintText()
        {
            switch (_mode)
            {
                case Mode.Word:
                    return _expanded
                        ? "← 收起 · S 收藏 · P 发音 · Esc 关闭"
                        : "S 收藏 · P 发音 · → 展开 · Esc 关闭";
                case Mode.Loading:
                    return "Esc 取消";
                default:
                    return "Esc 关闭";
            }
        }

        private bool CanScroll
        {
            get { return _contentHeight > _viewportHeight + 1; }
        }

        private void ScrollBy(int delta)
        {
            if (!CanScroll) return;
            int max = _contentHeight - _viewportHeight;
            int next = _scroll + delta;
            if (next < 0) next = 0;
            if (next > max) next = max;
            if (next == _scroll) return;
            _scroll = next;
            BuildLayout();
            Invalidate();
        }

        private void SetExpanded(bool expanded)
        {
            if (_mode != Mode.Word || _expanded == expanded) return;
            _expanded = expanded;
            if (!expanded) _scroll = 0;
            EnsureWorkArea();
            Reflow();
            PlaceWindow(Visible);
            UpdateRegion();
            Invalidate();
        }

        private void EnsureWorkArea()
        {
            if (_workArea.Width > 0 && _workArea.Height > 0) return;
            Point center = _anchor.Width <= 0 && _anchor.Height <= 0
                ? _anchor.Location
                : new Point(_anchor.Left + _anchor.Width / 2, _anchor.Top + _anchor.Height / 2);
            _workArea = PopupNative.GetWorkArea(center);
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

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_fonts == null || _clientWidth <= 0 || _totalHeight <= 0)
            {
                base.OnPaint(e);
                return;
            }

            Graphics g = e.Graphics;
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

            if (_pendingFirstPaint && Visible && ClientSize.Width > 0 && ClientSize.Height > 0)
            {
                _pendingFirstPaint = false;
                long timestamp = Stopwatch.GetTimestamp();
                EventHandler<long> handler = FirstResultPainted;
                if (handler != null) handler(this, timestamp);
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Background is painted in OnPaint to avoid flicker.
        }

        private void PaintHeader(Graphics g)
        {
            int pad = S(14);
            if (_mode == Mode.Loading)
            {
                int ring = S(14);
                int ringTop = _titleTop + Math.Max(0, (_titleHeight - ring) / 2);
                PopupTheme.DrawSpinner(g, new RectangleF(pad, ringTop, ring, ring), PopupTheme.Accent);

                int textX = pad + ring + S(9);
                int textWidth = Math.Max(S(40), _clientWidth - textX - pad);
                using (var brush = new SolidBrush(PopupTheme.TextPrimary))
                {
                    g.DrawString(PopupTheme.Ellipsize(g, _loadingMessage, _fonts.Body, textWidth),
                        _fonts.Body, brush,
                        new RectangleF(textX, _titleTop, textWidth, _titleHeight), _formatLeftMiddle);
                }
                return;
            }

            if (_mode == Mode.Word)
            {
                float rightEdge = _starRect.Width > 0 ? _starRect.Left - S(8) : _clientWidth - pad;
                float stale = PaintStaleBadge(g, rightEdge);
                int titleMax = Math.Max(S(40), (int)Math.Round(rightEdge - pad - stale));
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

            bool isError = _mode == Mode.Error;
            float headerRight = isError && _retryRect.Width > 0 ? _retryRect.Left - S(8) : _clientWidth - pad;
            headerRight -= PaintStaleBadge(g, headerRight);
            string header = isError ? "查询失败" : "句子翻译";
            int headerWidth = Math.Max(S(40), (int)Math.Round(headerRight - pad));
            using (var brush = new SolidBrush(isError ? PopupTheme.Error : PopupTheme.TextPrimary))
            {
                g.DrawString(header, _fonts.Title, brush,
                    new RectangleF(pad, _titleTop, headerWidth, _titleHeight), _formatLeft);
            }
        }

        /// <summary>Draws the "可能过期" pill right-aligned at <paramref name="rightEdge"/>; returns its width.</summary>
        private float PaintStaleBadge(Graphics g, float rightEdge)
        {
            if (!_stale) return 0f;

            const string text = "可能过期";
            int padX = S(8);
            float width = PopupTheme.Measure(g, text, _fonts.Badge) + padX * 2;
            float height = S(18);
            float top = _titleTop + Math.Max(0f, (_titleHeight - height) / 2f);
            var pill = new Rectangle((int)Math.Round(rightEdge - width), (int)Math.Round(top),
                (int)Math.Round(width), (int)Math.Round(height));

            PopupTheme.FillRoundRect(g, pill, (int)Math.Round(height / 2f), PopupTheme.AccentSoft);
            using (var brush = new SolidBrush(PopupTheme.Accent))
            {
                g.DrawString(text, _fonts.Badge, brush, pill, _formatCenter);
            }
            return width + S(6);
        }

        private void PaintChromeButtons(Graphics g)
        {
            if (_mode != Mode.Word) return;
            PaintIconButton(g, _starRect, 0, _saved ? PopupTheme.Star : PopupTheme.TextSecondary);
            PaintIconButton(g, _audioRect, 1, PopupTheme.TextSecondary);
            PaintIconButton(g, _expandRect, 2, PopupTheme.TextSecondary);
        }

        private void PaintIconButton(Graphics g, Rectangle rect, int kind, Color iconColor)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            Color fill = _hoverButton == kind ? PopupTheme.ButtonHover : PopupTheme.ButtonBackground;
            PopupTheme.FillRoundRect(g, rect, S(6), fill);

            int iconSize = S(15);
            int iconX = rect.X + (rect.Width - iconSize) / 2;
            int iconY = rect.Y + (rect.Height - iconSize) / 2;
            var iconBox = new RectangleF(iconX, iconY, iconSize, iconSize);

            switch (kind)
            {
                case 0:
                    PopupTheme.DrawStar(g, iconBox, iconColor, _saved);
                    break;
                case 1:
                    PopupTheme.DrawSpeaker(g, iconBox, iconColor);
                    break;
                default:
                    PopupTheme.DrawArrow(g, iconBox, iconColor, _expanded);
                    break;
            }
        }

        private void PaintRetryButton(Graphics g)
        {
            if (!_canRetry || _retryRect.Width <= 0) return;

            Color fill = _retryDown ? PopupTheme.AccentPressed
                : _hoverButton == 3 ? PopupTheme.AccentHover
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

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateRegion();
        }

        private void UpdateRegion()
        {
            if (!IsHandleCreated || IsDisposed) return;
            if (Width <= 0 || Height <= 0) return;
            if (WindowState == FormWindowState.Minimized) return;
            using (GraphicsPath path = PopupTheme.RoundedPath(new Rectangle(0, 0, Width, Height), S(10)))
            {
                Region old = Region;
                Region = new Region(path);
                if (old != null) old.Dispose();
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            PopupNative.ExcludeFromCapture(Handle);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UninstallHooks();
            base.OnHandleDestroyed(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideInternal(true);
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_mode == Mode.Error && _canRetry && !_retrySubmitted)
            {
                if (_retryRect.Contains(e.Location))
                {
                    _retryDown = true;
                    Invalidate(_retryRect);
                }
                return;
            }
            if (_mode != Mode.Word) return;
            if (_starRect.Contains(e.Location))
            {
                RaiseSaveRequested();
            }
            else if (_audioRect.Contains(e.Location))
            {
                RaiseAudioRequested();
            }
            else if (_expandRect.Contains(e.Location))
            {
                SetExpanded(!_expanded);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!_retryDown) return;
            _retryDown = false;
            bool inside = _retryRect.Contains(e.Location) && !_retrySubmitted;
            if (inside)
            {
                // One shot: a double click must not queue a second retry generation.
                _retrySubmitted = true;
                _hoverButton = -1;
                Cursor = Cursors.Default;
            }
            Invalidate(_retryRect);
            if (inside) RaiseRetryRequested();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hover = -1;
            if (_mode == Mode.Word)
            {
                if (_starRect.Contains(e.Location)) hover = 0;
                else if (_audioRect.Contains(e.Location)) hover = 1;
                else if (_expandRect.Contains(e.Location)) hover = 2;
            }
            else if (_mode == Mode.Error && _canRetry && !_retrySubmitted && _retryRect.Contains(e.Location))
            {
                hover = 3;
            }
            if (hover != _hoverButton)
            {
                _hoverButton = hover;
                Cursor = hover >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverButton != -1 || _retryDown)
            {
                _hoverButton = -1;
                _retryDown = false;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!CanScroll || e.Delta == 0) return;
            ScrollBy(e.Delta > 0 ? -S(40) : S(40));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == PopupNative.WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)PopupNative.MA_NOACTIVATE;
                return;
            }

            if (m.Msg == PopupNative.WM_DPICHANGED)
            {
                if (_probe) return;
                base.WndProc(ref m);
                _dpi = PopupNative.GetDpiForWindowSafe(Handle);
                Reflow();
                PlaceWindow(Visible);
                UpdateRegion();
                Invalidate();
                return;
            }

            if (m.Msg == PopupNative.WM_KEYDOWN || m.Msg == PopupNative.WM_SYSKEYDOWN)
            {
                if (HandleShortcut(m.WParam.ToInt32())) return;
            }

            if (m.Msg == PopupNative.WM_MOUSEWHEEL && CanScroll)
            {
                int delta = (int)((long)m.WParam >> 16);
                if (delta != 0)
                {
                    ScrollBy(delta > 0 ? -S(40) : S(40));
                    return;
                }
            }

            if (m.Msg == PopupNative.WM_ERASEBKGND)
            {
                m.Result = (IntPtr)1;
                return;
            }

            base.WndProc(ref m);
        }

        private bool HandleShortcut(int key)
        {
            switch (key)
            {
                case PopupNative.VK_ESCAPE:
                    // The loading placeholder never owns Esc: HotkeyWindow's cancel hook does.
                    if (_mode == Mode.Loading) return false;
                    HideInternal(true);
                    return true;
                case PopupNative.VK_S:
                    if (_mode != Mode.Word) return false;
                    RaiseSaveRequested();
                    return true;
                case PopupNative.VK_P:
                    if (_mode != Mode.Word) return false;
                    RaiseAudioRequested();
                    return true;
                case PopupNative.VK_RETURN:
                case PopupNative.VK_RIGHT:
                    if (_mode != Mode.Word || _expanded) return false;
                    SetExpanded(true);
                    return true;
                case PopupNative.VK_LEFT:
                    if (_mode != Mode.Word || !_expanded) return false;
                    SetExpanded(false);
                    return true;
                case PopupNative.VK_UP:
                    if (!CanScroll) return false;
                    ScrollBy(-S(40));
                    return true;
                case PopupNative.VK_DOWN:
                    if (!CanScroll) return false;
                    ScrollBy(S(40));
                    return true;
                default:
                    return false;
            }
        }

        private void RaiseSaveRequested()
        {
            EventHandler handler = SaveRequested;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private void RaiseAudioRequested()
        {
            EventHandler handler = AudioRequested;
            if (handler != null) handler(this, EventArgs.Empty);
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

        private void HideInternal(bool userInitiated)
        {
            // While the rest of an Esc press is still being swallowed, only the leftover
            // VK_ESCAPE messages need the keyboard hook; everything else is torn down.
            UninstallHooks(_swallowingEsc);
            bool wasVisible = Visible;
            _pendingFirstPaint = false;
            _closePosted = false;
            _hoverButton = -1;
            _retryDown = false;
            if (IsHandleCreated) Hide();
            _scroll = 0;
            if (wasVisible && userInitiated) RaiseDismissed();
        }

        private void InstallHooks(IntPtr sourceForeground)
        {
            UninstallHooks();
            _sourceForeground = sourceForeground == Handle ? IntPtr.Zero : sourceForeground;
            if (!Visible) return;

            IntPtr module = PopupNative.GetModuleHandle(null);
            _kbProc = KeyboardHookProc;
            _mouseProc = MouseHookProc;
            _winEventProc = ForegroundChanged;
            _kbHook = PopupNative.SetWindowsHookEx(PopupNative.WH_KEYBOARD_LL, _kbProc, module, 0);
            _mouseHook = PopupNative.SetWindowsHookEx(PopupNative.WH_MOUSE_LL, _mouseProc, module, 0);
            _winEventHook = PopupNative.SetWinEventHook(PopupNative.EVENT_SYSTEM_FOREGROUND,
                PopupNative.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _winEventProc, 0, 0,
                PopupNative.WINEVENT_OUTOFCONTEXT);
        }

        private void UninstallHooks(bool keepKeyboardHook = false)
        {
            if (!keepKeyboardHook)
            {
                if (_kbHook != IntPtr.Zero)
                {
                    PopupNative.UnhookWindowsHookEx(_kbHook);
                    _kbHook = IntPtr.Zero;
                }
                _kbProc = null;
            }
            if (_mouseHook != IntPtr.Zero)
            {
                PopupNative.UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
            if (_winEventHook != IntPtr.Zero)
            {
                PopupNative.UnhookWinEvent(_winEventHook);
                _winEventHook = IntPtr.Zero;
            }
            _mouseProc = null;
            _winEventProc = null;
            _consumedKeys.Clear();
        }

        private IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode < 0) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);

            int message = wParam.ToInt32();
            bool down = message == PopupNative.WM_KEYDOWN || message == PopupNative.WM_SYSKEYDOWN;
            bool up = message == PopupNative.WM_KEYUP || message == PopupNative.WM_SYSKEYUP;
            if (!down && !up) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);

            var info = (PopupNative.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam,
                typeof(PopupNative.KBDLLHOOKSTRUCT));
            int key = info.vkCode;

            if (_swallowingEsc)
            {
                // The popup is hidden already, but the rest of this Esc press must not reach the
                // background app: swallow VK_ESCAPE until it comes up, or the safety timer fires.
                if (key != PopupNative.VK_ESCAPE)
                {
                    return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);
                }
                if (up) PostStopEscSwallow();
                return (IntPtr)1;
            }

            if (!Visible) return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);

            if (up)
            {
                if (_consumedKeys.Remove(key)) return (IntPtr)1;
            }
            else
            {
                IntPtr foreground = PopupNative.GetForegroundWindow();
                bool ours = foreground == _sourceForeground || foreground == Handle;
                if (ours && !HasModifier())
                {
                    if (key == PopupNative.VK_ESCAPE && _mode == Mode.Loading)
                    {
                        // HotkeyWindow's armed cancel hook owns Esc while the placeholder is up.
                        // Hiding here would raise Dismissed -> cancel before that hook sees the
                        // press, leaking the rest of the press into the app below; let it through.
                        return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);
                    }

                    if (key == PopupNative.VK_ESCAPE)
                    {
                        // Hide from the posted action, but keep the keyboard hook installed so key
                        // repeat and the matching key up of this press are swallowed as well.
                        BeginEscSwallow();
                        PostKeyAction(key);
                        return (IntPtr)1;
                    }

                    bool repeat = _consumedKeys.Contains(key);
                    if (repeat && key != PopupNative.VK_UP && key != PopupNative.VK_DOWN)
                    {
                        return (IntPtr)1;
                    }
                    if (ShouldHandleKey(key))
                    {
                        _consumedKeys.Add(key);
                        PostKeyAction(key);
                        return (IntPtr)1;
                    }
                }
            }
            return PopupNative.CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        private void BeginEscSwallow()
        {
            _swallowingEsc = true;
            if (_escTimer == null)
            {
                _escTimer = new Timer();
                _escTimer.Tick += OnEscSwallowTimeout;
            }
            _escTimer.Interval = 800;
            _escTimer.Stop();
            _escTimer.Start();
        }

        /// <summary>Clears the Esc-swallow state; unhooks the keyboard hook unless a reinstall follows.</summary>
        private void StopEscSwallow(bool unhookKeyboard)
        {
            _swallowingEsc = false;
            if (_escTimer != null) _escTimer.Stop();
            if (!unhookKeyboard || _kbHook == IntPtr.Zero) return;

            PopupNative.UnhookWindowsHookEx(_kbHook);
            _kbHook = IntPtr.Zero;
            _kbProc = null;
        }

        private void OnEscSwallowTimeout(object sender, EventArgs e)
        {
            StopEscSwallow(true);
        }

        private void PostStopEscSwallow()
        {
            if (!IsHandleCreated || IsDisposed)
            {
                StopEscSwallow(true);
                return;
            }
            try
            {
                BeginInvoke(new Action(delegate { StopEscSwallow(true); }));
            }
            catch (InvalidOperationException)
            {
                StopEscSwallow(true);
            }
        }

        private bool ShouldHandleKey(int key)
        {
            switch (key)
            {
                case PopupNative.VK_ESCAPE:
                    return _mode != Mode.Loading;
                case PopupNative.VK_S:
                case PopupNative.VK_P:
                    return _mode == Mode.Word;
                case PopupNative.VK_RETURN:
                case PopupNative.VK_RIGHT:
                    return _mode == Mode.Word && !_expanded;
                case PopupNative.VK_LEFT:
                    return _mode == Mode.Word && _expanded;
                case PopupNative.VK_UP:
                case PopupNative.VK_DOWN:
                    return CanScroll;
                default:
                    return false;
            }
        }

        private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && Visible)
            {
                int message = wParam.ToInt32();
                var info = (PopupNative.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam,
                    typeof(PopupNative.MSLLHOOKSTRUCT));
                var point = new Point(info.pt.X, info.pt.Y);

                if (message == PopupNative.WM_LBUTTONDOWN || message == PopupNative.WM_RBUTTONDOWN ||
                    message == PopupNative.WM_MBUTTONDOWN)
                {
                    if (!Bounds.Contains(point)) PostClose();
                }
                else if (message == PopupNative.WM_MOUSEWHEEL && Bounds.Contains(point) && CanScroll)
                {
                    int delta = (short)((info.mouseData >> 16) & 0xFFFF);
                    if (delta != 0)
                    {
                        PostScroll(delta > 0 ? -S(40) : S(40));
                        return (IntPtr)1;
                    }
                }
            }
            return PopupNative.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        private void ForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild,
            uint thread, uint time)
        {
            if (eventType != PopupNative.EVENT_SYSTEM_FOREGROUND || !Visible) return;
            if (hwnd == IntPtr.Zero || _sourceForeground == IntPtr.Zero) return;
            if (hwnd == _sourceForeground || hwnd == Handle) return;
            PostClose();
        }

        private static bool HasModifier()
        {
            return IsDown(PopupNative.VK_CONTROL) || IsDown(PopupNative.VK_MENU) ||
                   IsDown(PopupNative.VK_SHIFT) ||
                   IsDown(PopupNative.VK_LWIN) || IsDown(PopupNative.VK_RWIN);
        }

        private static bool IsDown(int key)
        {
            return (PopupNative.GetKeyState(key) & 0x8000) != 0;
        }

        private void PostClose()
        {
            if (_closePosted || !IsHandleCreated || IsDisposed) return;
            _closePosted = true;
            try
            {
                BeginInvoke(new Action(CloseFromUser));
            }
            catch (InvalidOperationException)
            {
                _closePosted = false;
            }
        }

        private void CloseFromUser()
        {
            _closePosted = false;
            if (!Visible) return;
            HideInternal(true);
        }

        private void PostScroll(int delta)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke(new Action<int>(ScrollBy), delta);
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void PostKeyAction(int key)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke(new Action<int>(k => HandleShortcut(k)), key);
            }
            catch (InvalidOperationException)
            {
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopEscSwallow(true);
                if (_escTimer != null)
                {
                    _escTimer.Stop();
                    _escTimer.Tick -= OnEscSwallowTimeout;
                    _escTimer.Dispose();
                    _escTimer = null;
                }
                UninstallHooks();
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
            base.Dispose(disposing);
        }
    }
}