using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ScreenDict.Core;

namespace ScreenDict.UI.Popup
{
    public sealed class ReviewGradeEventArgs : EventArgs
    {
        public ReviewGradeEventArgs(string word, int quality)
            : this(word, quality, DateTime.Now, true)
        {
        }

        public ReviewGradeEventArgs(string word, int quality, bool countQuota)
            : this(word, quality, DateTime.Now, countQuota)
        {
        }

        public ReviewGradeEventArgs(string word, int quality, DateTime timestamp)
            : this(word, quality, timestamp, true)
        {
        }

        public ReviewGradeEventArgs(string word, int quality, DateTime timestamp, bool countQuota)
        {
            Word = word ?? "";
            Quality = quality;
            Timestamp = timestamp;
            CountQuota = countQuota;
        }

        public string Word { get; private set; }

        public int Quality { get; private set; }

        public DateTime Timestamp { get; private set; }

        /// <summary>
        /// False for a re-queued retry of a word already answered in this session, so the
        /// daily counters are charged once per word instead of once per grade.
        /// </summary>
        public bool CountQuota { get; private set; }
    }

    /// <summary>
    /// Standalone review window with a relearning loop, interval preview, in-session undo,
    /// auto audio and a vocabulary browser. It is a normal activatable form, so keyboard
    /// input and the wheel work without any global hook.
    /// </summary>
    public sealed class ReviewForm : Form
    {
        private const int EM_SETCUEBANNER = 0x1501;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        /// <summary>True once the search box showed its cue banner.</summary>
        private bool _cueSet;

        /// <summary>One slot of the remaining session queue; Requeued marks a relearn retry.</summary>
        private sealed class SessionCard
        {
            public VocabItem Item;
            public bool Requeued;
        }

        /// <summary>Everything an undo needs to restore the exact pre-grade state.</summary>
        private sealed class UndoEntry
        {
            public GradeReceipt Receipt;
            public SessionCard[] Queue;
            public int Index;
            public bool Answered;
            public bool WordWasInGradedSet;
            public string Word;
            public int Quality;
            public int CountAgain;
            public int CountFuzzy;
            public int CountKnown;
        }

        private readonly List<SessionCard> _queue = new List<SessionCard>();
        private readonly HashSet<string> _gradedWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<UndoEntry> _undo = new List<UndoEntry>();
        private VocabItem[] _all = new VocabItem[0];

        private int _index;
        private bool _answered;
        private bool _busy;
        private bool _finished;
        private bool _vocabMode;
        private bool _autoAudio = true;
        private Func<VocabItem, int, DateTime, VocabItem> _preview;

        private UndoEntry _inflight;
        private UndoEntry _pendingUndo;
        private string _pendingDeleteWord = "";
        private bool _savedAutoAudio = true;
        private readonly Queue<bool> _pendingAudio = new Queue<bool>();

        // Receipts still owed by operations that were in flight when ShowSession opened a new
        // session. They arrive in submission order, so each one is consumed here and dropped.
        private int _staleGrades;
        private int _staleUndos;
        private int _staleAudioReceipts;
        private string _staleDeleteWord = "";

        private string _error = "";
        private List<string> _errorLines = new List<string>();
        private string _audioStatus = "";

        private int _dailyNewUsed;
        private int _dailyNewLimit;
        private int _dailyReviewUsed;
        private int _dailyReviewLimit;
        private int _countAgain;
        private int _countFuzzy;
        private int _countKnown;

        private int _dpi = 96;
        private float _scale = 1f;
        private float _controlScale = -1f;
        private PopupFonts _fonts;
        private Bitmap _measureBitmap;
        private Graphics _measureGraphics;

        private StringFormat _formatLeft;
        private StringFormat _formatCenter;
        private StringFormat _formatRight;
        private StringFormat _formatLeftMiddle;
        private StringFormat _formatEllipsis;

        private TextBox _search;
        private ListBox _list;
        private bool _syncingList;
        private VocabItem _detailItem;
        private readonly List<VocabItem> _vocabView = new List<VocabItem>();

        // Layout, all in device pixels.
        private Rectangle _tabReviewRect;
        private Rectangle _tabVocabRect;
        private Rectangle _undoRect;
        private Rectangle _autoAudioRect;
        private Rectangle _newLabelRect;
        private Rectangle _newBarRect;
        private Rectangle _revLabelRect;
        private Rectangle _revBarRect;
        private Rectangle _sessionTextRect;
        private Rectangle _errorRect;
        private int _headerBottom;
        private int _bodyTop;

        private Rectangle _bigWordRect;
        private Rectangle _badgeRect;
        private Rectangle _phoneRect;
        private Rectangle _contextRect;
        private Rectangle _answerRect;
        private Rectangle _defsLabelRect;
        private Rectangle _defsRect;
        private Rectangle _grade1Rect;
        private Rectangle _grade2Rect;
        private Rectangle _grade3Rect;
        private Rectangle _submitRect;
        private Rectangle _audioRect;
        private Rectangle _hintRect;
        private Rectangle _audioStatusRect;
        private Rectangle _emptyVocabRect;
        private Rectangle _closeRect;

        private Rectangle _searchFrameRect;
        private Rectangle _listFrameRect;
        private Rectangle _detailRect;
        private Rectangle _detailWordRect;
        private Rectangle _detailPhoneRect;
        private Rectangle _detailMetaRect;
        private Rectangle _detailContextRect;
        private Rectangle _detailDefsRect;
        private Rectangle _playRect;
        private Rectangle _deleteRect;

        private int _defsContentHeight;
        private int _defsScroll;
        private int _detailContentHeight;
        private int _detailScroll;
        private int _hover;
        private int _pad;

        private VocabItem _previewItem;
        private int _previewIndex = -1;
        private string _previewFuzzy = "";
        private string _previewKnown = "";

        private VocabItem _autoAudioItem;
        private int _autoAudioIndex = -1;

        public ReviewForm()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            ShowInTaskbar = true;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            KeyPreview = true;
            BackColor = PopupTheme.Background;
            ForeColor = PopupTheme.TextPrimary;
            Text = "ScreenDict 复习";

            _formatLeft = CreateFormat(StringAlignment.Near, StringAlignment.Near);
            _formatCenter = CreateFormat(StringAlignment.Center, StringAlignment.Center);
            _formatRight = CreateFormat(StringAlignment.Far, StringAlignment.Near);
            _formatLeftMiddle = CreateFormat(StringAlignment.Near, StringAlignment.Center);
            _formatEllipsis = CreateFormat(StringAlignment.Near, StringAlignment.Center);
            _formatEllipsis.Trimming = StringTrimming.EllipsisCharacter;

            CreateVocabControls();
        }

        public event EventHandler<ReviewGradeEventArgs> GradeSubmitted;

        public event EventHandler<string> AudioRequested;

        /// <summary>Raised with the pre-grade snapshot; the host persists the undo, then reports back.</summary>
        public event Action<GradeSnapshot> UndoRequested;

        public event Action<string> DeleteRequested;

        public event Action<bool> AutoAudioChanged;

        // ------------------------------------------------------------------ public API

        /// <summary>
        /// Full session entry used from Wave 3 on: the due queue plus the whole vocabulary,
        /// the persisted daily usage, the auto-audio preference and the interval preview.
        /// </summary>
        public void ShowSession(VocabItem[] due, VocabItem[] all, DailyUsage usage, int newLimit, int reviewLimit,
            bool autoAudio, Func<VocabItem, int, DateTime, VocabItem> preview)
        {
            _queue.Clear();
            if (due != null)
            {
                for (int i = 0; i < due.Length; i++)
                {
                    if (due[i] != null) _queue.Add(new SessionCard { Item = due[i], Requeued = false });
                }
            }

            _all = CloneAll(all);
            _index = 0;
            _answered = false;
            _busy = false;
            if (_inflight != null) _staleGrades++;
            if (_pendingUndo != null) _staleUndos++;
            if (_pendingDeleteWord.Length > 0) _staleDeleteWord = _pendingDeleteWord;
            _staleAudioReceipts += _pendingAudio.Count;
            _pendingAudio.Clear();
            _savedAutoAudio = autoAudio;
            _finished = false;
            _pendingDeleteWord = "";
            _inflight = null;
            _pendingUndo = null;
            _undo.Clear();
            _gradedWords.Clear();
            _error = "";
            _audioStatus = "";
            _defsScroll = 0;
            _detailScroll = 0;
            _hover = 0;
            _countAgain = 0;
            _countFuzzy = 0;
            _countKnown = 0;
            _dailyNewUsed = usage == null ? 0 : Math.Max(0, usage.NewUsed);
            _dailyReviewUsed = usage == null ? 0 : Math.Max(0, usage.ReviewUsed);
            _dailyNewLimit = Math.Max(0, newLimit);
            _dailyReviewLimit = Math.Max(0, reviewLimit);
            _autoAudio = autoAudio;
            _preview = preview;
            _vocabMode = false;
            _detailItem = null;
            _autoAudioItem = null;
            _autoAudioIndex = -1;
            InvalidatePreview();

            if (_search != null)
            {
                _search.Text = "";
                _search.Visible = false;
            }
            if (_list != null)
            {
                _list.Visible = false;
                RebuildVocabList();
            }

            if (!IsHandleCreated) CreateHandle();
            ApplyDpiMetrics();
            ApplySizing();
            if (!Visible) Show();
            Activate();
            RelayoutSafe();
            Invalidate();
            TryAutoAudio();
        }

        /// <summary>
        /// Legacy entry point kept so src/App/TrayContext.cs keeps compiling until Wave 3
        /// switches to the full overload.
        /// </summary>
        public void ShowSession(VocabItem[] dueItems, int dailyNewUsed, int dailyNewLimit, int dailyReviewUsed,
            int dailyReviewLimit)
        {
            VocabItem[] fallbackAll = dueItems == null ? new VocabItem[0] : (VocabItem[])dueItems.Clone();
            string day = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            DailyUsage usage = new DailyUsage(day, Math.Max(0, dailyNewUsed), Math.Max(0, dailyReviewUsed));
            ShowSession(dueItems, fallbackAll, usage, dailyNewLimit, dailyReviewLimit, _autoAudio, null);
        }

