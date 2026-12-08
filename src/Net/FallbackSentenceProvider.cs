using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;

namespace ScreenDict.Net
{
    /// <summary>
    /// Tries the primary sentence provider within a bounded budget and falls back to the secondary
    /// provider on transient/rate-limit/rejection failures, with a lightweight cooldown circuit breaker.
    /// </summary>
    public sealed class FallbackSentenceProvider : ICaptureSentenceProvider, IProviderProfile
    {
        public const int DefaultTotalBudgetMs = 5000;
        public const int DefaultPrimaryTimeoutMs = 2500;
        public const int DefaultCooldownThreshold = 2;
        public const int DefaultCooldownMs = 60000;

        private readonly ICaptureSentenceProvider _primary;
        private readonly ICaptureSentenceProvider _fallback;
        private readonly string _cacheId;
        private readonly int _totalBudgetMs;
        private readonly int _primaryTimeoutMs;
        private readonly int _cooldownThreshold;
        private readonly int _cooldownMs;
        private readonly object _gate = new object();
        private int _consecutiveFailures;
        private long _cooldownUntilMs;

        public FallbackSentenceProvider(ICaptureSentenceProvider primary,
            ICaptureSentenceProvider fallback,
            string cacheId = "google",
            int totalBudgetMs = DefaultTotalBudgetMs,
            int primaryTimeoutMs = DefaultPrimaryTimeoutMs,
            int cooldownThreshold = DefaultCooldownThreshold,
            int cooldownMs = DefaultCooldownMs)
        {
            if (primary == null) throw new ArgumentNullException("primary");
            if (fallback == null) throw new ArgumentNullException("fallback");
            _primary = primary;
            _fallback = fallback;
            _cacheId = cacheId ?? "";
            _totalBudgetMs = totalBudgetMs > 0 ? totalBudgetMs : DefaultTotalBudgetMs;
            _primaryTimeoutMs = primaryTimeoutMs > 0 ? Math.Min(primaryTimeoutMs, _totalBudgetMs) : Math.Min(DefaultPrimaryTimeoutMs, _totalBudgetMs);
            _cooldownThreshold = cooldownThreshold > 0 ? cooldownThreshold : DefaultCooldownThreshold;
            _cooldownMs = cooldownMs >= 0 ? cooldownMs : DefaultCooldownMs;
        }

        public string CacheId { get { return _cacheId; } }
        public int TotalBudgetMs { get { return _totalBudgetMs; } }

        public Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
        {
            return ExecuteWithFallbackAsync(
                token => _primary.TranslateAsync(text, token),
                token => _fallback.TranslateAsync(text, token),
                ct);
        }

        public Task<LookupResult<TextPair[]>> TranslateToChineseParagraphsAsync(string text, CancellationToken ct)
        {
            return ExecuteWithFallbackAsync(
                token => _primary.TranslateToChineseParagraphsAsync(text, token),
                token => _fallback.TranslateToChineseParagraphsAsync(text, token),
                ct);
        }

        private async Task<LookupResult<T>> ExecuteWithFallbackAsync<T>(
            Func<CancellationToken, Task<LookupResult<T>>> runPrimary,
            Func<CancellationToken, Task<LookupResult<T>>> runFallback,
            CancellationToken ct)
        {
            if (IsInCooldown())
                return await runFallback(ct).ConfigureAwait(false);

            int remaining = LookupBudget.ClampRemainingMs(_totalBudgetMs);
            if (remaining <= 0)
                return new LookupResult<T> { Error = ErrorCode.Timeout };

            int primaryBudgetMs = Math.Min(_primaryTimeoutMs, remaining);
            LookupResult<T> first = await RunPrimaryBoundedAsync(runPrimary, primaryBudgetMs, ct).ConfigureAwait(false);
            RecordPrimaryOutcome(first.Error);

            if (first.Error == ErrorCode.None || !ShouldFallback(first.Error))
                return first;
            if (LookupBudget.ClampRemainingMs(int.MaxValue) <= 400)
                return first;

            LookupResult<T> second = await runFallback(ct).ConfigureAwait(false);
            second.NetMs += first.NetMs;
            second.DecodeMs += first.DecodeMs;
            return second;
        }

        private static async Task<LookupResult<T>> RunPrimaryBoundedAsync<T>(
            Func<CancellationToken, Task<LookupResult<T>>> runPrimary,
            int budgetMs,
            CancellationToken ct)
        {
            var watch = Stopwatch.StartNew();
            long deadline = Stopwatch.GetTimestamp() + (long)(budgetMs * (Stopwatch.Frequency / 1000.0));
            using (var primaryCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                primaryCts.CancelAfter(budgetMs);
                try
                {
                    using (LookupBudget.Enter(deadline))
                    {
                        LookupResult<T> result = await runPrimary(primaryCts.Token).ConfigureAwait(false);
                        return result ?? new LookupResult<T> { Error = ErrorCode.Parse, NetMs = watch.Elapsed.TotalMilliseconds };
                    }
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) throw;
                    return new LookupResult<T>
                    {
                        Error = ErrorCode.Timeout,
                        NetMs = watch.Elapsed.TotalMilliseconds
                    };
                }
            }
        }

        private bool IsInCooldown()
        {
            lock (_gate)
            {
                return _cooldownUntilMs > 0 && MonoClock.NowMs < _cooldownUntilMs;
            }
        }

        private void RecordPrimaryOutcome(ErrorCode error)
        {
            lock (_gate)
            {
                if (error == ErrorCode.None)
                {
                    _consecutiveFailures = 0;
                    _cooldownUntilMs = 0;
                    return;
                }
                if (!IsCooldownFailure(error)) return;

                if (_cooldownUntilMs > 0 && MonoClock.NowMs >= _cooldownUntilMs)
                {
                    // Single probe after cooldown failed: stay in cooldown.
                    _cooldownUntilMs = MonoClock.NowMs + _cooldownMs;
                    return;
                }
                _consecutiveFailures++;
                if (_cooldownMs > 0 && _consecutiveFailures >= _cooldownThreshold)
                    _cooldownUntilMs = MonoClock.NowMs + _cooldownMs;
            }
        }

        private static bool IsCooldownFailure(ErrorCode error)
        {
            return error == ErrorCode.Timeout || error == ErrorCode.Network || error == ErrorCode.RateLimited;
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
