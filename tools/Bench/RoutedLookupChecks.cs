using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;

namespace ScreenDict.Bench
{
    /// <summary>
    /// Offline checks for the routed card pipeline: which leg runs for an intent, the word to
    /// sentence fallback, cache key separation, the persistent stale fallback, failure
    /// passthrough and cancellation.
    /// </summary>
    internal static class RoutedLookupChecks
    {
        internal static void Run(BenchResult result)
        {
            Guards(result);
            WordHit(result);
            WordFallback(result);
            FallbackCache(result);
            StaleWord(result);
            StaleSentence(result);
            FailurePassthrough(result);
            Cancelled(result);
            SentenceIntent(result);
        }

        private static void Guards(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/routed_lookup/guards", delegate
            {
                var word = new ScriptedWordProvider();
                var sentence = new ScriptedSentenceProvider();
                var coordinator = new LookupCoordinator(word, sentence);

                var nullArgs = false;
                try
                {
                    RoutedLookup.RunAsync(null, "alpha", LookupIntent.Word, false, CancellationToken.None, true, null)
                        .GetAwaiter().GetResult();
                }
                catch (ArgumentNullException)
                {
                    nullArgs = true;
                }
                if (!nullArgs) return "null coordinator was accepted";

                var empty = Sync(RoutedLookup.RunAsync(coordinator, "alpha", LookupIntent.Empty, false,
                    CancellationToken.None, true, null));
                if (empty.Intent != LookupIntent.Empty) return "empty intent=" + empty.Intent;
                if (empty.Error != ErrorCode.None) return "empty intent error=" + empty.Error;
                if (empty.Source != "") return "empty intent source=" + empty.Source;
                if (word.Calls.Count != 0 || sentence.Calls.Count != 0)
                    return "empty intent called a provider";

                // A blank body is a parse failure, not a card, whether empty or whitespace only.
                var texts = new[] { "hello world", "hello again" };
                var bodies = new[] { "", "   " };
                for (var i = 0; i < bodies.Length; i++)
                {
                    var body = bodies[i];
                    var text = texts[i];
                    sentence.Handler = delegate { return Task.FromResult(Sentence(body)); };
                    var card = Sync(RoutedLookup.RunAsync(coordinator, text, LookupIntent.Sentence,
                        false, CancellationToken.None, true, null));
                    if (card.Error != ErrorCode.Parse) return "blank translation error=" + card.Error;
                    if (card.Intent != LookupIntent.Sentence) return "blank translation intent=" + card.Intent;
                }
                return null;
            });
        }

