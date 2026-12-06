using System;
using System.Collections.Generic;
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

    /// <summary>Content mode of the card; shared by the WPF view and the app.</summary>
    internal enum LookupCardMode
    {
        None,
        Word,
        Sentence,
        Error,
        Loading
    }

    /// <summary>
    /// Content state of the lookup card: what to show, expand/collapse, copy text and footer hint.
    /// The WPF view owns layout, painting, hit-testing and scrolling of that state.
    /// </summary>
    internal sealed class LookupCardRenderer : IDisposable
    {
        private readonly CardHost _host;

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
        private bool _retrySubmitted;

        internal LookupCardRenderer(CardHost host)
        {
            _host = host;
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
            _retrySubmitted = false;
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
        }

        /// <summary>One shot: a double click must not queue a second retry generation.</summary>
        internal void MarkRetrySubmitted()
        {
            _retrySubmitted = true;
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

        internal bool SetExpanded(bool expanded)
        {
            if (_mode != LookupCardMode.Word || _expanded == expanded) return false;
            _expanded = expanded;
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

        public void Dispose()
        {
            // Content state only: nothing unmanaged to release.
        }
    }
}