        public void OnGradePersisted(GradeReceipt receipt, string error)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<GradeReceipt, string>(OnGradePersisted), receipt, error);
                return;
            }

            if (ConsumeStaleGrade()) return;
            if (!_busy || _inflight == null) return;
            if (receipt != null && receipt.After != null && !string.IsNullOrEmpty(_inflight.Word) &&
                !SameWord(receipt.After.Word, _inflight.Word)) return;
            _busy = false;

            if (receipt == null || !string.IsNullOrEmpty(error))
            {
                _inflight = null;
                _error = string.IsNullOrEmpty(error) ? "保存失败，请重试" : error;
                RelayoutSafe();
                Invalidate();
                return;
            }

            ApplyGradeSuccess(receipt);
        }

        /// <summary>Legacy receipt without a snapshot; it advances but cannot offer undo.</summary>
        public void OnGradePersisted(bool success, string errorMessage = "")
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<bool, string>(OnGradePersisted), success, errorMessage);
                return;
            }

            if (ConsumeStaleGrade()) return;
            if (!_busy || _inflight == null) return;
            _busy = false;

            if (!success)
            {
                _inflight = null;
                _error = string.IsNullOrEmpty(errorMessage) ? "保存失败，请重试" : errorMessage;
                RelayoutSafe();
                Invalidate();
                return;
            }

            // No GradeReceipt on this path, so the retry card and the undo entry cannot be built.
            int quality = _inflight.Quality;
            string word = _inflight.Word;
            _error = "";
            _audioStatus = "";
            BumpCount(quality);
            _gradedWords.Add(word);
            _index = _inflight.Index + 1;
            _answered = false;
            _defsScroll = 0;
            _inflight = null;
            _finished = _index >= _queue.Count;
            InvalidatePreview();
            RelayoutSafe();
            Invalidate();
            TryAutoAudio();
        }

        public void OnUndoPersisted(bool ok, string error)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<bool, string>(OnUndoPersisted), ok, error);
                return;
            }

            if (_staleUndos > 0)
            {
                _staleUndos--;
                return;
            }
            if (!_busy || _pendingUndo == null) return;
            _busy = false;

            if (!ok)
            {
                _pendingUndo = null;
                _error = string.IsNullOrEmpty(error) ? "撤销失败，请重试" : error;
                RelayoutSafe();
                Invalidate();
                return;
            }

            UndoEntry entry = _pendingUndo;
            _pendingUndo = null;
            if (_undo.Count == 0 || !ReferenceEquals(_undo[_undo.Count - 1], entry)) return;
            _undo.RemoveAt(_undo.Count - 1);

            _queue.Clear();
            if (entry.Queue != null) _queue.AddRange(entry.Queue);
            _index = entry.Index;
            if (_index < 0) _index = 0;
            _answered = entry.Answered;
            _finished = false;
            if (!entry.WordWasInGradedSet) _gradedWords.Remove(entry.Word);
            _countAgain = entry.CountAgain;
            _countFuzzy = entry.CountFuzzy;
            _countKnown = entry.CountKnown;

            GradeSnapshot before = entry.Receipt == null ? null : entry.Receipt.Before;
            if (before != null)
            {
                if (before.Usage != null)
                {
                    _dailyNewUsed = Math.Max(0, before.Usage.NewUsed);
                    _dailyReviewUsed = Math.Max(0, before.Usage.ReviewUsed);
                }
                ReplaceAll(before.Item);
            }

            _error = "";
            _audioStatus = "";
            _defsScroll = 0;
            _detailScroll = 0;
            InvalidatePreview();
            RelayoutSafe();
            Invalidate();
        }

        public void OnDeletePersisted(string word, bool ok, string error)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string, bool, string>(OnDeletePersisted), word, ok, error);
                return;
            }

            if (_staleDeleteWord.Length > 0)
            {
                bool sameWord = string.Equals(_staleDeleteWord, word, StringComparison.OrdinalIgnoreCase);
                _staleDeleteWord = "";
                if (!sameWord) return;
            }
            if (!_busy || string.IsNullOrEmpty(_pendingDeleteWord)) return;
            if (!string.Equals(_pendingDeleteWord, word, StringComparison.OrdinalIgnoreCase)) return;
            _busy = false;
            string target = _pendingDeleteWord;
            _pendingDeleteWord = "";
            if (!string.IsNullOrEmpty(word)) target = word;

            if (!ok)
            {
                _error = string.IsNullOrEmpty(error) ? "删除失败，请重试" : error;
                RelayoutSafe();
                Invalidate();
                return;
            }

            RemoveAll(target);
            RemoveFromQueue(target);
            _undo.Clear();
            _gradedWords.Remove(target);
            _detailItem = null;
            _error = "";
            _detailScroll = 0;
            InvalidatePreview();
            RebuildVocabList();
            RelayoutSafe();
            Invalidate();
        }

        public void OnAudioSettingPersisted(bool ok, string error)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<bool, string>(OnAudioSettingPersisted), ok, error);
                return;
            }

            if (_staleAudioReceipts > 0)
            {
                _staleAudioReceipts--;
                return;
            }
            if (_pendingAudio.Count == 0) return;

            bool written = _pendingAudio.Dequeue();
            if (ok)
            {
                _savedAutoAudio = written;
                _error = "";
            }
            else
            {
                // Roll back only once the queue drained; an older write is still pending otherwise.
                if (_pendingAudio.Count == 0) _autoAudio = _savedAutoAudio;
                _error = string.IsNullOrEmpty(error) ? "发音设置保存失败" : error;
            }
            RelayoutSafe();
            Invalidate();
        }

        public void SetAudioStatus(string message)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(SetAudioStatus), message);
                return;
            }
            _audioStatus = message ?? "";
            Invalidate();
        }

        // ------------------------------------------------------------------ state helpers

        private static VocabItem[] CloneAll(VocabItem[] all)
        {
            if (all == null) return new VocabItem[0];
            var copy = new List<VocabItem>(all.Length);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null) copy.Add(all[i]);
            }
            return copy.ToArray();
        }

        private static bool SameWord(string a, string b)
        {
            return string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
        }

        private SessionCard CurrentCard()
        {
            if (_index < 0 || _index >= _queue.Count) return null;
            return _queue[_index];
        }

        private void BumpCount(int quality)
        {
            if (quality <= 1) _countAgain++;
            else if (quality <= 3) _countFuzzy++;
            else _countKnown++;
        }

        private void ApplyGradeSuccess(GradeReceipt receipt)
        {
            UndoEntry entry = _inflight;
            _error = "";
            _audioStatus = "";
            BumpCount(entry.Quality);
            _gradedWords.Add(entry.Word);

            if (receipt.Usage != null)
            {
                _dailyNewUsed = Math.Max(0, receipt.Usage.NewUsed);
                _dailyReviewUsed = Math.Max(0, receipt.Usage.ReviewUsed);
            }
            ReplaceAll(receipt.After);

            int quality = entry.Quality;
            _index = entry.Index + 1;
            _answered = false;
            _defsScroll = 0;

            if (quality <= 1 && receipt.After != null)
            {
                int remaining = Math.Max(0, _queue.Count - _index);
                int offset = Math.Min(2, remaining);
                int insertAt = Math.Min(Math.Max(0, _index + offset), _queue.Count);
                _queue.Insert(insertAt, new SessionCard { Item = receipt.After, Requeued = true });
            }

            _inflight = null;
            entry.Receipt = receipt;
            _undo.Add(entry);
            _finished = _index >= _queue.Count;
            InvalidatePreview();
            RelayoutSafe();
            Invalidate();
            TryAutoAudio();
        }

        private bool ConsumeStaleGrade()
        {
            if (_staleGrades <= 0) return false;
            _staleGrades--;
            return true;
        }

        private void ReplaceAll(VocabItem item)
        {
            if (item == null) return;
            for (int i = 0; i < _all.Length; i++)
            {
                if (SameWord(_all[i].Word, item.Word))
                {
                    _all[i] = item;
                    return;
                }
            }
        }

        private void RemoveAll(string word)
        {
            if (string.IsNullOrEmpty(word)) return;
            var kept = new List<VocabItem>(_all.Length);
            for (int i = 0; i < _all.Length; i++)
            {
                if (!SameWord(_all[i].Word, word)) kept.Add(_all[i]);
            }
            _all = kept.ToArray();
        }

        private void RemoveFromQueue(string word)
        {
            if (string.IsNullOrEmpty(word)) return;
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                SessionCard card = _queue[i];
                if (card == null || !SameWord(card.Item == null ? "" : card.Item.Word, word)) continue;
                if (i < _index) _index--;
                else if (i == _index)
                {
                    _answered = false;
                    _defsScroll = 0;
                }
                _queue.RemoveAt(i);
            }
            if (_index > _queue.Count) _index = _queue.Count;
            if (_index < 0) _index = 0;
            _finished = _queue.Count > 0 && _index >= _queue.Count;
        }

        private void InvalidatePreview()
        {
            _previewItem = null;
            _previewIndex = -1;
            _previewFuzzy = "";
            _previewKnown = "";
        }

        private void RefreshPreviewCache()
        {
            SessionCard card = CurrentCard();
            VocabItem item = card == null ? null : card.Item;
            if (ReferenceEquals(item, _previewItem) && _previewIndex == _index) return;

            _previewItem = item;
            _previewIndex = _index;
            _previewFuzzy = "";
            _previewKnown = "";

            Func<VocabItem, int, DateTime, VocabItem> preview = _preview;
            if (item == null || preview == null) return;

            try
            {
                DateTime now = DateTime.Now;
                VocabItem fuzzy = preview(item, 3, now);
                if (fuzzy != null) _previewFuzzy = IntervalText(fuzzy.Interval);
                VocabItem known = preview(item, 5, now);
                if (known != null) _previewKnown = IntervalText(known.Interval);
            }
            catch (Exception)
            {
                _previewFuzzy = "";
                _previewKnown = "";
            }
        }

        private static string IntervalText(int days)
        {
            if (days <= 0) return "稍后";
            if (days == 1) return "1天后";
            if (days < 30) return days + "天后";
            int months = (int)Math.Round(days / 30.0);
            if (months < 12) return Math.Max(1, months) + "个月后";
            int years = (int)Math.Round(days / 365.0);
            return Math.Max(1, years) + "年后";
        }

        private void TryAutoAudio()
        {
            if (!Visible) return;
            if (!_autoAudio || _vocabMode || _finished || _queue.Count == 0) return;
            SessionCard card = CurrentCard();
            VocabItem item = card == null ? null : card.Item;
            if (item == null || string.IsNullOrEmpty(item.Word)) return;
            if (ReferenceEquals(item, _autoAudioItem) && _autoAudioIndex == _index) return;

            _autoAudioItem = item;
            _autoAudioIndex = _index;
            EventHandler<string> handler = AudioRequested;
            if (handler != null) handler(this, item.Word);
        }

        private void ShowReviewTab()
        {
            if (!_vocabMode) return;
            _vocabMode = false;
            _error = "";
            if (_search != null) _search.Visible = false;
            if (_list != null) _list.Visible = false;
            RelayoutSafe();
            Invalidate();
            TryAutoAudio();
        }

        private void ShowVocabTab()
        {
            _error = "";
            if (!_vocabMode)
            {
                _vocabMode = true;
                if (_search != null) _search.Visible = true;
                if (_list != null) _list.Visible = true;
            }
            RebuildVocabList();
            RelayoutSafe();
            Invalidate();
            if (_list != null)
            {
                try { _list.Focus(); }
                catch (Exception) { }
            }
        }

        private void RequestUndo()
        {
            if (_undo.Count == 0 || _busy) return;
            UndoEntry entry = _undo[_undo.Count - 1];
            if (entry == null || entry.Receipt == null || entry.Receipt.Before == null) return;

            Action<GradeSnapshot> handler = UndoRequested;
            if (handler == null)
            {
                _error = "撤销功能尚未接入";
                RelayoutSafe();
                Invalidate();
                return;
            }

            _busy = true;
            _pendingUndo = entry;
            _error = "";
            RelayoutSafe();
            Invalidate();
            handler(entry.Receipt.Before);
        }

        private void ToggleAutoAudio()
        {
            bool next = !_autoAudio;
            _autoAudio = next;
            _pendingAudio.Enqueue(next);
            _error = "";
            RelayoutSafe();
            Invalidate();

            Action<bool> handler = AutoAudioChanged;
            if (handler != null) handler(next);
        }

        private void SubmitGrade(int quality)
        {
            if (!_answered || _busy || _finished || _queue.Count == 0) return;
            if (quality != 1 && quality != 3 && quality != 5) return;

            SessionCard card = CurrentCard();
            VocabItem item = card == null ? null : card.Item;
            if (item == null) return;

            string word = item.Word ?? "";
            bool wasGraded = _gradedWords.Contains(word);

            _inflight = new UndoEntry
            {
                Receipt = null,
                Queue = _queue.ToArray(),
                Index = _index,
                Answered = _answered,
                WordWasInGradedSet = wasGraded,
                Word = word,
                Quality = quality,
                CountAgain = _countAgain,
                CountFuzzy = _countFuzzy,
                CountKnown = _countKnown
            };
            _busy = true;
            _error = "";
            RelayoutSafe();
            Invalidate();

            EventHandler<ReviewGradeEventArgs> handler = GradeSubmitted;
            if (handler == null)
            {
                _busy = false;
                _inflight = null;
                _error = "评分功能尚未接入";
                RelayoutSafe();
                Invalidate();
                return;
            }
            handler(this, new ReviewGradeEventArgs(word, quality, DateTime.Now, !wasGraded));
        }

        private void RequestDelete(VocabItem item)
        {
            if (item == null || _busy) return;
            string word = item.Word ?? "";
            if (word.Length == 0) return;

            DialogResult confirm = MessageBox.Show(this, "确定删除单词 " + word + "？", "删除单词",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
            if (confirm != DialogResult.OK) return;

            Action<string> handler = DeleteRequested;
            if (handler == null)
            {
                _error = "删除功能尚未接入";
                RelayoutSafe();
                Invalidate();
                return;
            }

            _busy = true;
            _pendingDeleteWord = word;
            _error = "";
            RelayoutSafe();
            Invalidate();
            handler(word);
        }

        private void RaiseAudioFor(VocabItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.Word)) return;
            EventHandler<string> handler = AudioRequested;
            if (handler != null) handler(this, item.Word);
        }

        private void RaiseAudioRequested()
        {
            if (_vocabMode)
            {
                RaiseAudioFor(_detailItem);
                return;
            }
            SessionCard card = CurrentCard();
            if (card == null || card.Item == null || string.IsNullOrEmpty(card.Item.Word)) return;
            RaiseAudioFor(card.Item);
        }

        // ------------------------------------------------------------------ vocab tab

        private void CreateVocabControls()
        {
            _search = new TextBox();
            _search.BorderStyle = BorderStyle.None;
            _search.BackColor = PopupTheme.Background;
            _search.ForeColor = PopupTheme.TextPrimary;
            _search.AutoSize = false;
            _search.Visible = false;
            _search.TextChanged += OnVocabSearchChanged;
            Controls.Add(_search);

            _list = new ListBox();
            _list.BorderStyle = BorderStyle.None;
            _list.BackColor = PopupTheme.Background;
            _list.ForeColor = PopupTheme.TextPrimary;
            _list.DrawMode = DrawMode.OwnerDrawFixed;
            _list.IntegralHeight = false;
            _list.Visible = false;
            _list.DrawItem += OnVocabItemDraw;
            _list.SelectedIndexChanged += OnVocabSelectionChanged;
            Controls.Add(_list);
        }

        private void OnVocabSearchChanged(object sender, EventArgs e)
        {
            if (_syncingList) return;
            RebuildVocabList();
            RelayoutSafe();
            Invalidate();
        }

        private void OnVocabSelectionChanged(object sender, EventArgs e)
        {
            if (_syncingList) return;
            UpdateDetailFromList();
            _detailScroll = 0;
            RelayoutSafe();
            Invalidate();
        }

        private void UpdateDetailFromList()
        {
            int index = _list.SelectedIndex;
            _detailItem = index >= 0 && index < _vocabView.Count ? _vocabView[index] : null;
        }

        private void RebuildVocabList()
        {
            if (_list == null) return;
            string selectedWord = _detailItem == null ? "" : _detailItem.Word;
            string query = _search == null ? "" : (_search.Text ?? "").Trim();

            _syncingList = true;
            _list.BeginUpdate();
            try
            {
                _list.Items.Clear();
                _vocabView.Clear();
                for (int i = 0; i < _all.Length; i++)
                {
                    VocabItem item = _all[i];
                    if (item == null || string.IsNullOrEmpty(item.Word)) continue;
                    if (query.Length > 0 && !Matches(item, query)) continue;
                    _vocabView.Add(item);
                    _list.Items.Add(item.Word);
                }

                int target = -1;
                if (selectedWord.Length > 0)
                {
                    for (int i = 0; i < _vocabView.Count; i++)
                    {
                        if (SameWord(_vocabView[i].Word, selectedWord)) { target = i; break; }
                    }
                }
                if (target < 0 && _vocabView.Count > 0) target = 0;
                _list.SelectedIndex = target;
            }
            finally
            {
                _list.EndUpdate();
                _syncingList = false;
            }
            UpdateDetailFromList();
        }

        private static bool Matches(VocabItem item, string query)
        {
            if (item == null) return false;
            if (!string.IsNullOrEmpty(item.Word) && item.Word.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (!string.IsNullOrEmpty(item.Context) &&
                item.Context.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (item.Definitions != null)
            {
                for (int i = 0; i < item.Definitions.Length; i++)
                {
                    string def = item.Definitions[i];
                    if (!string.IsNullOrEmpty(def) && def.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            return false;
        }

        private void OnVocabItemDraw(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _list.Items.Count || _fonts == null) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            Color back = selected ? PopupTheme.AccentSoft : PopupTheme.Background;
            using (var brush = new SolidBrush(back))
            {
                e.Graphics.FillRectangle(brush, e.Bounds);
            }

            string text = Convert.ToString(_list.Items[e.Index]);
            var textRect = new Rectangle(e.Bounds.X + S(10), e.Bounds.Y, Math.Max(0, e.Bounds.Width - S(18)),
                e.Bounds.Height);
            using (var brush = new SolidBrush(selected ? PopupTheme.Accent : PopupTheme.TextPrimary))
            {
                e.Graphics.DrawString(PopupTheme.Ellipsize(e.Graphics, text, _fonts.Body, textRect.Width),
                    _fonts.Body, brush, textRect, _formatEllipsis);
            }
        }

        // ------------------------------------------------------------------ measurement / DPI

        private static StringFormat CreateFormat(StringAlignment horizontal, StringAlignment vertical)
        {
            var format = new StringFormat(StringFormat.GenericTypographic);
            format.FormatFlags |= StringFormatFlags.NoWrap;
            format.Trimming = StringTrimming.None;
            format.Alignment = horizontal;
            format.LineAlignment = vertical;
            return format;
        }

        /// <summary>
        /// Measurement surface. It mirrors the paint surface (pixel units, ClearType, the same
        /// DPI) so layout and painting agree at every scale factor.
        /// </summary>
        private void EnsureMeasure()
        {
            if (_measureGraphics != null) return;
            _measureBitmap = new Bitmap(1, 1);
            try { _measureBitmap.SetResolution(_dpi, _dpi); }
            catch (ArgumentException) { }
            _measureGraphics = Graphics.FromImage(_measureBitmap);
            _measureGraphics.PageUnit = GraphicsUnit.Pixel;
            _measureGraphics.PageScale = 1f;
            _measureGraphics.SmoothingMode = SmoothingMode.AntiAlias;
            _measureGraphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            _measureGraphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        }

        private void ReleaseMeasure()
        {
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
        }

        private void EnsureFonts()
        {
            if (_fonts == null) _fonts = new PopupFonts(_scale);
            _fonts.Rebuild(_scale);
        }

        private void ApplyDpiMetrics()
        {
            int dpi = PopupNative.GetDpiForWindowSafe(Handle);
            if (dpi <= 0) dpi = 96;
            float scale = Math.Max(0.5f, dpi / 96f);
            if (Math.Abs(scale - _scale) < 0.001f && _fonts != null) return;

            _dpi = dpi;
            _scale = scale;
            EnsureFonts();
            ReleaseMeasure();
            _controlScale = -1f;
        }

        private void ApplySizing()
        {
            int width = S(740);
            int height = S(580);
            try
            {
                Rectangle work = Screen.FromControl(this).WorkingArea;
                width = Math.Min(width, Math.Max(S(520), work.Width - S(30)));
                height = Math.Min(height, Math.Max(S(420), work.Height - S(30)));
            }
            catch (Exception)
            {
            }
            ClientSize = new Size(width, height);
        }

        /// <summary>Rebuild the pixel fonts and child fonts when the scale factor changed.</summary>
        private void ApplyControlMetrics(Graphics g)
        {
            if (Math.Abs(_controlScale - _scale) < 0.001f) return;
            _controlScale = _scale;
            if (_search != null) _search.Font = _fonts.BodySmall;
            if (_list != null)
            {
                _list.Font = _fonts.Body;
                int itemHeight = LineHeight(g, _fonts.Body) + S(12);
                if (_list.ItemHeight != itemHeight) _list.ItemHeight = itemHeight;
            }
        }

        private void RelayoutSafe()
        {
            if (!IsHandleCreated || ClientSize.Width <= 0) return;
            EnsureMeasure();
            EnsureFonts();
            Relayout(_measureGraphics);
        }

        private int S(int logical)
        {
            int value = (int)Math.Round(logical * _scale);
            return value < 1 ? 1 : value;
        }

        private static int LineHeight(Graphics g, Font font)
        {
            if (font == null) return 1;
            int height = (int)Math.Ceiling(g.MeasureString("国Ag", font, PointF.Empty, PopupTheme.LineFormat).Height);
            return Math.Max(height, font.Height);
        }

        private static Color Blend(Color from, Color to, float amount)
        {
            if (amount <= 0f) return from;
            if (amount >= 1f) return to;
            int r = (int)Math.Round(from.R + (to.R - from.R) * amount);
            int g = (int)Math.Round(from.G + (to.G - from.G) * amount);
            int b = (int)Math.Round(from.B + (to.B - from.B) * amount);
            return Color.FromArgb(from.A, r, g, b);
        }

        // ------------------------------------------------------------------ layout

        private void Relayout(Graphics g)
        {
            EnsureFonts();
            ApplyControlMetrics(g);
            EnsureCueBanner();

            int width = ClientSize.Width;
            int height = ClientSize.Height;
            int pad = S(24);
            _pad = pad;
            int inner = Math.Max(0, width - pad * 2);
            int smallLine = LineHeight(g, _fonts.BodySmall);
            int hintLine = LineHeight(g, _fonts.Hint);
            int tabHeight = S(30);
            int top = pad;

            int reviewText = (int)Math.Ceiling(Math.Max(PopupTheme.Measure(g, "复习", _fonts.Section),
                PopupTheme.Measure(g, "复习", _fonts.Button)));
            int vocabText = (int)Math.Ceiling(Math.Max(PopupTheme.Measure(g, "词库", _fonts.Section),
                PopupTheme.Measure(g, "词库", _fonts.Button)));
            int reviewTabWidth = Math.Max(S(64), reviewText + S(30));
            int vocabTabWidth = Math.Max(S(64), vocabText + S(30));
            _tabReviewRect = new Rectangle(pad, top, reviewTabWidth, tabHeight);
            _tabVocabRect = new Rectangle(pad + reviewTabWidth + S(6), top, vocabTabWidth, tabHeight);

            int undoWidth = Math.Max(S(64),
                (int)Math.Ceiling(PopupTheme.Measure(g, "撤销", _fonts.BodySmall)) + S(28));
            int autoWidth = Math.Max(S(112),
                (int)Math.Ceiling(PopupTheme.Measure(g, "自动发音: 开", _fonts.BodySmall)) + S(26));
            int right = width - pad;
            _autoAudioRect = new Rectangle(right - autoWidth, top, autoWidth, tabHeight);
            _undoRect = new Rectangle(_autoAudioRect.Left - S(8) - undoWidth, top, undoWidth, tabHeight);
            if (_undoRect.X < _tabVocabRect.Right + S(10))
            {
                _undoRect = Rectangle.Empty;
                if (_autoAudioRect.X < _tabVocabRect.Right + S(10)) _autoAudioRect = Rectangle.Empty;
            }

            int quotaTop = top + tabHeight + S(12);
            int labelWidth = S(78);
            int barHeight = S(4);
            int sessionWidth = Math.Max(S(88), inner / 4);
            int available = inner - labelWidth * 2 - S(6) * 2 - S(18) - sessionWidth - S(12);
            int barWidth = Math.Max(S(24), Math.Min(S(88), available / 2));
            int barY = quotaTop + (smallLine - barHeight) / 2;
            int x = pad;
            _newLabelRect = new Rectangle(x, quotaTop, Math.Max(S(40), labelWidth), smallLine);
            x += labelWidth + S(6);
            _newBarRect = new Rectangle(x, barY, barWidth, barHeight);
            x += barWidth + S(18);
            _revLabelRect = new Rectangle(x, quotaTop, Math.Max(S(40), labelWidth), smallLine);
            x += labelWidth + S(6);
            _revBarRect = new Rectangle(x, barY, barWidth, barHeight);
            x += barWidth + S(12);
            _sessionTextRect = new Rectangle(x, quotaTop, Math.Max(0, right - x), smallLine);
            _headerBottom = quotaTop + smallLine + S(10);

            int footerTop = height - S(14) - hintLine;
            _hintRect = new Rectangle(pad, footerTop, Math.Max(0, inner / 2), hintLine);
            _audioStatusRect = new Rectangle(pad + inner / 2, footerTop, Math.Max(0, inner - inner / 2), hintLine);

            _errorRect = Rectangle.Empty;
            _errorLines.Clear();
            int bodyTop = _headerBottom + S(12);
            if (_error.Length > 0)
            {
                _errorLines = PopupTheme.Wrap(g, _error, _fonts.BodySmall, Math.Max(S(60), inner - S(22)), 2);
                int errorHeight = _errorLines.Count * smallLine + S(12);
                _errorRect = new Rectangle(pad, bodyTop, inner, errorHeight);
                bodyTop += errorHeight + S(12);
            }
            _bodyTop = bodyTop;

            _bigWordRect = Rectangle.Empty;
            _badgeRect = Rectangle.Empty;
            _phoneRect = Rectangle.Empty;
            _contextRect = Rectangle.Empty;
            _answerRect = Rectangle.Empty;
            _defsLabelRect = Rectangle.Empty;
            _defsRect = Rectangle.Empty;
            _grade1Rect = Rectangle.Empty;
            _grade2Rect = Rectangle.Empty;
            _grade3Rect = Rectangle.Empty;
            _submitRect = Rectangle.Empty;
            _audioRect = Rectangle.Empty;
            _emptyVocabRect = Rectangle.Empty;
            _closeRect = Rectangle.Empty;
            _searchFrameRect = Rectangle.Empty;
            _listFrameRect = Rectangle.Empty;
            _detailRect = Rectangle.Empty;
            _detailWordRect = Rectangle.Empty;
            _detailPhoneRect = Rectangle.Empty;
            _detailMetaRect = Rectangle.Empty;
            _detailContextRect = Rectangle.Empty;
            _detailDefsRect = Rectangle.Empty;
            _playRect = Rectangle.Empty;
            _deleteRect = Rectangle.Empty;
            _defsContentHeight = 0;
            _detailContentHeight = 0;

            if (_vocabMode)
            {
                LayoutVocab(g, width, pad, inner, smallLine, bodyTop, footerTop);
                return;
            }

            int gradeHeight = S(52);
            int gradeTop = footerTop - S(12) - gradeHeight;
            int gradeGap = S(10);
            int gradeWidth = Math.Max(S(60), (inner - gradeGap * 2) / 3);
            _grade1Rect = new Rectangle(pad, gradeTop, gradeWidth, gradeHeight);
            _grade2Rect = new Rectangle(pad + gradeWidth + gradeGap, gradeTop, gradeWidth, gradeHeight);
            _grade3Rect = new Rectangle(pad + (gradeWidth + gradeGap) * 2, gradeTop,
                Math.Max(S(60), inner - (gradeWidth + gradeGap) * 2), gradeHeight);
            _submitRect = new Rectangle(pad, gradeTop, inner, gradeHeight);

            if (_queue.Count == 0)
            {
                int buttonTop = Math.Min(bodyTop + S(150), gradeTop - S(52));
                if (buttonTop < bodyTop + S(60)) buttonTop = bodyTop + S(60);
                int buttonWidth = Math.Min(inner, S(340));
                int half = (buttonWidth - S(10)) / 2;
                _emptyVocabRect = new Rectangle(pad + (inner - buttonWidth) / 2, buttonTop, half, S(40));
                _closeRect = new Rectangle(_emptyVocabRect.Right + S(10), buttonTop,
                    Math.Max(S(60), buttonWidth - half - S(10)), S(40));
                return;
            }

            if (_finished)
            {
                int buttonTop = Math.Min(bodyTop + S(170), gradeTop - S(52));
                if (buttonTop < bodyTop + S(80)) buttonTop = bodyTop + S(80);
                _closeRect = new Rectangle(pad + (inner - S(180)) / 2, buttonTop, S(180), S(40));
                return;
            }

            RefreshPreviewCache();
            SessionCard card = CurrentCard();
            VocabItem item = card == null ? null : card.Item;
            if (item == null) return;

            int bigLine = LineHeight(g, _fonts.Big);
            int bodyLine = LineHeight(g, _fonts.Body);
            int audioSize = S(38);
            int badgeHeight = smallLine + S(8);
            int badgeWidth = card.Requeued
                ? (int)Math.Ceiling(PopupTheme.Measure(g, "回炉重练", _fonts.BodySmall)) + S(16)
                : 0;

            int y = bodyTop + S(8);
            int audioLeft = width - pad - audioSize;
            if (badgeWidth > 0 && audioLeft - S(10) - badgeWidth > pad + S(120))
            {
                _badgeRect = new Rectangle(audioLeft - S(10) - badgeWidth, y + (bigLine - badgeHeight) / 2,
                    badgeWidth, badgeHeight);
            }
            int wordRight = _badgeRect.Width > 0 ? _badgeRect.Left - S(10) : audioLeft - S(12);
            _bigWordRect = new Rectangle(pad, y, Math.Max(0, wordRight - pad), bigLine);
            _audioRect = new Rectangle(audioLeft, y + (bigLine - audioSize) / 2, audioSize, audioSize);
            y += bigLine + S(2);

            _phoneRect = new Rectangle(pad, y, inner, smallLine);
            y += smallLine + S(8);

            if (!string.IsNullOrEmpty(item.Context))
            {
                List<string> lines = PopupTheme.Wrap(g, item.Context, _fonts.BodySmall, Math.Max(S(40), inner - S(12)), 3);
                int contextHeight = lines.Count * smallLine + S(4);
                _contextRect = new Rectangle(pad, y, inner, contextHeight);
                y += contextHeight + S(12);
            }

            if (!_answered)
            {
                // Sit the primary action inside the space the definitions will occupy, so a tall
                // window does not leave one big empty band under the button.
                int answerTop = y + Math.Max(0, gradeTop - S(16) - y - S(40)) * 2 / 5;
                if (answerTop + S(40) > gradeTop - S(8)) answerTop = Math.Max(y, gradeTop - S(8) - S(40));
                _answerRect = new Rectangle((width - S(236)) / 2, answerTop, S(236), S(40));
                return;
            }

            _defsLabelRect = new Rectangle(pad, y, inner, LineHeight(g, _fonts.Section));
            y += _defsLabelRect.Height + S(4);
            int defsBottom = gradeTop - S(10);
            _defsRect = new Rectangle(pad, y, inner, Math.Max(0, defsBottom - y));

            int contentY = MeasureDefinitions(g, item, _defsRect.Width - S(12), bodyLine);
            _defsContentHeight = contentY;
            int maxScroll = Math.Max(0, _defsContentHeight - _defsRect.Height);
            if (_defsScroll > maxScroll) _defsScroll = maxScroll;
            if (_defsScroll < 0) _defsScroll = 0;
        }

        private void LayoutVocab(Graphics g, int width, int pad, int inner, int smallLine, int bodyTop, int footerTop)
        {
            int searchHeight = S(34);
            _searchFrameRect = new Rectangle(pad, bodyTop, inner, searchHeight);
            if (_search != null)
            {
                int boxHeight = Math.Max(S(18), _search.PreferredHeight);
                int boxWidth = Math.Max(S(40), _searchFrameRect.Width - S(24));
                int boxY = _searchFrameRect.Y + Math.Max(0, (_searchFrameRect.Height - boxHeight) / 2);
                SetControlBounds(_search, new Rectangle(_searchFrameRect.X + S(12), boxY, boxWidth, boxHeight));
            }

            int listTop = _searchFrameRect.Bottom + S(12);
            int listBottom = footerTop - S(10);
            int listWidth = Math.Max(S(150), Math.Min(S(240), inner / 3));
            _listFrameRect = new Rectangle(pad, listTop, listWidth, Math.Max(0, listBottom - listTop));

            if (_list != null)
            {
                var listBounds = new Rectangle(_listFrameRect.X + S(6), _listFrameRect.Y + S(6),
                    Math.Max(0, _listFrameRect.Width - S(12)), Math.Max(0, _listFrameRect.Height - S(12)));
                SetControlBounds(_list, listBounds);
            }

            int detailX = _listFrameRect.Right + S(16);
            int detailWidth = Math.Max(0, width - pad - detailX);
            _detailRect = new Rectangle(detailX, listTop, detailWidth, Math.Max(0, listBottom - listTop));
            if (_detailItem == null || detailWidth < S(80)) return;

            VocabItem item = _detailItem;
            int y = _detailRect.Top;
            int wordLine = LineHeight(g, _fonts.Word);
            _detailWordRect = new Rectangle(detailX, y, detailWidth, wordLine);
            y += wordLine + S(2);

            _detailPhoneRect = new Rectangle(detailX, y, detailWidth, smallLine);
            y += smallLine + S(8);

            List<string> meta = PopupTheme.Wrap(g, BuildMeta(item), _fonts.BodySmall, detailWidth, 3);
            int metaHeight = meta.Count * smallLine;
            _detailMetaRect = new Rectangle(detailX, y, detailWidth, metaHeight);
            y += metaHeight + S(10);

            if (!string.IsNullOrEmpty(item.Context))
            {
                List<string> context = PopupTheme.Wrap(g, item.Context, _fonts.BodySmall, Math.Max(S(40), detailWidth - S(12)), 3);
                int contextHeight = context.Count * smallLine + S(4);
                _detailContextRect = new Rectangle(detailX, y, detailWidth, contextHeight);
                y += contextHeight + S(12);
            }

            int buttonHeight = S(34);
            int buttonTop = _detailRect.Bottom - buttonHeight;
            int buttonWidth = Math.Max(S(76),
                (int)Math.Ceiling(Math.Max(PopupTheme.Measure(g, "发音", _fonts.BodySmall),
                    PopupTheme.Measure(g, "删除单词", _fonts.BodySmall))) + S(28));
            if (buttonWidth * 2 + S(10) > detailWidth) buttonWidth = Math.Max(S(56), (detailWidth - S(10)) / 2);
            _deleteRect = new Rectangle(detailX + detailWidth - buttonWidth, buttonTop, buttonWidth, buttonHeight);
            _playRect = new Rectangle(_deleteRect.Left - S(10) - buttonWidth, buttonTop, buttonWidth, buttonHeight);

            int defsTop = y;
            int defsBottom = buttonTop - S(12);
            if (defsTop < defsBottom)
            {
                _detailDefsRect = new Rectangle(detailX, defsTop, detailWidth, defsBottom - defsTop);
                int bodyLine = LineHeight(g, _fonts.Body);
                int contentHeight = MeasureDefinitions(g, item, _detailDefsRect.Width - S(12), bodyLine);
                _detailContentHeight = contentHeight;
                int maxScroll = Math.Max(0, _detailContentHeight - _detailDefsRect.Height);
                if (_detailScroll > maxScroll) _detailScroll = maxScroll;
                if (_detailScroll < 0) _detailScroll = 0;
            }
        }

        private int MeasureDefinitions(Graphics g, VocabItem item, int width, int bodyLine)
        {
            int content = 0;
            if (item == null || item.Definitions == null || item.Definitions.Length == 0) return bodyLine;
            int textWidth = Math.Max(S(40), width);
            for (int i = 0; i < item.Definitions.Length; i++)
            {
                string definition = item.Definitions[i];
                if (string.IsNullOrEmpty(definition)) continue;
                List<string> lines = PopupTheme.Wrap(g, "·  " + definition, _fonts.Body, textWidth, 0);
                content += lines.Count * bodyLine + S(7);
            }
            return content;
        }

        private string BuildMeta(VocabItem item)
        {
            string ease = item.Ease.ToString("0.0#", CultureInfo.InvariantCulture);
            string due = item.Due == DateTime.MinValue
                ? "—"
                : item.Due.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            return "复习次数 " + item.Reps + "    间隔 " + item.Interval + " 天    难度系数 " + ease +
                   "    遗忘次数 " + item.Lapses + "\n下次复习 " + due;
        }

        /// <summary>
        /// Child controls accept pixel bounds; assigning identical bounds is skipped so the
        /// DPI change and every repaint stay flicker free.
        /// </summary>
        private static void SetControlBounds(Control control, Rectangle bounds)
        {
            if (control == null) return;
            if (control.Bounds == bounds) return;
            control.Bounds = bounds;
        }

        // ------------------------------------------------------------------ paint

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            EnsureFonts();
            Relayout(e.Graphics);

            Graphics g = e.Graphics;
            PopupTheme.Prepare(g);
            g.Clear(PopupTheme.Background);

            PaintHeader(g);
            PaintErrorBanner(g);
            if (_vocabMode) PaintVocab(g);
            else PaintReview(g);
            PaintFooter(g);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Painted in OnPaint.
        }

        private void PaintHeader(Graphics g)
        {
            DrawTab(g, _tabReviewRect, "复习", !_vocabMode);
            DrawTab(g, _tabVocabRect, "词库", _vocabMode);

            if (_undoRect.Width > 0)
            {
                bool enabled = !_busy && _undo.Count > 0;
                Color fill = PopupTheme.ButtonBackground;
                if (!enabled) fill = PopupTheme.DisabledBackground;
                else if (_hover == 9) fill = PopupTheme.ButtonHover;
                PopupTheme.FillRoundRect(g, _undoRect, S(8), fill);
                using (var brush = new SolidBrush(enabled ? PopupTheme.TextPrimary : PopupTheme.Hint))
                {
                    g.DrawString("撤销", _fonts.BodySmall, brush, _undoRect, _formatCenter);
                }
            }

            if (_autoAudioRect.Width > 0)
            {
                Color fill = _autoAudio ? PopupTheme.AccentSoft : PopupTheme.ButtonBackground;
                if (_hover == 10)
                    fill = _autoAudio
                        ? Blend(PopupTheme.AccentSoft, PopupTheme.Accent, 0.14f)
                        : PopupTheme.ButtonHover;
                PopupTheme.FillRoundRect(g, _autoAudioRect, S(8), fill);
                string text = _autoAudio ? "自动发音: 开" : "自动发音: 关";
                using (var brush = new SolidBrush(_autoAudio ? PopupTheme.Accent : PopupTheme.TextSecondary))
                {
                    g.DrawString(PopupTheme.Ellipsize(g, text, _fonts.BodySmall, _autoAudioRect.Width - S(12)),
                        _fonts.BodySmall, brush, _autoAudioRect, _formatCenter);
                }
            }

            PaintQuotaRow(g);

            using (var pen = new Pen(PopupTheme.Divider))
            {
                g.DrawLine(pen, _pad, _headerBottom, ClientSize.Width - _pad, _headerBottom);
            }
        }

        private void PaintQuotaRow(Graphics g)
        {
            string newText = "新词 " + _dailyNewUsed + "/" + _dailyNewLimit;
            string reviewText = "复习 " + _dailyReviewUsed + "/" + _dailyReviewLimit;
            using (var brush = new SolidBrush(PopupTheme.TextSecondary))
            {
                g.DrawString(PopupTheme.Ellipsize(g, newText, _fonts.BodySmall, _newLabelRect.Width),
                    _fonts.BodySmall, brush, _newLabelRect, _formatLeftMiddle);
                g.DrawString(PopupTheme.Ellipsize(g, reviewText, _fonts.BodySmall, _revLabelRect.Width),
                    _fonts.BodySmall, brush, _revLabelRect, _formatLeftMiddle);
            }

            DrawProgress(g, _newBarRect, _dailyNewUsed, _dailyNewLimit, PopupTheme.Accent);
            DrawProgress(g, _revBarRect, _dailyReviewUsed, _dailyReviewLimit,
                Blend(PopupTheme.Accent, Color.White, 0.5f));

            string session;
            if (_vocabMode) session = "词库 " + _all.Length + " 词";
            else if (_queue.Count == 0) session = "0 / 0";
            else if (_finished) session = "已完成 " + _queue.Count + " 张";
            else session = "第 " + (_index + 1) + " / " + _queue.Count + " 张";

            using (var brush = new SolidBrush(PopupTheme.Hint))
            {
                g.DrawString(PopupTheme.Ellipsize(g, session, _fonts.BodySmall, _sessionTextRect.Width),
                    _fonts.BodySmall, brush, _sessionTextRect, _formatRight);
            }
        }

        private void DrawProgress(Graphics g, Rectangle rect, int used, int limit, Color fill)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            int radius = Math.Max(1, rect.Height / 2);
            PopupTheme.FillRoundRect(g, rect, radius, PopupTheme.Divider);
            if (limit <= 0 || used <= 0) return;

            float fraction = Math.Min(1f, used / (float)limit);
            int width = (int)Math.Round(rect.Width * fraction);
            if (width < radius * 2) width = Math.Min(rect.Width, radius * 2);
            PopupTheme.FillRoundRect(g, new Rectangle(rect.X, rect.Y, width, rect.Height), radius, fill);
        }

        private void DrawTab(Graphics g, Rectangle rect, string text, bool active)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            Color fill = active ? PopupTheme.AccentSoft : PopupTheme.Background;
            if (!active && _hover == (active ? 7 : 8)) fill = PopupTheme.ButtonBackground;
            if (active || _hover == 7 || _hover == 8)
            {
                PopupTheme.FillRoundRect(g, rect, S(8), fill);
            }
            using (var brush = new SolidBrush(active ? PopupTheme.Accent : PopupTheme.TextSecondary))
            {
                g.DrawString(text, active ? _fonts.Section : _fonts.Button, brush, rect, _formatCenter);
            }
        }

        private void PaintErrorBanner(Graphics g)
        {
            if (_errorRect.Width <= 0 || _errorRect.Height <= 0) return;
            Color fill = Color.FromArgb(253, 240, 240);
            PopupTheme.FillRoundRect(g, _errorRect, S(8), fill);
            using (var brush = new SolidBrush(PopupTheme.Error))
            {
                int lineHeight = LineHeight(g, _fonts.BodySmall);
                int y = _errorRect.Y + S(6);
                for (int i = 0; i < _errorLines.Count; i++)
                {
                    g.DrawString(_errorLines[i], _fonts.BodySmall, brush,
                        new RectangleF(_errorRect.X + S(12), y, Math.Max(0, _errorRect.Width - S(24)), lineHeight),
                        _formatLeft);
                    y += lineHeight;
                }
            }
        }

        private void PaintReview(Graphics g)
        {
            if (_queue.Count == 0)
            {
                PaintEmpty(g);
                return;
            }
            if (_finished)
            {
                PaintFinished(g);
                return;
            }
            PaintCard(g);
        }

        private void PaintCard(Graphics g)
        {
            SessionCard card = CurrentCard();
            VocabItem item = card == null ? null : card.Item;
            if (item == null) return;

            using (var brush = new SolidBrush(PopupTheme.TextPrimary))
            {
                g.DrawString(PopupTheme.Ellipsize(g, item.Word, _fonts.Big, _bigWordRect.Width), _fonts.Big,
                    brush, _bigWordRect, _formatLeft);
            }

            if (_badgeRect.Width > 0)
            {
                PopupTheme.FillRoundRect(g, _badgeRect, S(6), PopupTheme.AccentSoft);
                using (var brush = new SolidBrush(PopupTheme.Accent))
                {
                    g.DrawString("回炉重练", _fonts.BodySmall, brush, _badgeRect, _formatCenter);
                }
            }

            string phone = string.IsNullOrEmpty(item.Phone) ? "" : "/" + item.Phone.Trim('/') + "/";
            if (phone.Length > 0)
            {
                using (var brush = new SolidBrush(PopupTheme.TextSecondary))
                {
                    g.DrawString(PopupTheme.Ellipsize(g, phone, _fonts.BodySmall, _phoneRect.Width),
                        _fonts.BodySmall, brush, _phoneRect, _formatLeft);
                }
            }

            DrawIconButton(g, _audioRect, 6, PopupTheme.TextSecondary);
            PaintContext(g, item, _contextRect);

            if (!_answered)
            {
                DrawButton(g, _answerRect, "显示答案  (Space / Enter)", PopupTheme.Accent, Color.White,
                    _hover == 1, true);
                return;
            }

            using (var brush = new SolidBrush(PopupTheme.TextSecondary))
            {
                g.DrawString("释义", _fonts.Section, brush, _defsLabelRect, _formatLeft);
            }

            PaintDefinitions(g, item, _defsRect, _defsScroll, _defsContentHeight);
            PaintScrollbar(g, _defsRect, _defsContentHeight, _defsScroll);

            if (_busy)
            {
                DrawButton(g, _submitRect, "保存中...", PopupTheme.DisabledBackground, PopupTheme.Hint, false, false);
                return;
            }

            DrawGradeButton(g, _grade1Rect, "1  重来", "本轮重练", Color.FromArgb(252, 236, 236),
                PopupTheme.Error, _hover == 2);
            DrawGradeButton(g, _grade2Rect, "2  模糊", _previewFuzzy, PopupTheme.ButtonBackground,
                PopupTheme.TextPrimary, _hover == 3);
            DrawGradeButton(g, _grade3Rect, "3  认识", _previewKnown, PopupTheme.Accent, Color.White, _hover == 4);
        }

        private void PaintContext(Graphics g, VocabItem item, Rectangle rect)
        {
            if (rect.Height <= 0 || item == null || string.IsNullOrEmpty(item.Context)) return;
            using (var brush = new SolidBrush(Color.FromArgb(210, PopupTheme.Accent)))
            {
                g.FillRectangle(brush, rect.X, rect.Y + S(2), S(3), Math.Max(1, rect.Height - S(4)));
            }
            List<string> lines = PopupTheme.Wrap(g, item.Context, _fonts.BodySmall,
                Math.Max(S(40), rect.Width - S(12)), 3);
            int lineHeight = LineHeight(g, _fonts.BodySmall);
            using (var brush = new SolidBrush(PopupTheme.TextSecondary))
            {
                int y = rect.Y + S(3);
                for (int i = 0; i < lines.Count; i++)
                {
                    g.DrawString(lines[i], _fonts.BodySmall, brush,
                        new RectangleF(rect.X + S(12), y, Math.Max(0, rect.Width - S(12)), lineHeight),
                        _formatLeft);
                    y += lineHeight;
                }
            }
        }

        private void PaintDefinitions(Graphics g, VocabItem item, Rectangle rect, int scroll, int contentHeight)
        {
            if (rect.Height <= 0 || rect.Width <= 0) return;
            int lineHeight = LineHeight(g, _fonts.Body);
            int textWidth = Math.Max(S(40), rect.Width - S(12));

            g.SetClip(rect, CombineMode.Intersect);
            int y = rect.Top - scroll;
            if (item == null || item.Definitions == null || item.Definitions.Length == 0)
            {
                using (var brush = new SolidBrush(PopupTheme.Hint))
                {
                    g.DrawString("暂无释义", _fonts.Body, brush,
                        new RectangleF(rect.X, y, textWidth, lineHeight), _formatLeft);
                }
            }
            else
            {
                using (var brush = new SolidBrush(PopupTheme.TextPrimary))
                {
                    for (int i = 0; i < item.Definitions.Length; i++)
                    {
                        string definition = item.Definitions[i];
                        if (string.IsNullOrEmpty(definition)) continue;
                        List<string> lines = PopupTheme.Wrap(g, "·  " + definition, _fonts.Body, textWidth, 0);
                        for (int j = 0; j < lines.Count; j++)
                        {
                            g.DrawString(lines[j], _fonts.Body, brush,
                                new RectangleF(rect.X, y, textWidth, lineHeight), _formatLeft);
                            y += lineHeight;
                        }
                        y += S(3) + S(4);
                    }
                }
            }
            g.ResetClip();
        }

        private void PaintScrollbar(Graphics g, Rectangle rect, int contentHeight, int scroll)
        {
            int max = contentHeight - rect.Height;
            if (max <= 0 || contentHeight <= 0 || rect.Height <= S(10) || rect.Width <= 0) return;

            int trackHeight = rect.Height;
            int thumbHeight = Math.Max(S(20), (int)(trackHeight * (rect.Height / (float)contentHeight)));
            if (thumbHeight > trackHeight) thumbHeight = trackHeight;
            int thumbTop = rect.Top + (int)((trackHeight - thumbHeight) * (scroll / (float)max));
            var thumb = new Rectangle(rect.Right - S(4), thumbTop, S(3), thumbHeight);
            PopupTheme.FillRoundRect(g, thumb, S(2), Color.FromArgb(210, PopupTheme.Hint));
        }

        private void PaintEmpty(Graphics g)
        {
            int width = ClientSize.Width;
            int pad = _pad;
            int inner = Math.Max(0, width - pad * 2);
            int titleHeight = LineHeight(g, _fonts.Title);
            int bodyHeight = LineHeight(g, _fonts.Body);

            using (var brush = new SolidBrush(PopupTheme.TextPrimary))
            {
                g.DrawString("今日没有待复习单词", _fonts.Title, brush,
                    new RectangleF(pad, _bodyTop + S(40), inner, titleHeight * 2), _formatCenter);
            }
            string stats = "今日新卡 " + _dailyNewUsed + "/" + _dailyNewLimit +
                           "      今日复习 " + _dailyReviewUsed + "/" + _dailyReviewLimit;
            using (var brush = new SolidBrush(PopupTheme.TextSecondary))
            {
                g.DrawString(stats, _fonts.Body, brush,
                    new RectangleF(pad, _bodyTop + S(40) + titleHeight * 2 + S(10), inner, bodyHeight),
                    _formatCenter);
            }
            using (var brush = new SolidBrush(PopupTheme.Hint))
            {
                g.DrawString("去词库复习或清理单词，也可以继续积累新词",
                    _fonts.BodySmall, brush,
                    new RectangleF(pad, _bodyTop + S(40) + titleHeight * 2 + S(10) + bodyHeight + S(6), inner,
                        bodyHeight), _formatCenter);
            }

            DrawButton(g, _emptyVocabRect, "去词库看看", PopupTheme.Accent, Color.White, _hover == 11, true);
            DrawButton(g, _closeRect, "关闭", PopupTheme.ButtonBackground, PopupTheme.TextPrimary, _hover == 5,
                true);
        }

        private void PaintFinished(Graphics g)
        {
            int width = ClientSize.Width;
            int pad = _pad;
            int inner = Math.Max(0, width - pad * 2);
            int titleHeight = LineHeight(g, _fonts.Title);
            int bodyHeight = LineHeight(g, _fonts.Body);

            using (var brush = new SolidBrush(PopupTheme.TextPrimary))
            {
                g.DrawString("本轮复习完成", _fonts.Title, brush,
                    new RectangleF(pad, _bodyTop + S(50), inner, titleHeight * 2), _formatCenter);
            }
            string counts = "重来 " + _countAgain + "    模糊 " + _countFuzzy + "    认识 " + _countKnown;
            using (var brush = new SolidBrush(PopupTheme.TextSecondary))
            {
                g.DrawString(counts, _fonts.Body, brush,
                    new RectangleF(pad, _bodyTop + S(50) + titleHeight * 2 + S(12), inner, bodyHeight),
                    _formatCenter);
            }
            string undoHint = _undo.Count > 0 ? "Ctrl+Z 可撤销上一张" : "可以关闭窗口，稍后再来";
            using (var brush = new SolidBrush(PopupTheme.Hint))
            {
                g.DrawString(undoHint, _fonts.BodySmall, brush,
                    new RectangleF(pad, _bodyTop + S(50) + titleHeight * 2 + S(12) + bodyHeight + S(8), inner,
                        bodyHeight), _formatCenter);
            }
            DrawButton(g, _closeRect, "关闭", PopupTheme.Accent, Color.White, _hover == 5, true);
        }

        private void PaintVocab(Graphics g)
        {
            DrawFrame(g, _searchFrameRect, PopupTheme.Background, PopupTheme.Border, S(8));
            DrawFrame(g, _listFrameRect, PopupTheme.Background, PopupTheme.Border, S(8));

            if (_detailItem == null || _detailRect.Width <= 0)
            {
                using (var brush = new SolidBrush(PopupTheme.Hint))
                {
                    Rectangle rect = _detailRect.Width > 0
                        ? _detailRect
                        : new Rectangle(_pad, _bodyTop, Math.Max(0, ClientSize.Width - _pad * 2), S(80));
                    g.DrawString(_all.Length == 0 ? "词库还是空的" : "从左侧选择一个单词查看详情",
                        _fonts.Body, brush, rect, _formatCenter);
                }
                return;
            }

            VocabItem item = _detailItem;
            int lineHeight = LineHeight(g, _fonts.BodySmall);

            using (var brush = new SolidBrush(PopupTheme.TextPrimary))
            {
                g.DrawString(PopupTheme.Ellipsize(g, item.Word, _fonts.Word, _detailWordRect.Width),
                    _fonts.Word, brush, _detailWordRect, _formatLeft);
            }

            string phone = string.IsNullOrEmpty(item.Phone) ? "" : "/" + item.Phone.Trim('/') + "/";
            if (phone.Length > 0)
            {
                using (var brush = new SolidBrush(PopupTheme.TextSecondary))
                {
                    g.DrawString(phone, _fonts.BodySmall, brush, _detailPhoneRect, _formatLeft);
                }
            }

            List<string> meta = PopupTheme.Wrap(g, BuildMeta(item), _fonts.BodySmall,
                Math.Max(S(40), _detailMetaRect.Width), 3);
            using (var brush = new SolidBrush(PopupTheme.TextSecondary))
            {
                int y = _detailMetaRect.Y;
                for (int i = 0; i < meta.Count; i++)
                {
                    g.DrawString(meta[i], _fonts.BodySmall, brush,
                        new RectangleF(_detailMetaRect.X, y, _detailMetaRect.Width, lineHeight), _formatLeft);
                    y += lineHeight;
                }
            }

            PaintContext(g, item, _detailContextRect);
            PaintDefinitions(g, item, _detailDefsRect, _detailScroll, _detailContentHeight);
            PaintScrollbar(g, _detailDefsRect, _detailContentHeight, _detailScroll);

            DrawButton(g, _playRect, "发音", PopupTheme.ButtonBackground, PopupTheme.TextPrimary, _hover == 12,
                true);
            DrawButton(g, _deleteRect, "删除单词", Color.FromArgb(252, 236, 236), PopupTheme.Error,
                _hover == 13, !_busy);
        }

        private void DrawFrame(Graphics g, Rectangle rect, Color fill, Color border, int radius)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            using (GraphicsPath path = PopupTheme.RoundedPath(rect, radius))
            {
                using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
                using (var pen = new Pen(border)) g.DrawPath(pen, path);
            }
        }

        private void PaintFooter(Graphics g)
        {
            string hint;
            if (_vocabMode)
            {
                hint = _busy ? "正在保存..." : "输入关键词筛选 · 方向键浏览 · Enter 发音 · Esc 关闭";
            }
            else if (_busy)
            {
                hint = "正在保存...";
            }
            else if (_queue.Count == 0 || _finished)
            {
                hint = _undo.Count > 0 ? "Ctrl+Z 撤销上一张 · Esc 关闭" : "Esc 关闭";
            }
            else if (!_answered)
            {
                hint = "Space / Enter 显示答案 · P 发音 · Esc 关闭";
            }
            else
            {
                hint = "1 重来 · 2 模糊 · 3 认识 · P 发音 · Ctrl+Z 撤销 · Esc 关闭";
            }

            using (var brush = new SolidBrush(PopupTheme.Hint))
            {
                g.DrawString(PopupTheme.Ellipsize(g, hint, _fonts.Hint, _hintRect.Width), _fonts.Hint, brush,
                    _hintRect, _formatLeftMiddle);
            }

            if (!string.IsNullOrEmpty(_audioStatus))
            {
                using (var brush = new SolidBrush(PopupTheme.Accent))
                {
                    g.DrawString(PopupTheme.Ellipsize(g, _audioStatus, _fonts.Hint, _audioStatusRect.Width),
                        _fonts.Hint, brush, _audioStatusRect, _formatRight);
                }
            }
        }

        private void DrawButton(Graphics g, Rectangle rect, string text, Color fill, Color textColor, bool hover,
            bool enabled)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            Color actual = fill;
            if (hover && enabled) actual = Lighten(fill);
            if (!enabled) actual = PopupTheme.DisabledBackground;
            PopupTheme.FillRoundRect(g, rect, S(8), actual);
            using (var brush = new SolidBrush(!enabled ? PopupTheme.Hint : textColor))
            {
                g.DrawString(PopupTheme.Ellipsize(g, text, _fonts.Button, rect.Width - S(12)), _fonts.Button, brush,
                    rect, _formatCenter);
            }
        }

        private void DrawGradeButton(Graphics g, Rectangle rect, string title, string subtitle, Color fill,
            Color textColor, bool hover)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            Color actual = hover ? Lighten(fill) : fill;
            PopupTheme.FillRoundRect(g, rect, S(8), actual);

            int width = Math.Max(0, rect.Width - S(12));
            if (string.IsNullOrEmpty(subtitle))
            {
                using (var brush = new SolidBrush(textColor))
                {
                    g.DrawString(PopupTheme.Ellipsize(g, title, _fonts.Button, width), _fonts.Button, brush, rect,
                        _formatCenter);
                }
                return;
            }

            int lineHeight = LineHeight(g, _fonts.Button);
            int subtitleHeight = LineHeight(g, _fonts.Hint);
            int total = lineHeight + subtitleHeight;
            int top = rect.Y + Math.Max(0, (rect.Height - total) / 2);
            var titleRect = new Rectangle(rect.X, top, rect.Width, lineHeight);
            var subtitleRect = new Rectangle(rect.X, top + lineHeight, rect.Width, subtitleHeight);

            using (var brush = new SolidBrush(textColor))
            {
                g.DrawString(PopupTheme.Ellipsize(g, title, _fonts.Button, width), _fonts.Button, brush, titleRect,
                    _formatCenter);
            }
            using (var brush = new SolidBrush(Blend(textColor, Color.White, 0.28f)))
            {
                g.DrawString(PopupTheme.Ellipsize(g, subtitle, _fonts.Hint, width), _fonts.Hint, brush,
                    subtitleRect, _formatCenter);
            }
        }

        private void DrawIconButton(Graphics g, Rectangle rect, int kind, Color color)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            Color fill = _hover == kind ? PopupTheme.ButtonHover : PopupTheme.ButtonBackground;
            PopupTheme.FillRoundRect(g, rect, S(8), fill);
            int icon = S(16);
            var box = new RectangleF(rect.X + (rect.Width - icon) / 2f, rect.Y + (rect.Height - icon) / 2f, icon,
                icon);
            PopupTheme.DrawSpeaker(g, box, color);
        }

        private static Color Lighten(Color color)
        {
            int r = Math.Min(255, color.R + 18);
            int g = Math.Min(255, color.G + 18);
            int b = Math.Min(255, color.B + 18);
            return Color.FromArgb(color.A, r, g, b);
        }

        // ------------------------------------------------------------------ input

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (!IsHandleCreated) return;
            RelayoutSafe();
            Invalidate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            if (e.KeyCode == Keys.Escape)
            {
                Hide();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (_vocabMode)
            {
                if (e.KeyCode == Keys.Enter && !e.Control && !e.Alt)
                {
                    RaiseAudioFor(_detailItem);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                return;
            }

            if (e.Control && e.KeyCode == Keys.Z)
            {
                if (_undo.Count > 0 && !_busy)
                {
                    RequestUndo();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                return;
            }

            if (e.KeyCode == Keys.P && !e.Control && !e.Alt)
            {
                RaiseAudioRequested();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (_queue.Count == 0 || _finished) return;

            if (!_answered)
            {
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
                {
                    RevealAnswer();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                return;
            }

            if (_busy) return;

            int quality = 0;
            if (e.KeyCode == Keys.D1 || e.KeyCode == Keys.NumPad1) quality = 1;
            else if (e.KeyCode == Keys.D2 || e.KeyCode == Keys.NumPad2) quality = 3;
            else if (e.KeyCode == Keys.D3 || e.KeyCode == Keys.NumPad3) quality = 5;

            if (quality != 0)
            {
                SubmitGrade(quality);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if ((e.KeyCode == Keys.Up || e.KeyCode == Keys.Down) && _defsContentHeight > _defsRect.Height)
            {
                ScrollDefinitions(e.KeyCode == Keys.Up ? -S(40) : S(40));
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            EnsureMeasure();
            Relayout(_measureGraphics);

            if (_tabReviewRect.Contains(e.Location))
            {
                ShowReviewTab();
                return;
            }
            if (_tabVocabRect.Contains(e.Location))
            {
                ShowVocabTab();
                return;
            }
            if (_autoAudioRect.Width > 0 && _autoAudioRect.Contains(e.Location))
            {
                ToggleAutoAudio();
                return;
            }
            if (_undoRect.Width > 0 && _undoRect.Contains(e.Location))
            {
                RequestUndo();
                return;
            }

            if (_vocabMode)
            {
                if (_playRect.Contains(e.Location)) RaiseAudioFor(_detailItem);
                else if (_deleteRect.Contains(e.Location)) RequestDelete(_detailItem);
                return;
            }

            if (_queue.Count == 0)
            {
                if (_emptyVocabRect.Contains(e.Location)) ShowVocabTab();
                else if (_closeRect.Contains(e.Location)) Hide();
                return;
            }
            if (_finished)
            {
                if (_closeRect.Contains(e.Location)) Hide();
                return;
            }

            if (_audioRect.Contains(e.Location))
            {
                RaiseAudioRequested();
                return;
            }

            if (!_answered)
            {
                if (_answerRect.Contains(e.Location)) RevealAnswer();
                return;
            }

            if (_busy) return;

            if (_grade1Rect.Contains(e.Location)) SubmitGrade(1);
            else if (_grade2Rect.Contains(e.Location)) SubmitGrade(3);
            else if (_grade3Rect.Contains(e.Location)) SubmitGrade(5);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hover = 0;
            if (_tabReviewRect.Contains(e.Location)) hover = 7;
            else if (_tabVocabRect.Contains(e.Location)) hover = 8;
            else if (_autoAudioRect.Width > 0 && _autoAudioRect.Contains(e.Location)) hover = 10;
            else if (_undoRect.Width > 0 && _undoRect.Contains(e.Location) && !_busy && _undo.Count > 0) hover = 9;

            if (hover == 0)
            {
                if (_vocabMode)
                {
                    if (_playRect.Contains(e.Location)) hover = 12;
                    else if (_deleteRect.Contains(e.Location) && !_busy) hover = 13;
                }
                else if (_queue.Count == 0)
                {
                    if (_emptyVocabRect.Contains(e.Location)) hover = 11;
                    else if (_closeRect.Contains(e.Location)) hover = 5;
                }
                else if (_finished)
                {
                    if (_closeRect.Contains(e.Location)) hover = 5;
                }
                else
                {
                    if (_audioRect.Contains(e.Location)) hover = 6;
                    else if (!_answered && _answerRect.Contains(e.Location)) hover = 1;
                    else if (_answered && !_busy && _grade1Rect.Contains(e.Location)) hover = 2;
                    else if (_answered && !_busy && _grade2Rect.Contains(e.Location)) hover = 3;
                    else if (_answered && !_busy && _grade3Rect.Contains(e.Location)) hover = 4;
                }
            }

            if (hover != _hover)
            {
                _hover = hover;
                Cursor = hover != 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover != 0)
            {
                _hover = 0;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (e.Delta == 0) return;

            if (_vocabMode)
            {
                if (_listFrameRect.Contains(e.Location))
                {
                    ScrollVocabList(e.Delta > 0 ? -3 : 3);
                    return;
                }

                if (_detailDefsRect.Height > 0 && _detailContentHeight > _detailDefsRect.Height &&
                    _detailDefsRect.Contains(e.Location))
                {
                    ScrollDetail(e.Delta > 0 ? -S(40) : S(40));
                }
                return;
            }

            if (!_answered || _defsContentHeight <= _defsRect.Height) return;
            ScrollDefinitions(e.Delta > 0 ? -S(40) : S(40));
        }

        private void ScrollDefinitions(int delta)
        {
            int max = Math.Max(0, _defsContentHeight - _defsRect.Height);
            int next = _defsScroll + delta;
            if (next < 0) next = 0;
            if (next > max) next = max;
            if (next == _defsScroll) return;
            _defsScroll = next;
            Invalidate();
        }

        private void ScrollDetail(int delta)
        {
            int max = Math.Max(0, _detailContentHeight - _detailDefsRect.Height);
            int next = _detailScroll + delta;
            if (next < 0) next = 0;
            if (next > max) next = max;
            if (next == _detailScroll) return;
            _detailScroll = next;
            Invalidate();
        }

        /// <summary>Wheel support for a list box that did not take focus itself.</summary>
        private void ScrollVocabList(int rows)
        {
            if (_list == null || !_list.IsHandleCreated || _list.Items.Count == 0) return;
            int frameHeight = Math.Max(0, _listFrameRect.Height - S(12));
            int visible = Math.Max(1, frameHeight / Math.Max(1, _list.ItemHeight));
            int maxTop = Math.Max(0, _list.Items.Count - visible);
            int next = _list.TopIndex + rows;
            if (next < 0) next = 0;
            if (next > maxTop) next = maxTop;
            if (next != _list.TopIndex) _list.TopIndex = next;
        }

        private void RevealAnswer()
        {
            if (_answered || _queue.Count == 0 || _finished) return;
            _answered = true;
            _error = "";
            RelayoutSafe();
            Invalidate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            EnsureCueBanner();
        }

        /// <summary>The cue banner only sticks once the search box handle exists.</summary>
        private void EnsureCueBanner()
        {
            if (_cueSet || _search == null || !_search.IsHandleCreated) return;
            _cueSet = true;
            try { SendMessage(_search.Handle, EM_SETCUEBANNER, IntPtr.Zero, "搜索单词、释义或例句"); }
            catch (Exception) { }
        }

        // ------------------------------------------------------------------ DPI

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == PopupNative.WM_DPICHANGED && IsHandleCreated)
            {
                HandleDpiChanged(m.WParam, m.LParam);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        /// <summary>
        /// Reads the new DPI from wParam and applies the suggested window rectangle from
        /// lParam, then rebuilds every pixel-scaled font and re-lays out the controls.
        /// </summary>
        private void HandleDpiChanged(IntPtr wParam, IntPtr lParam)
        {
            int dpi = (int)((long)wParam & 0xFFFF);
            if (dpi <= 0) dpi = PopupNative.GetDpiForWindowSafe(Handle);
            if (dpi <= 0) dpi = 96;

            var suggested = (PopupNative.RECT)Marshal.PtrToStructure(lParam, typeof(PopupNative.RECT));

            _dpi = dpi;
            _scale = Math.Max(0.5f, _dpi / 96f);
            EnsureFonts();
            ReleaseMeasure();
            _controlScale = -1f;

            int width = Math.Max(S(240), suggested.Right - suggested.Left);
            int height = Math.Max(S(200), suggested.Bottom - suggested.Top);
            try
            {
                PopupNative.SetWindowPos(Handle, IntPtr.Zero, suggested.Left, suggested.Top, width, height,
                    PopupNative.SWP_NOZORDER | PopupNative.SWP_NOACTIVATE);
            }
            catch (Exception) { }

            RelayoutSafe();
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_fonts != null)
                {
                    _fonts.Dispose();
                    _fonts = null;
                }
                ReleaseMeasure();
                if (_formatLeft != null) { _formatLeft.Dispose(); _formatLeft = null; }
                if (_formatCenter != null) { _formatCenter.Dispose(); _formatCenter = null; }
                if (_formatRight != null) { _formatRight.Dispose(); _formatRight = null; }
                if (_formatLeftMiddle != null) { _formatLeftMiddle.Dispose(); _formatLeftMiddle = null; }
                if (_formatEllipsis != null) { _formatEllipsis.Dispose(); _formatEllipsis = null; }
            }
            base.Dispose(disposing);
        }
    }
}