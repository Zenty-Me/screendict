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
        HttpRejected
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

    public sealed class AppSettings
    {
        public int HotkeyModifiers { get; set; } = 3;
        public int HotkeyVk { get; set; } = 68;
        public int DailyNewLimit { get; set; } = 100;
        public int DailyReviewLimit { get; set; } = 100;
        public bool UsAudio { get; set; } = true;
        public string OutfoxSearchUserId { get; set; } = "";

        // Defaults to true when settings.json has no allowStaleCache key.
        public bool AllowStaleCache { get; set; } = true;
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

    public interface IStore
    {
        void Load();
        void Save();
        void Upsert(VocabItem item);
        VocabItem[] Due(DateTime now, int limit);
        void Grade(string word, int q, DateTime now);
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