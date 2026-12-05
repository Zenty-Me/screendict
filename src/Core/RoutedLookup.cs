using System;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenDict.Core
{
    /// <summary>One routed lookup outcome: either a dictionary card or a sentence translation.</summary>
    internal sealed class RoutedCardResult
    {
        public LookupIntent Intent { get; set; }
        public WordEntry Word { get; set; }
        public string Translation { get; set; }
        public bool WordFallback { get; set; }
        public ErrorCode Error { get; set; }
        public string Source { get; set; }
        public double NetMs { get; set; }
        public double DecodeMs { get; set; }
    }

    /// <summary>
    /// Runs one lookup stage: a dictionary word that silently falls back to a sentence
    /// translation when the word is not found, or a sentence translation on its own.
    /// </summary>
    internal static class RoutedLookup
    {
        internal static async Task<RoutedCardResult> RunAsync(
            LookupCoordinator coordinator,
            string text,
            LookupIntent intent,
            bool wordFallback,
            CancellationToken ct,
            bool useCache,
            Func<bool> isCurrent)
        {
            if (coordinator == null) throw new ArgumentNullException("coordinator");
            CheckAlive(ct, isCurrent);

            if (intent == LookupIntent.Empty) return new RoutedCardResult { Intent = LookupIntent.Empty, Source = "" };

            if (intent == LookupIntent.Word) return await RunWordAsync(coordinator, text, ct, useCache, isCurrent);
            return await RunSentenceAsync(coordinator, text, wordFallback, ct, useCache, isCurrent);
        }

        private static async Task<RoutedCardResult> RunWordAsync(
            LookupCoordinator coordinator,
            string text,
            CancellationToken ct,
            bool useCache,
            Func<bool> isCurrent)
        {
            // Started before the first await so the caller is subscribed to the first leg at once.
            var wordRes = await coordinator.LookupWordAsync(text, ct, useCache);
            CheckAlive(ct, isCurrent);

            if (wordRes.Error == ErrorCode.None && wordRes.Value != null)
            {
                return new RoutedCardResult
                {
                    Intent = LookupIntent.Word,
                    Word = wordRes.Value,
                    WordFallback = false,
                    Error = ErrorCode.None,
                    Source = wordRes.Source,
                    NetMs = wordRes.NetMs,
                    DecodeMs = wordRes.DecodeMs
                };
            }

            // Only a missing word falls back; every transport, parse or key failure stays a failure.
            if (wordRes.Error == ErrorCode.NotFound)
                return await RunWordFallbackAsync(coordinator, text, wordRes, ct, useCache, isCurrent);

            return new RoutedCardResult
            {
                Intent = LookupIntent.Word,
                Word = null,
                Translation = null,
                WordFallback = false,
                Error = wordRes.Error == ErrorCode.None ? ErrorCode.Parse : wordRes.Error,
                Source = wordRes.Source,
                NetMs = wordRes.NetMs,
                DecodeMs = wordRes.DecodeMs
            };
        }

        private static async Task<RoutedCardResult> RunWordFallbackAsync(
            LookupCoordinator coordinator,
            string text,
            LookupResult<WordEntry> wordRes,
            CancellationToken ct,
            bool useCache,
            Func<bool> isCurrent)
        {
            CheckAlive(ct, isCurrent);

            // Same text, same cache flag: this stage is the sentence leg of the user's one lookup.
            var sentRes = await coordinator.TranslateSentenceAsync(text, ct, useCache);
            CheckAlive(ct, isCurrent);

            var error = sentRes.Error;
            if (error == ErrorCode.None && string.IsNullOrWhiteSpace(sentRes.Value)) error = ErrorCode.Parse;

            return new RoutedCardResult
            {
                Intent = LookupIntent.Sentence,
                Word = null,
                Translation = error == ErrorCode.None ? sentRes.Value : null,
                WordFallback = true,
                Error = error,
                Source = sentRes.Source,
                NetMs = wordRes.NetMs + sentRes.NetMs,
                DecodeMs = wordRes.DecodeMs + sentRes.DecodeMs
            };
        }

        private static async Task<RoutedCardResult> RunSentenceAsync(
            LookupCoordinator coordinator,
            string text,
            bool wordFallback,
            CancellationToken ct,
            bool useCache,
            Func<bool> isCurrent)
        {
            var sentRes = await coordinator.TranslateSentenceAsync(text, ct, useCache);
            CheckAlive(ct, isCurrent);

            var error = sentRes.Error;
            if (error == ErrorCode.None && string.IsNullOrWhiteSpace(sentRes.Value)) error = ErrorCode.Parse;

            return new RoutedCardResult
            {
                Intent = LookupIntent.Sentence,
                Word = null,
                Translation = sentRes.Value,
                WordFallback = wordFallback,
                Error = error,
                Source = sentRes.Source,
                NetMs = sentRes.NetMs,
                DecodeMs = sentRes.DecodeMs
            };
        }

        /// <summary>A superseded card stops waiting without touching the coordinator's flight.</summary>
        private static void CheckAlive(CancellationToken ct, Func<bool> isCurrent)
        {
            if (ct.IsCancellationRequested || (isCurrent != null && !isCurrent()))
                throw new OperationCanceledException(ct);
        }
    }
}