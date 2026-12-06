using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ScreenDict.Core;

namespace ScreenDict.UI.Popup
{
    /// <summary>Grade payload for a submitted review.</summary>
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
        /// False for a re-queued retry of a word already answered in this session, so the daily
        /// counters are charged once per word instead of once per grade.
        /// </summary>
        public bool CountQuota { get; private set; }
    }

    /// <summary>
    /// Review window: owns the SRS session, the undo stack and the receipt bookkeeping, and hands
    /// every visual to a WPF sheet mounted through a single ElementHost child.
    /// </summary>
    public sealed class ReviewForm : Form
    {
        private sealed class SessionCard
        {
            public VocabItem Item;
            public bool Requeued;
        }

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
        private readonly Queue<bool> _pendingAudio = new Queue<bool>();
        private readonly List<VocabItem> _vocabView = new List<VocabItem>();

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
        private int _staleGrades;
        private int _staleUndos;
        private int _staleAudioReceipts;
        private string _staleDeleteWord = "";

        private string _error = "";
        private string _audioStatus = "";
        private string _searchText = "";
        private int _dailyNewUsed;
        private int _dailyNewLimit;
        private int _dailyReviewUsed;
        private int _dailyReviewLimit;
        private int _countAgain;
        private int _countFuzzy;
        private int _countKnown;

        private float _scale = 1f;

        private VocabItem _detailItem;
        private VocabItem _previewItem;
        private int _previewIndex = -1;
        private string _previewFuzzy = "";
        private string _previewKnown = "";
        private VocabItem _autoAudioItem;
        private int _autoAudioIndex = -1;

        private IReviewSurface _surface;
        private Control _wpfHost;

        public ReviewForm()
        {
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
        }

        public event EventHandler<ReviewGradeEventArgs> GradeSubmitted;

        public event EventHandler<string> AudioRequested;

        public event Action<GradeSnapshot> UndoRequested;

        public event Action<string> DeleteRequested;

        public event Action<bool> AutoAudioChanged;

        // ------------------------------------------------------------------ session

        public void ShowSession(VocabItem[] dueItems, VocabItem[] all, DailyUsage usage,
            int newLimit, int reviewLimit, bool autoAudio,
            Func<VocabItem, int, DateTime, VocabItem> preview)
        {
            _queue.Clear();
            if (dueItems != null)
            {
                for (int i = 0; i < dueItems.Length; i++)
                {
                    if (dueItems[i] == null) continue;
                    _queue.Add(new SessionCard { Item = dueItems[i], Requeued = false });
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
            _searchText = "";
            _autoAudioItem = null;
            _autoAudioIndex = -1;
            InvalidatePreview();

            if (!IsHandleCreated) CreateHandle();
            EnsureSurface();
            ApplyDpiMetrics();
            ApplySizing();
            if (!Visible) Show();
            Activate();
            RenderState();
            TryAutoAudio();
        }

        public void ShowSession(VocabItem[] dueItems, int dailyNewUsed, int dailyNewLimit,
            int dailyReviewUsed, int dailyReviewLimit)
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
                !SameWord(receipt.After.Word, _inflight.Word))
            {
                return;
            }

            _busy = false;
            if (receipt == null || !string.IsNullOrEmpty(error))
            {
                _inflight = null;
                _error = string.IsNullOrEmpty(error) ? "保存失败，请重试" : error;
                RenderState();
                return;
            }

            ApplyGradeSuccess(receipt);
        }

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
                RenderState();
                return;
            }

            int quality = _inflight.Quality;
            string word = _inflight.Word ?? "";
            _error = "";
            _audioStatus = "";
            BumpCount(quality);
            _gradedWords.Add(word);
            _index = _inflight.Index + 1;
            _answered = false;
            _inflight = null;
            _finished = _index >= _queue.Count;
            InvalidatePreview();
            RenderState();
            TryAutoAudio();
        }

        public void OnUndoPersisted(bool success, string error = "")
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<bool, string>(OnUndoPersisted), success, error);
                return;
            }

            if (_staleUndos > 0)
            {
                _staleUndos--;
                return;
            }

            if (!_busy || _pendingUndo == null) return;
            _busy = false;

            if (!success)
            {
                _pendingUndo = null;
                _error = string.IsNullOrEmpty(error) ? "撤销失败，请重试" : error;
                RenderState();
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
            InvalidatePreview();
            RenderState();
        }

        public void OnDeletePersisted(string word, bool success, string error = "")
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string, bool, string>(OnDeletePersisted), word, success, error);
                return;
            }

            // A delete receipt for an older session must not touch the current one.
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

            if (!success)
            {
                _error = string.IsNullOrEmpty(error) ? "删除失败，请重试" : error;
                RenderState();
                return;
            }

            RemoveAll(target);
            RemoveFromQueue(target);
            _undo.Clear();
            _gradedWords.Remove(target);
            _detailItem = null;
            _error = "";
            InvalidatePreview();
            RebuildVocabList();
            RenderState();
        }

        public void OnAudioSettingPersisted(bool ok, string error = "")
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

            RenderState();
        }

        public void SetAudioStatus(string message)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(SetAudioStatus), message);
                return;
            }

            _audioStatus = message ?? "";
            RenderState();
        }

        // ------------------------------------------------------------------ state helpers

        private static bool SameWord(string left, string right)
        {
            return string.Equals(left ?? "", right ?? "", StringComparison.OrdinalIgnoreCase);
        }

        private static VocabItem[] CloneAll(VocabItem[] source)
        {
            if (source == null) return new VocabItem[0];
            var list = new List<VocabItem>(source.Length);
            for (int i = 0; i < source.Length; i++)
            {
                if (source[i] != null) list.Add(source[i]);
            }
            return list.ToArray();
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

            // A word marked "forgotten" comes back a couple of slots later in the same session.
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
            RenderState();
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
                if (_all[i] != null && SameWord(_all[i].Word, item.Word))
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
                if (_all[i] == null || !SameWord(_all[i].Word, word)) kept.Add(_all[i]);
            }
            _all = kept.ToArray();
        }

        private void RemoveFromQueue(string word)
        {
            if (string.IsNullOrEmpty(word)) return;
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                if (!SameWord(_queue[i].Item.Word, word)) continue;
                if (i < _index) _index--;
                else if (i == _index) _answered = false;
                _queue.RemoveAt(i);
            }

            if (_index < 0) _index = 0;
            if (_index > _queue.Count) _index = _queue.Count;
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
            if (item == null)
            {
                InvalidatePreview();
                return;
            }

            if (ReferenceEquals(item, _previewItem) && _previewIndex == _index) return;
            _previewItem = item;
            _previewIndex = _index;
            _previewFuzzy = "";
            _previewKnown = "";

            Func<VocabItem, int, DateTime, VocabItem> preview = _preview;
            if (preview == null) return;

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
            double months = Math.Round(days / 30.0);
            if (months < 12) return Math.Max(1, (int)months) + "个月后";
            return Math.Max(1, (int)Math.Round(days / 365.0)) + "年后";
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

        // ------------------------------------------------------------------ commands

        private bool ExecuteCommand(ReviewCommand command, string arg)
        {
            switch (command)
            {
                case ReviewCommand.Close:
                    Hide();
                    return true;
                case ReviewCommand.ShowReview:
                    ShowReviewTab();
                    return true;
                case ReviewCommand.ShowVocab:
                    ShowVocabTab();
                    return true;
                case ReviewCommand.Reveal:
                    if (_vocabMode) return PlayAudio();
                    if (_answered || _queue.Count == 0 || _finished) return false;
                    RevealAnswer();
                    return true;
                case ReviewCommand.PlayAudio:
                    return PlayAudio();
                case ReviewCommand.GradeAgain:
                    return Grade(1);
                case ReviewCommand.GradeFuzzy:
                    return Grade(3);
                case ReviewCommand.GradeKnown:
                    return Grade(5);
                case ReviewCommand.Undo:
                    if (_undo.Count == 0 || _busy) return false;
                    RequestUndo();
                    return true;
                case ReviewCommand.ToggleAutoAudio:
                    if (_busy) return false;
                    ToggleAutoAudio();
                    return true;
                case ReviewCommand.SearchChanged:
                    _searchText = arg ?? "";
                    RebuildVocabList();
                    RenderState();
                    return true;
                case ReviewCommand.SelectWord:
                    SelectWord(arg);
                    return true;
                case ReviewCommand.Delete:
                    if (!_vocabMode || _detailItem == null || _busy) return false;
                    RequestDelete(_detailItem);
                    return true;
                default:
                    return false;
            }
        }

        private bool Grade(int quality)
        {
            if (_vocabMode || !_answered || _busy || _finished || _queue.Count == 0) return false;
            SubmitGrade(quality);
            return true;
        }

        private bool PlayAudio()
        {
            if (_vocabMode)
            {
                if (_detailItem == null || string.IsNullOrEmpty(_detailItem.Word)) return false;
                RaiseAudioFor(_detailItem);
                return true;
            }

            SessionCard card = CurrentCard();
            if (card == null || card.Item == null || string.IsNullOrEmpty(card.Item.Word)) return false;
            RaiseAudioFor(card.Item);
            return true;
        }

        private void SelectWord(string word)
        {
            for (int i = 0; i < _vocabView.Count; i++)
            {
                if (SameWord(_vocabView[i].Word, word))
                {
                    _detailItem = _vocabView[i];
                    break;
                }
            }
            RenderState();
        }

        private void ShowReviewTab()
        {
            if (!_vocabMode) return;
            _vocabMode = false;
            _error = "";
            RenderState();
            TryAutoAudio();
        }

        private void ShowVocabTab()
        {
            _error = "";
            _vocabMode = true;
            RebuildVocabList();
            RenderState();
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
                RenderState();
                return;
            }

            _busy = true;
            _pendingUndo = entry;
            _error = "";
            RenderState();
            handler(entry.Receipt.Before);
        }

        private void ToggleAutoAudio()
        {
            bool next = !_autoAudio;
            _autoAudio = next;
            _pendingAudio.Enqueue(next);
            _error = "";
            RenderState();

            Action<bool> handler = AutoAudioChanged;
            if (handler != null) handler(next);
        }

        private void SubmitGrade(int quality)
        {
            if (!_answered || _busy || _finished || _queue.Count == 0) return;
            if (quality != 1 && quality != 3 && quality != 5) return;

            SessionCard card = CurrentCard();
            if (card == null || card.Item == null) return;

            string word = card.Item.Word ?? "";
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
            RenderState();

            EventHandler<ReviewGradeEventArgs> handler = GradeSubmitted;
            if (handler == null)
            {
                _busy = false;
                _inflight = null;
                _error = "评分功能尚未接入";
                RenderState();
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
                RenderState();
                return;
            }

            _busy = true;
            _pendingDeleteWord = word;
            _error = "";
            RenderState();
            handler(word);
        }

        private void RaiseAudioFor(VocabItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.Word)) return;
            EventHandler<string> handler = AudioRequested;
            if (handler != null) handler(this, item.Word);
        }

        private static bool Matches(VocabItem item, string query)
        {
            if (item == null) return false;
            if (!string.IsNullOrEmpty(item.Word) &&
                item.Word.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            if (!string.IsNullOrEmpty(item.Context) &&
                item.Context.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            if (item.Definitions != null)
            {
                for (int i = 0; i < item.Definitions.Length; i++)
                {
                    string definition = item.Definitions[i];
                    if (!string.IsNullOrEmpty(definition) &&
                        definition.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private void RebuildVocabList()
        {
            string selectedWord = _detailItem == null ? "" : _detailItem.Word;
            string query = (_searchText ?? "").Trim();

            _vocabView.Clear();
            for (int i = 0; i < _all.Length; i++)
            {
                VocabItem item = _all[i];
                if (item == null || string.IsNullOrEmpty(item.Word)) continue;
                if (query.Length > 0 && !Matches(item, query)) continue;
                _vocabView.Add(item);
            }

            int target = -1;
            if (selectedWord.Length > 0)
            {
                for (int i = 0; i < _vocabView.Count; i++)
                {
                    if (SameWord(_vocabView[i].Word, selectedWord))
                    {
                        target = i;
                        break;
                    }
                }
            }
            if (target < 0 && _vocabView.Count > 0) target = 0;
            _detailItem = target >= 0 ? _vocabView[target] : null;
        }

        private void RevealAnswer()
        {
            if (_answered || _queue.Count == 0 || _finished) return;
            _answered = true;
            _error = "";
            RenderState();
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

        // ------------------------------------------------------------------ projection

        private ReviewState BuildState()
        {
            var state = new ReviewState();
            state.VocabMode = _vocabMode;
            state.Error = _error;
            state.AudioStatus = _audioStatus;
            state.Hint = HintText();
            state.SessionText = SessionText();
            state.NewUsed = _dailyNewUsed;
            state.NewLimit = _dailyNewLimit;
            state.ReviewUsed = _dailyReviewUsed;
            state.ReviewLimit = _dailyReviewLimit;
            state.UndoEnabled = _undo.Count > 0 && !_busy;
            state.AutoAudio = _autoAudio;
            state.Busy = _busy;
            state.QueueCount = _queue.Count;
            state.Finished = _finished;
            state.CountAgain = _countAgain;
            state.CountFuzzy = _countFuzzy;
            state.CountKnown = _countKnown;
            state.VocabCount = _all.Length;

            if (_vocabMode)
            {
                state.SearchText = _searchText;
                state.Words = VocabWords();
                state.SelectedWord = _detailItem == null ? "" : _detailItem.Word;
                state.Detail = BuildCardState(_detailItem, false);
                if (state.Detail != null) state.Detail.Meta = BuildMeta(_detailItem);
                return state;
            }

            SessionCard card = CurrentCard();
            if (card == null || _finished) return state;

            RefreshPreviewCache();
            ReviewCardState view = BuildCardState(card.Item, card.Requeued);
            if (view == null) return state;
            view.Answered = _answered;
            view.Fuzzy = _previewFuzzy;
            view.Known = _previewKnown;
            state.Card = view;
            return state;
        }

        private string[] VocabWords()
        {
            var words = new string[_vocabView.Count];
            for (int i = 0; i < _vocabView.Count; i++)
            {
                words[i] = _vocabView[i].Word ?? "";
            }
            return words;
        }

        private static ReviewCardState BuildCardState(VocabItem item, bool requeued)
        {
            if (item == null) return null;
            var card = new ReviewCardState();
            card.Word = item.Word ?? "";
            string phone = item.Phone ?? "";
            card.Phone = phone.Length == 0 ? "" : "/" + phone.Trim('/') + "/";
            card.Context = item.Context ?? "";
            card.Definitions = item.Definitions;
            card.Requeued = requeued;
            return card;
        }

        private string SessionText()
        {
            if (_vocabMode) return "词库 " + _all.Length + " 词";
            if (_queue.Count == 0) return "0 / 0";
            if (_finished) return "已完成 " + _queue.Count + " 张";
            return "第 " + (_index + 1) + " / " + _queue.Count + " 张";
        }

        private string HintText()
        {
            if (_busy) return "正在保存...";
            if (_vocabMode) return "输入关键词筛选 · Enter 发音 · Esc 关闭";
            if (_queue.Count == 0 || _finished)
            {
                return _undo.Count > 0 ? "Ctrl+Z 撤销上一张 · Esc 关闭" : "Esc 关闭";
            }
            if (!_answered) return "Space / Enter 显示答案 · P 发音 · Esc 关闭";
            return "1 忘记 · 2 模糊 · 3 认识 · P 发音 · Ctrl+Z 撤销 · Esc 关闭";
        }

        private void RenderState()
        {
            IReviewSurface surface = _surface;
            if (surface != null) surface.Render(BuildState());
        }

        // ------------------------------------------------------------------ host plumbing

        /// <summary>
        /// Creates the WPF sheet on first use. Kept out of line so the form's own JIT never has to
        /// resolve the presentation assemblies before the window is actually needed.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnsureSurface()
        {
            if (_surface != null) return;
            _surface = ReviewSurface.Create();
            _surface.Dispatch = ExecuteCommand;
            _wpfHost = _surface.Host;
            _wpfHost.Dock = DockStyle.Fill;
            Controls.Add(_wpfHost);
        }

        private void ApplyDpiMetrics()
        {
            int dpi = PopupNative.GetDpiForWindowSafe(Handle);
            if (dpi <= 0) dpi = 96;
            _scale = Math.Max(0.5f, dpi / 96f);
        }

        private int S(int logical)
        {
            return (int)Math.Round(logical * _scale);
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

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            ReviewCommand command = MapKey(keyData);
            if (command != ReviewCommand.None && ExecuteCommand(command, "")) return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>
        /// The WinForms fallback for the same command table the WPF sheet handles; both paths end
        /// in <see cref="ExecuteCommand"/> so a key behaves identically wherever focus sits.
        /// </summary>
        private static ReviewCommand MapKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            if ((keyData & Keys.Alt) == Keys.Alt) return ReviewCommand.None;
            if ((keyData & Keys.Control) == Keys.Control)
            {
                return key == Keys.Z ? ReviewCommand.Undo : ReviewCommand.None;
            }

            switch (key)
            {
                case Keys.Escape:
                    return ReviewCommand.Close;
                case Keys.Space:
                case Keys.Enter:
                    return ReviewCommand.Reveal;
                case Keys.D1:
                case Keys.NumPad1:
                    return ReviewCommand.GradeAgain;
                case Keys.D2:
                case Keys.NumPad2:
                    return ReviewCommand.GradeFuzzy;
                case Keys.D3:
                case Keys.NumPad3:
                    return ReviewCommand.GradeKnown;
                case Keys.P:
                    return ReviewCommand.PlayAudio;
                default:
                    return ReviewCommand.None;
            }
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
            EnsureSurface();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == PopupNative.WM_DPICHANGED)
            {
                HandleDpiChanged(m.WParam, m.LParam);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        private void HandleDpiChanged(IntPtr wParam, IntPtr lParam)
        {
            int dpi = wParam.ToInt32() & 0xFFFF;
            if (dpi <= 0) dpi = PopupNative.GetDpiForWindowSafe(Handle);
            if (dpi <= 0) return;

            PopupNative.RECT suggested =
                (PopupNative.RECT)Marshal.PtrToStructure(lParam, typeof(PopupNative.RECT));
            _scale = Math.Max(0.5f, dpi / 96f);

            int width = Math.Max(S(240), suggested.Right - suggested.Left);
            int height = Math.Max(S(200), suggested.Bottom - suggested.Top);
            try
            {
                PopupNative.SetWindowPos(Handle, IntPtr.Zero, suggested.Left, suggested.Top, width, height,
                    PopupNative.SWP_NOZORDER | PopupNative.SWP_NOACTIVATE);
            }
            catch (Exception)
            {
            }

            RenderState();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _surface != null)
            {
                _surface.Dispose();
                _surface = null;
                _wpfHost = null;
            }
            base.Dispose(disposing);
        }
    }
}