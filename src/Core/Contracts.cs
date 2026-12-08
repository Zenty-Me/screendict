using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenDict.Core
{
    public enum ErrorCode
    {
        None, Network, Timeout, Parse, NotFound, RateLimited,
        OcrEmpty, OcrUnavailable, AudioUnavailable, KeyPoisoned,
        // Appended last so the numeric values of the codes above stay stable.
        HttpRejected,
        AuthFailed,
        ConfigInvalid
    }

    public sealed class LookupResult<T>
    {
        public ErrorCode Error { get; set; }
        public T Value { get; set; }
        public string Source { get; set; } = "";
        public double NetMs { get; set; }
        public double DecodeMs { get; set; }
    }

    public sealed class TextPair
    {
        public string Text { get; set; } = "";
        public string Meaning { get; set; } = "";
    }

    public sealed class OcrTextRegion
    {
        public OcrTextRegion(string text, Rectangle bounds)
            : this(text, bounds, bounds.Height)
        {
        }

        public OcrTextRegion(string text, Rectangle bounds, int lineHeight)
        {
            Text = text ?? "";
            Bounds = bounds;
            LineHeight = lineHeight > 0 ? lineHeight : bounds.Height;
        }

        public string Text { get; }
        public Rectangle Bounds { get; } // physical pixels relative to the crop
        public int LineHeight { get; }   // representative single-line height in physical pixels
    }

    public sealed class OcrLayout
    {
        public OcrLayout(string text, OcrTextRegion[] lines)
        {
            Text = text ?? "";
            Lines = lines ?? new OcrTextRegion[0];
        }

        public string Text { get; }
        public OcrTextRegion[] Lines { get; }
    }

    public sealed class WordEntry
    {
        public string Word { get; set; } = "";
        public string UsPhone { get; set; } = "";
        public string UkPhone { get; set; } = "";
        public string[] Definitions { get; set; } = new string[0];
        public TextPair[] Forms { get; set; } = new TextPair[0];
        public TextPair[] Examples { get; set; } = new TextPair[0];
        public string[] Synonyms { get; set; } = new string[0];
        public TextPair[] Phrases { get; set; } = new TextPair[0];
    }

    public sealed class VocabItem
    {
        public string Word { get; set; } = "";
        public string Phone { get; set; } = "";
        public string[] Definitions { get; set; } = new string[0];
        public string Context { get; set; } = "";
        public DateTime AddedAt { get; set; }
        public double Ease { get; set; } = 2.5;
        public int Interval { get; set; }
        public DateTime Due { get; set; }
        public int Reps { get; set; }
        public int Lapses { get; set; }
        public bool HasBeenGraded { get; set; }
    }

    /// <summary>
    /// Deep copy of a vocabulary card, including its Definitions array, so callers can
    /// hold a preview or snapshot without aliasing the stored item.
    /// </summary>
    internal static class VocabClone
    {
        public static VocabItem Clone(VocabItem source)
        {
            if (source == null) return null;
            return new VocabItem
            {
                Word = source.Word,
                Phone = source.Phone,
                Definitions = (string[])(source.Definitions ?? new string[0]).Clone(),
                Context = source.Context,
                AddedAt = source.AddedAt,
                Ease = source.Ease,
                Interval = source.Interval,
                Due = source.Due,
                Reps = source.Reps,
                Lapses = source.Lapses,
                HasBeenGraded = source.HasBeenGraded
            };
        }
    }

    public sealed class DailyUsage
    {
        public DailyUsage(string day, int newUsed, int reviewUsed)
        {
            Day = day ?? "";
            NewUsed = newUsed;
            ReviewUsed = reviewUsed;
        }

        public string Day { get; private set; }
        public int NewUsed { get; private set; }
        public int ReviewUsed { get; private set; }
    }

    /// <summary>Card and daily counters captured before a grade, kept for undo.</summary>
    public sealed class GradeSnapshot
    {
        public GradeSnapshot(VocabItem item, DailyUsage usage)
        {
            Item = VocabClone.Clone(item);
            Usage = usage;
        }

        public VocabItem Item { get; private set; }
        public DailyUsage Usage { get; private set; }
    }

    /// <summary>Result of a persisted grade: the prior state, the new card and the counters after.</summary>
    public sealed class GradeReceipt
    {
        public GradeReceipt(GradeSnapshot before, VocabItem after, DailyUsage usage)
        {
            Before = before;
            After = VocabClone.Clone(after);
            Usage = usage;
        }

        public GradeSnapshot Before { get; private set; }
        public VocabItem After { get; private set; }
        public DailyUsage Usage { get; private set; }
    }

    public sealed class AppSettings
    {
        public int HotkeyModifiers { get; set; } = 1;
        public int HotkeyVk { get; set; } = 90;
        public int QuickHotkeyModifiers { get; set; } = 1;
        public int QuickHotkeyVk { get; set; } = 81;
        public bool ReviewAutoAudio { get; set; } = true;
        public int DailyNewLimit { get; set; } = 100;
        public int DailyReviewLimit { get; set; } = 100;
        public bool UsAudio { get; set; } = true;
        public string OutfoxSearchUserId { get; set; } = "";

        // Defaults to true when settings.json has no allowStaleCache key.
        public bool AllowStaleCache { get; set; } = true;

        // Startup-entry opt-in; false until the user turns it on.
        public bool RunAtStartup { get; set; }

        // Persisted top-left physical screen coordinates of the quick launcher after dragging.
        public int? QuickLauncherX { get; set; }
        public int? QuickLauncherY { get; set; }

        // Sentence/in-place translation source: "google" (default, Youdao fallback), "youdao", or "openai".
        public string TranslationProvider { get; set; } = "google";
        public string OpenAiBaseUrl { get; set; } = "";
        public string OpenAiApiKey { get; set; } = "";
        public string OpenAiModel { get; set; } = "";
        public int OpenAiTimeoutMs { get; set; } = 15000;
    }

    public sealed class TimingRecord
    {
        public DateTime Ts { get; set; }
        public string Kind { get; set; } = "";
        public string Text { get; set; } = "";
        public double Capture { get; set; }
        public double Ocr { get; set; }
        public double Net { get; set; }
        public double Decode { get; set; }
        public double Render { get; set; }
        public double Total { get; set; }
        public int Chars { get; set; }
        public bool Ok { get; set; }
        public string Source { get; set; } = "";
        public ErrorCode Error { get; set; }
    }

    public interface ILookupProvider
    {
        Task<LookupResult<WordEntry>> LookupAsync(string word, CancellationToken ct);
    }

    public interface ISentenceProvider
    {
        Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct);
    }

    public interface IAudioProvider
    {
        Task<LookupResult<string>> FetchAsync(string word, bool us, CancellationToken ct);
    }

    public interface IOcrService
    {
        string CurrentLanguage { get; }
        string[] AvailableLanguages { get; }
        Task<LookupResult<string>> RecognizeAsync(Bitmap bitmap, CancellationToken ct);
    }

    public interface ILayoutOcrService : IOcrService
    {
        Task<LookupResult<OcrLayout>> RecognizeLayoutAsync(Bitmap bitmap, CancellationToken ct);
    }

    public interface ICaptureSentenceProvider : ISentenceProvider
    {
        // TextPair.Text = paragraph src, TextPair.Meaning = paragraph tgt, outer slots preserved.
        Task<LookupResult<TextPair[]>> TranslateToChineseParagraphsAsync(string text, CancellationToken ct);
    }

    /// <summary>
    /// Optional metadata implemented by sentence providers to isolate cache entries per engine
    /// and override the default coordinator flight timeout when needed (e.g. LLM providers).
    /// </summary>
    public interface IProviderProfile
    {
        string CacheId { get; }
        int TotalBudgetMs { get; }
    }

    public interface IStore
    {
        void Load();
        void Save();
        void Upsert(VocabItem item);
        VocabItem[] Due(DateTime now, int limit);
        void Grade(string word, int q, DateTime now);
        VocabItem[] All();
        GradeReceipt GradeAndSave(string word, int q, DateTime now, bool countQuota);
        bool Delete(string word);
        bool DeleteAndSave(string word);
        void RestoreSnapshot(GradeSnapshot snapshot);
    }

    /// <summary>
    /// Ambient whole-flight deadline shared with providers, so a retry inside a provider
    /// cannot outlive the coordinator's total budget. Stored as a Stopwatch timestamp;
    /// 0 means unset. Only the innermost scope is restored on dispose, and nested scopes
    /// keep the earlier deadline.
    /// </summary>
    public static class LookupBudget
    {
        private static readonly AsyncLocal<long> _deadline = new AsyncLocal<long>();

        public static IDisposable Enter(long deadlineTimestamp)
        {
            var previous = _deadline.Value;
            if (previous == 0 || deadlineTimestamp < previous) _deadline.Value = deadlineTimestamp;
            return new Scope(previous);
        }

        public static int ClampRemainingMs(int localRemainingMs)
        {
            var deadline = _deadline.Value;
            if (deadline == 0) return localRemainingMs;

            var remainingTicks = deadline - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0) return 0;

            var ambientRemainingMs = (int)Math.Floor(remainingTicks * 1000.0 / Stopwatch.Frequency);
            return Math.Min(localRemainingMs, ambientRemainingMs);
        }

        private sealed class Scope : IDisposable
        {
            private readonly long _previous;
            private bool _disposed;

            public Scope(long previous)
            {
                _previous = previous;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _deadline.Value = _previous;
            }
        }
    }
}