using System;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;

namespace ScreenDict.Net
{
    /// <summary>
    /// Tries the primary sentence provider first and falls back to the secondary provider
    /// on transient/rate-limit/rejection failures while budget remains.
    /// </summary>
    public sealed class FallbackSentenceProvider : ICaptureSentenceProvider, IProviderProfile
    {
        private readonly ICaptureSentenceProvider _primary;
        private readonly ICaptureSentenceProvider _fallback;
        private readonly string _cacheId;
        private readonly int _totalBudgetMs;

        public FallbackSentenceProvider(ICaptureSentenceProvider primary,
            ICaptureSentenceProvider fallback,
            string cacheId = "google",
            int totalBudgetMs = 4000)
        {
            if (primary == null) throw new ArgumentNullException("primary");
            if (fallback == null) throw new ArgumentNullException("fallback");
            _primary = primary;
            _fallback = fallback;
            _cacheId = cacheId ?? "";
            _totalBudgetMs = totalBudgetMs > 0 ? totalBudgetMs : 4000;
        }

        public string CacheId { get { return _cacheId; } }
        public int TotalBudgetMs { get { return _totalBudgetMs; } }

        public async Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
        {
            LookupResult<string> first = await _primary.TranslateAsync(text, ct).ConfigureAwait(false);
            if (first.Error == ErrorCode.None || !ShouldFallback(first.Error))
                return first;
            if (LookupBudget.ClampRemainingMs(int.MaxValue) <= 400)
                return first;

            LookupResult<string> second = await _fallback.TranslateAsync(text, ct).ConfigureAwait(false);
            second.NetMs += first.NetMs;
            second.DecodeMs += first.DecodeMs;
            return second;
        }

        public async Task<LookupResult<TextPair[]>> TranslateToChineseParagraphsAsync(string text, CancellationToken ct)
        {
            LookupResult<TextPair[]> first = await _primary.TranslateToChineseParagraphsAsync(text, ct).ConfigureAwait(false);
            if (first.Error == ErrorCode.None || !ShouldFallback(first.Error))
                return first;
            if (LookupBudget.ClampRemainingMs(int.MaxValue) <= 400)
                return first;

            LookupResult<TextPair[]> second = await _fallback.TranslateToChineseParagraphsAsync(text, ct).ConfigureAwait(false);
            second.NetMs += first.NetMs;
            second.DecodeMs += first.DecodeMs;
            return second;
        }

        private static bool ShouldFallback(ErrorCode error)
        {
            switch (error)
            {
                case ErrorCode.Network:
                case ErrorCode.Timeout:
                case ErrorCode.RateLimited:
                case ErrorCode.HttpRejected:
                case ErrorCode.Parse:
                    return true;
                default:
                    return false;
            }
        }
    }
}
