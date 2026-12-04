using ScreenDict.Core;

namespace ScreenDict.Net
{
    /// <summary>
    /// Bounded fast-retry gate shared by the word and sentence providers: at most one
    /// extra attempt after a short cancellable backoff, and only while the single shared
    /// total budget still leaves room for a meaningful second attempt.
    /// </summary>
    public static class RetryPolicy
    {
        public const int MaxRetries = 1;
        public const int BackoffMs = 250;
        public const int MinRemainingBudgetMs = 1800;

        /// <summary>
        /// Transient upstream faults only. Timeout means the budget is already spent,
        /// and NotFound/Parse/KeyPoisoned will not change by calling again.
        /// </summary>
        public static bool IsRetryable(ErrorCode error)
        {
            return error == ErrorCode.Network
                   || error == ErrorCode.RateLimited
                   || error == ErrorCode.ServerError;
        }

        public static bool CanRetry(ErrorCode error, int attempt, int remainingBudgetMs)
        {
            return attempt < MaxRetries && IsRetryable(error) && remainingBudgetMs > MinRemainingBudgetMs;
        }

        public static ErrorCode ClassifyHttpStatus(int statusCode)
        {
            if (statusCode == 429) return ErrorCode.RateLimited;
            if (statusCode >= 500 && statusCode <= 599) return ErrorCode.ServerError;
            return ErrorCode.Network;
        }
    }
}