        private static void WordHit(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/routed_lookup/word_hit", delegate
            {
                var word = new ScriptedWordProvider
                {
                    Handler = delegate(string text, CancellationToken ct)
                    {
                        return Task.FromResult(Word(text, 7, 1));
                    }
                };
                var sentence = new ScriptedSentenceProvider();
                var coordinator = new LookupCoordinator(word, sentence);

                var card = Sync(RoutedLookup.RunAsync(coordinator, "alpha", LookupIntent.Word, false,
                    CancellationToken.None, true, null));
                if (card.Error != ErrorCode.None) return "word hit error=" + card.Error;
                if (card.Intent != LookupIntent.Word) return "word hit intent=" + card.Intent;
                if (card.Word == null || card.Word.Word != "alpha") return "word hit value";
                if (card.Translation != null) return "word hit carried a translation";
                if (card.WordFallback) return "word hit was marked as a fallback";
                if (card.Source != "unit") return "word hit source=" + card.Source;
                if (card.NetMs != 7 || card.DecodeMs != 1)
                    return "word hit timing=" + card.NetMs + "/" + card.DecodeMs;
                if (word.Calls.Count != 1) return "word hit calls=" + word.Calls.Count;
                if (sentence.Calls.Count != 0) return "word hit called the sentence leg";

                // A success without a payload cannot become a card; it is a parse failure.
                word.Handler = delegate { return Task.FromResult(Word(null, 0, 0)); };
                var missing = Sync(RoutedLookup.RunAsync(coordinator, "beta", LookupIntent.Word, false,
                    CancellationToken.None, true, null));
                if (missing.Error != ErrorCode.Parse) return "missing word error=" + missing.Error;
                if (missing.WordFallback) return "missing word was marked as a fallback";
                return null;
            });
        }

        private static void WordFallback(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/routed_lookup/word_fallback", delegate
            {
                var word = new ScriptedWordProvider
                {
                    Handler = delegate { return Task.FromResult(Error<WordEntry>(ErrorCode.NotFound, 12, 3)); }
                };
                var sentence = new ScriptedSentenceProvider
                {
                    Handler = delegate(string text, CancellationToken ct)
                    {
                        return Task.FromResult(Sentence("译文", 40, 5));
                    }
                };
                var coordinator = new LookupCoordinator(word, sentence);

                var card = Sync(RoutedLookup.RunAsync(coordinator, "alpha", LookupIntent.Word, false,
                    CancellationToken.None, true, null));
                if (card.Error != ErrorCode.None) return "fallback error=" + card.Error;
                if (card.Intent != LookupIntent.Sentence) return "fallback intent=" + card.Intent;
                if (!card.WordFallback) return "fallback flag was not set";
                if (card.Word != null) return "fallback kept a word";
                if (card.Translation != "译文") return "fallback translation=" + card.Translation;
                if (card.Source != "unit") return "fallback source=" + card.Source;
                if (card.NetMs != 52 || card.DecodeMs != 8)
                    return "fallback timing=" + card.NetMs + "/" + card.DecodeMs;
                if (sentence.Calls.Count != 1) return "fallback sentence calls=" + sentence.Calls.Count;
                if (sentence.Calls[0] != "alpha") return "fallback text=" + sentence.Calls[0];
                return null;
            });
        }

        private static void FallbackCache(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/routed_lookup/fallback_cache", delegate
            {
                var word = new ScriptedWordProvider
                {
                    Handler = delegate { return Task.FromResult(Error<WordEntry>(ErrorCode.NotFound, 0, 0)); }
                };
                var sentence = new ScriptedSentenceProvider
                {
                    Handler = delegate { return Task.FromResult(Sentence("译文")); }
                };
                var coordinator = new LookupCoordinator(word, sentence);

                var first = Sync(RoutedLookup.RunAsync(coordinator, "alpha", LookupIntent.Word, false,
                    CancellationToken.None, true, null));
                if (first.Error != ErrorCode.None || first.Translation != "译文")
                    return "fallback cache seed failed";

                // The translation is stored under S:, never under W:: a second word lookup
                // must reach the word provider again before the sentence leg answers from cache.
                var second = Sync(RoutedLookup.RunAsync(coordinator, "alpha", LookupIntent.Word, false,
                    CancellationToken.None, true, null));
                if (word.Calls.Count != 2) return "the word leg was cached under W:";
                if (sentence.Calls.Count != 1) return "the S: entry did not answer the fallback leg";
                if (second.Source != "cache") return "fallback cache source=" + second.Source;
                if (second.Translation != "译文" || !second.WordFallback)
                    return "cached fallback shape";

                var direct = Sync(RoutedLookup.RunAsync(coordinator, "alpha", LookupIntent.Sentence, false,
                    CancellationToken.None, true, null));
                if (direct.Source != "cache") return "sentence cache source=" + direct.Source;
                if (direct.Translation != "译文") return "sentence cache translation";
                if (sentence.Calls.Count != 1) return "sentence cache miss";
                return null;
            });
        }

        private static void StaleWord(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/routed_lookup/stale_word", delegate
            {
                using (var temp = new TempWorkspace())
                using (var queue = new BenchSerialQueue("bench-routed-stale-word"))
                {
                    var cache = new FileLookupCache(Path.Combine(temp.Create("stale-word"), "cache.json"), queue.TryPost);

                    var seed = new ScriptedWordProvider
                    {
                        Handler = delegate(string text, CancellationToken ct) { return Task.FromResult(Word(text)); }
                    };
                    var seeded = Sync(RoutedLookup.RunAsync(
                        new LookupCoordinator(seed, new ScriptedSentenceProvider(), cache),
                        "alpha", LookupIntent.Word, false, CancellationToken.None, true, null));
                    if (seeded.Error != ErrorCode.None || seeded.Word == null) return "seed lookup failed";

                    // A new coordinator has no LRU entry, so the failing leg reaches the disk cache.
                    var offline = FailingWord();
                    var stale = Sync(RoutedLookup.RunAsync(
                        new LookupCoordinator(offline, new ScriptedSentenceProvider(), cache),
                        "alpha", LookupIntent.Word, false, CancellationToken.None, true, null));
                    if (stale.Error != ErrorCode.None) return "stale error=" + stale.Error;
                    if (stale.Source != "stale") return "stale source=" + stale.Source;
                    if (stale.Word == null || stale.Word.Word != "alpha") return "stale value";
                    if (offline.Calls.Count != 2) return "network leg calls=" + offline.Calls.Count;

                    // The tray toggle only gates the disk cache, never the in-memory LRU.
                    var blockedCoordinator = new LookupCoordinator(offline, new ScriptedSentenceProvider(), cache);
                    blockedCoordinator.AllowStaleCache = false;
                    var blocked = Sync(RoutedLookup.RunAsync(blockedCoordinator, "alpha", LookupIntent.Word, false,
                        CancellationToken.None, true, null));
                    if (blocked.Error != ErrorCode.Network) return "disabled stale error=" + blocked.Error;

                    // useCache=false bypasses the persistent fallback as well; never masked.
                    var uncached = Sync(RoutedLookup.RunAsync(
                        new LookupCoordinator(offline, new ScriptedSentenceProvider(), cache),
                        "alpha", LookupIntent.Word, false, CancellationToken.None, false, null));
                    if (uncached.Error != ErrorCode.Network) return "uncached stale error=" + uncached.Error;
                    return null;
                }
            });
        }

        private static void StaleSentence(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/routed_lookup/stale_sentence", delegate
            {
                using (var temp = new TempWorkspace())
                using (var queue = new BenchSerialQueue("bench-routed-stale-sentence"))
                {
                    var cache = new FileLookupCache(Path.Combine(temp.Create("stale-sentence"), "cache.json"), queue.TryPost);

                    // Seed only the S: entry, then fail the network on the fallback leg.
                    var seed = new ScriptedSentenceProvider
                    {
                        Handler = delegate { return Task.FromResult(Sentence("译文")); }
                    };
                    var seeded = FixtureSuite.Sync(new LookupCoordinator(new ScriptedWordProvider(), seed, cache)
                        .TranslateSentenceAsync("hello world", CancellationToken.None));
                    if (seeded.Error != ErrorCode.None) return "sentence seed failed";

                    var word = new ScriptedWordProvider
                    {
                        Handler = delegate { return Task.FromResult(Error<WordEntry>(ErrorCode.NotFound, 0, 0)); }
                    };
                    var offline = new ScriptedSentenceProvider
                    {
                        Handler = delegate { return Task.FromResult(Error<string>(ErrorCode.Network, 0, 0)); }
                    };
                    var card = Sync(RoutedLookup.RunAsync(
                        new LookupCoordinator(word, offline, cache),
                        "hello world", LookupIntent.Word, false, CancellationToken.None, true, null));
                    if (card.Error != ErrorCode.None) return "stale sentence error=" + card.Error;
                    if (card.Source != "stale") return "stale sentence source=" + card.Source;
                    if (!card.WordFallback) return "stale sentence lost the fallback flag";
                    if (card.Translation != "译文") return "stale sentence translation=" + card.Translation;
                    if (offline.Calls.Count != 2) return "stale sentence network calls=" + offline.Calls.Count;
                    return null;
                }
            });
        }

        private static void FailurePassthrough(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/routed_lookup/failure_passthrough", delegate
            {
                var errors = new[]
                {
                    ErrorCode.Network, ErrorCode.Timeout, ErrorCode.RateLimited,
                    ErrorCode.Parse, ErrorCode.KeyPoisoned, ErrorCode.HttpRejected
                };
                foreach (var error in errors)
                {
                    var current = error;
                    var word = new ScriptedWordProvider
                    {
                        Handler = delegate { return Task.FromResult(Error<WordEntry>(current, 4, 0)); }
                    };
                    var sentence = new ScriptedSentenceProvider
                    {
                        Handler = delegate { return Task.FromResult(Sentence("should not run")); }
                    };
                    var card = Sync(RoutedLookup.RunAsync(new LookupCoordinator(word, sentence),
                        "alpha", LookupIntent.Word, false, CancellationToken.None, true, null));
                    if (card.Error != current) return error + " became " + card.Error;
                    if (card.Intent != LookupIntent.Word) return error + " intent=" + card.Intent;
                    if (card.WordFallback) return error + " was marked as a fallback";
                    if (sentence.Calls.Count != 0) return error + " triggered the sentence leg";
                    var expected = error == ErrorCode.Network || error == ErrorCode.RateLimited ? 2 : 1;
                    if (word.Calls.Count != expected) return error + " word calls=" + word.Calls.Count;
                }

                // A provider that throws becomes a network failure owned by the coordinator.
                var throwing = new ScriptedWordProvider
                {
                    Handler = delegate { throw new InvalidOperationException("boom"); }
                };
                var failed = Sync(RoutedLookup.RunAsync(
                    new LookupCoordinator(throwing, new ScriptedSentenceProvider()),
                    "alpha", LookupIntent.Word, false, CancellationToken.None, true, null));
                if (failed.Error != ErrorCode.Network) return "thrown error=" + failed.Error;
                if (failed.Source != "error") return "thrown source=" + failed.Source;
                if (throwing.Calls.Count != 2) return "thrown provider calls=" + throwing.Calls.Count;
                return null;
            });
        }

        private static void Cancelled(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/routed_lookup/cancelled", delegate
            {
                var word = new ScriptedWordProvider
                {
                    Handler = delegate(string text, CancellationToken ct) { return Task.FromResult(Word(text)); }
                };
                var sentence = new ScriptedSentenceProvider();
                var coordinator = new LookupCoordinator(word, sentence);

                var preCancelled = false;
                try
                {
                    RoutedLookup.RunAsync(coordinator, "alpha", LookupIntent.Word, false,
                        new CancellationToken(true), true, null).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    preCancelled = true;
                }
                if (!preCancelled) return "a cancelled token was ignored";
                if (word.Calls.Count != 0) return "a cancelled call reached the word leg";

                // A superseded card stops after the leg already in flight.
                var alive = 0;
                var superseded = false;
                try
                {
                    RoutedLookup.RunAsync(coordinator, "beta", LookupIntent.Word, false,
                        CancellationToken.None, true, delegate { return ++alive <= 1; })
                        .GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    superseded = true;
                }
                if (!superseded) return "a superseded card was returned";
                if (word.Calls.Count != 1) return "superseded word calls=" + word.Calls.Count;
                if (sentence.Calls.Count != 0) return "superseded card reached the sentence leg";

                // The fallback stage must be skipped when the card is superseded right after
                // the word leg answered NotFound.
                var notFoundWord = new ScriptedWordProvider
                {
                    Handler = delegate { return Task.FromResult(Error<WordEntry>(ErrorCode.NotFound, 0, 0)); }
                };
                var fallbackSentence = new ScriptedSentenceProvider
                {
                    Handler = delegate { return Task.FromResult(Sentence("译文")); }
                };
                var fallbackCoordinator = new LookupCoordinator(notFoundWord, fallbackSentence);
                var aliveFallback = 0;
                var stopped = false;
                try
                {
                    RoutedLookup.RunAsync(fallbackCoordinator, "gamma", LookupIntent.Word, false,
                        CancellationToken.None, true, delegate { return ++aliveFallback <= 1; })
                        .GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    stopped = true;
                }
                if (!stopped) return "a superseded fallback card was returned";
                if (fallbackSentence.Calls.Count != 0) return "superseded fallback reached the sentence leg";
                if (notFoundWord.Calls.Count != 1) return "superseded fallback word calls=" + notFoundWord.Calls.Count;
                return null;
            });
        }

        private static void SentenceIntent(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/routed_lookup/sentence_intent", delegate
            {
                var word = new ScriptedWordProvider();
                var sentence = new ScriptedSentenceProvider
                {
                    Handler = delegate { return Task.FromResult(Sentence("译文")); }
                };
                var coordinator = new LookupCoordinator(word, sentence);

                var retried = Sync(RoutedLookup.RunAsync(coordinator, "hello world", LookupIntent.Sentence,
                    true, CancellationToken.None, true, null));
                if (retried.Intent != LookupIntent.Sentence) return "retried intent=" + retried.Intent;
                if (!retried.WordFallback) return "retried fallback flag was not kept";
                if (retried.Translation != "译文") return "retried translation=" + retried.Translation;
                if (word.Calls.Count != 0) return "a sentence retry called the word leg";

                var plain = Sync(RoutedLookup.RunAsync(coordinator, "good morning", LookupIntent.Sentence,
                    false, CancellationToken.None, true, null));
                if (plain.WordFallback) return "a plain sentence was marked as a fallback";
                if (plain.Error != ErrorCode.None || plain.Translation != "译文") return "plain sentence";
                if (sentence.Calls.Count != 2) return "sentence calls=" + sentence.Calls.Count;
                return null;
            });
        }

        private static ScriptedWordProvider FailingWord()
        {
            return new ScriptedWordProvider
            {
                Handler = delegate { return Task.FromResult(Error<WordEntry>(ErrorCode.Network, 0, 0)); }
            };
        }

        private static RoutedCardResult Sync(Task<RoutedCardResult> task)
        {
            return FixtureSuite.Sync(task);
        }

        private static LookupResult<WordEntry> Word(string word)
        {
            return Word(word, 0, 0);
        }

        private static LookupResult<WordEntry> Word(string word, double netMs, double decodeMs)
        {
            return new LookupResult<WordEntry>
            {
                Error = ErrorCode.None,
                Value = word == null ? null : new WordEntry { Word = word },
                Source = "unit",
                NetMs = netMs,
                DecodeMs = decodeMs
            };
        }

        private static LookupResult<string> Sentence(string text)
        {
            return Sentence(text, 0, 0);
        }

        private static LookupResult<string> Sentence(string text, double netMs, double decodeMs)
        {
            return new LookupResult<string>
            {
                Error = ErrorCode.None,
                Value = text,
                Source = "unit",
                NetMs = netMs,
                DecodeMs = decodeMs
            };
        }

        private static LookupResult<T> Error<T>(ErrorCode error, double netMs, double decodeMs) where T : class
        {
            return new LookupResult<T>
            {
                Error = error,
                Source = "unit",
                NetMs = netMs,
                DecodeMs = decodeMs
            };
        }

        private sealed class ScriptedWordProvider : ILookupProvider
        {
            public Func<string, CancellationToken, Task<LookupResult<WordEntry>>> Handler;
            public readonly List<string> Calls = new List<string>();

            public Task<LookupResult<WordEntry>> LookupAsync(string word, CancellationToken ct)
            {
                Calls.Add(word);
                if (Handler == null) return Task.FromResult(Error<WordEntry>(ErrorCode.NotFound, 0, 0));
                return Handler(word, ct);
            }
        }

        private sealed class ScriptedSentenceProvider : ISentenceProvider
        {
            public Func<string, CancellationToken, Task<LookupResult<string>>> Handler;
            public readonly List<string> Calls = new List<string>();

            public Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
            {
                Calls.Add(text);
                if (Handler == null) return Task.FromResult(Error<string>(ErrorCode.NotFound, 0, 0));
                return Handler(text, ct);
            }
        }
    }
}