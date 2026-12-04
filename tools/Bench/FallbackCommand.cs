using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;
using ScreenDict.Net;

namespace ScreenDict.Bench
{
    /// <summary>
    /// fallback: bounded retry versus the persistent stale cache. --network off runs a
    /// deterministic loopback fault matrix through the real providers and LookupCoordinator;
    /// --network on adds a live corpus pass with deterministic per-attempt fault injection.
    /// </summary>
    public static class FallbackCommand
    {
        private const string BaseUrl = "https://dict.youdao.com";
        private const string FixtureWord = "apple";
        private const string FixtureSentence = "The quick brown fox jumps over the lazy dog.";
        private const string AesKeyText = "0123456789abcdef0123456789abcdef";
        private const string AesIvText = "fedcba9876543210fedcba9876543210";
        private const string BadKeyText = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const int FixtureConnectMs = 1000;
        private const int FixtureTotalMs = 4000;
        private const int RetryBackoffMs = 250;
        private const int FlightBudgetMs = 4000;
        private const int RetryMinRemainingMs = 1800;
        private const int InjectedTimeoutMs = 1200;
        private const int InjectedNetworkMs = 600;
        private const int InjectedRateLimitedMs = 350;

        // Offline, the real providers own the bounded retry (RetryPolicy); the strategy axis
        // only switches the stale cache there, so retry and baseline must produce identical rows.
        private static readonly Strategy[] MatrixStrategies =
        {
            Strategy.Baseline, Strategy.Stale, Strategy.Retry, Strategy.StaleRetry
        };

        public static int Run(string[] argv)
        {
            var args = Args.Parse(argv, 1,
                new[] { "corpus", "words", "sentences", "network", "faults", "fault-rate", "repeat", "out" },
                new string[0]);
            if (args.Error.Length > 0) return Program.Fail("fallback", args.Error);

            var network = args.GetNetwork();
            if (args.Error.Length > 0) return Program.Fail("fallback", args.Error);

            var repeat = args.GetInt("repeat", 2);
            if (repeat < 1) return Program.Fail("fallback", "--repeat must be positive");

            // auto needs real traffic for a fallback comparison, so it behaves like on.
            return network == "off" ? RunFixtures(args, repeat) : RunLive(args, repeat, network);
        }

        // ---- deterministic fixture matrix -----------------------------------------------------

        private static int RunFixtures(Args args, int repeat)
        {
            var outDir = Program.OutDir(args);
            var result = new BenchResult("fallback");
            result.AddData(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "network", "off (deterministic loopback fault matrix)" },
                { "repeat", repeat },
                { "word", FixtureWord },
                { "sentence", FixtureSentence },
                { "retryBackoffMs", RetryBackoffMs },
                { "flightBudgetMs", FlightBudgetMs },
                { "retryMinRemainingMs", RetryMinRemainingMs },
                { "host", MachineInfo.Collect() }
            });

            var cases = new[]
            {
                new FixtureCase { Name = "healthy" },
                new FixtureCase { Name = "slow_1500" },
                // The total budget is shortened so the timeout case stays cheap; retry keeps its real 4 s budget.
                new FixtureCase { Name = "timeout", TotalMs = 1500 },
                new FixtureCase { Name = "http_429" },
                new FixtureCase { Name = "http_500" },
                new FixtureCase { Name = "http_500_persistent" },
                new FixtureCase { Name = "key_poison", Sentence = true },
                new FixtureCase { Name = "not_found" },
                new FixtureCase { Name = "parse" }
            };

            var table = new List<string[]>
            {
                new[]
                {
                    "scenario", "target", "strategy", "n", "ok", "stale", "fail", "p50", "p95",
                    "requests", "retries", "budget", "expected", "verdict"
                }
            };
            var storeNotes = new List<string>();

            using (var temp = new TempWorkspace())
            {
                var storePath = Path.Combine(temp.Create("fallback"), "stale.json");
                using (var store = new StaleCacheStore(storePath, 86400000L, 200, storeNotes.Add))
                using (var server = new FixtureServer())
                using (var transport = new WinHttpTransport())
                {
                    // Seed the stale file through the same path production uses, never by hand.
                    server.Handler = BuildHandler(cases[0], new Counter(), new Counter());
                    var warmCoordinator = new LookupCoordinator(
                        new YoudaoWordProvider(transport, server.BaseUrl, FixtureConnectMs, FixtureTotalMs),
                        new YoudaoSentenceProvider(transport, null, null, server.BaseUrl, FixtureConnectMs, FixtureTotalMs),
                        8, store);
                    var warmWord = FixtureSuite.Sync(warmCoordinator.LookupWordAsync(FixtureWord, CancellationToken.None));
                    var warmSentence = FixtureSuite.Sync(
                        warmCoordinator.TranslateSentenceAsync(FixtureSentence, CancellationToken.None));
                    store.Flush();

                    var warmOk = warmWord.Error == ErrorCode.None && warmWord.Value != null &&
                                 warmSentence.Error == ErrorCode.None && !string.IsNullOrEmpty(warmSentence.Value);
                    result.Check(warmOk, "fallback/warm",
                        "stale file seeded with one word and one sentence",
                        "warm lookup failed: word=" + warmWord.Error + " sentence=" + warmSentence.Error);
                    if (!warmOk) return Program.Finish(result, outDir, "fallback");

                    var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    WordEntry reloadedWord;
                    string reloadedSentence;
                    using (var reloaded = new StaleCacheStore(storePath, 86400000L, 200))
                    {
                        var persisted =
                            reloaded.TryGetWord(TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(FixtureWord)),
                                nowMs, out reloadedWord) &&
                            reloaded.TryGetSentence(
                                TextRules.MakeCacheKey(true, TextRules.NormalizeSentenceKey(FixtureSentence)),
                                nowMs, out reloadedSentence);
                        result.Check(persisted, "fallback/stale_persisted",
                            "a second store instance reads both entries from disk",
                            "reopened stale file lost the word or sentence");
                    }

                    foreach (var scenario in cases)
                    {
                        foreach (var strategy in MatrixStrategies)
                        {
                            var expect = Expected(scenario.Name, strategy);
                            var times = new List<double>();
                            var ok = 0;
                            var staleHits = 0;
                            var fail = 0;
                            var maxRequests = 0;
                            var maxRetries = 0;
                            var problems = new HashSet<string>(StringComparer.Ordinal);

                            for (var r = 0; r < repeat; r++)
                            {
                                var attempts = new Counter();
                                var keyFetches = new Counter();
                                server.Handler = BuildHandler(scenario, attempts, keyFetches);
                                var outcome = Execute(scenario, strategy, server.BaseUrl, transport, store,
                                    warmWord.Value, warmSentence.Value);

                                times.Add(outcome.Ms);
                                maxRequests = Math.Max(maxRequests, attempts.Value);
                                maxRetries = Math.Max(maxRetries, outcome.RetryCount);
                                if (outcome.Error != ErrorCode.None) fail++;
                                else if (outcome.IsStale) staleHits++;
                                else ok++;

                                foreach (var problem in Validate(expect, outcome, attempts.Value, keyFetches.Value))
                                    problems.Add(problem);
                            }

                            times.Sort();
                            table.Add(new[]
                            {
                                scenario.Name, scenario.Sentence ? "sentence" : "word", StrategyName(strategy),
                                repeat.ToString(CultureInfo.InvariantCulture),
                                ok.ToString(CultureInfo.InvariantCulture),
                                staleHits.ToString(CultureInfo.InvariantCulture),
                                fail.ToString(CultureInfo.InvariantCulture),
                                Stats.NearestRank(times, 0.50).ToString("0.0", CultureInfo.InvariantCulture),
                                Stats.NearestRank(times, 0.95).ToString("0.0", CultureInfo.InvariantCulture),
                                maxRequests.ToString(CultureInfo.InvariantCulture),
                                maxRetries.ToString(CultureInfo.InvariantCulture),
                                scenario.TotalMs.ToString(CultureInfo.InvariantCulture) + "ms",
                                expect.Text,
                                problems.Count == 0 ? "pass" : "fail"
                            });

                            result.Check(problems.Count == 0,
                                "fallback/" + scenario.Name + "/" + StrategyName(strategy),
                                expect.Text + "; " + repeat + " run(s) as expected",
                                string.Join("; ", problems.ToArray()));
                        }
                    }

                    result.Check(storeNotes.Count == 0, "fallback/stale_store",
                        "no stale cache read/write errors",
                        string.Join("; ", storeNotes.ToArray()));
                }
            }

            result.AddTable(table.ToArray());
            return Program.Finish(result, outDir, "fallback");
        }

        private static RunOutcome Execute(FixtureCase scenario, Strategy strategy, string baseUrl,
            WinHttpTransport transport, IStaleCache store, WordEntry warmWord, string warmSentence)
        {
            var usesStale = strategy == Strategy.Stale || strategy == Strategy.StaleRetry;

            // The providers retry transient faults themselves; an external wrapper here would
            // double the request count and hide the real merged behavior.
            ILookupProvider word = new YoudaoWordProvider(transport, baseUrl, FixtureConnectMs, scenario.TotalMs);
            ISentenceProvider sentence = new YoudaoSentenceProvider(transport, null, null, baseUrl,
                FixtureConnectMs, scenario.TotalMs);

            // A fresh coordinator per run keeps the LRU from hiding the network path.
            var coordinator = new LookupCoordinator(word, sentence, 8, usesStale ? store : null);
            var outcome = new RunOutcome();
            var watch = Stopwatch.StartNew();
            if (scenario.Sentence)
            {
                var result = FixtureSuite.Sync(coordinator.TranslateSentenceAsync(FixtureSentence, CancellationToken.None));
                watch.Stop();
                outcome.Error = result.Error;
                outcome.Source = result.Source;
                outcome.IsStale = result.IsStale;
                outcome.RetryCount = result.RetryCount;
                outcome.ValueMatchesWarm = result.Value == warmSentence;
            }
            else
            {
                var result = FixtureSuite.Sync(coordinator.LookupWordAsync(FixtureWord, CancellationToken.None));
                watch.Stop();
                outcome.Error = result.Error;
                outcome.Source = result.Source;
                outcome.IsStale = result.IsStale;
                outcome.RetryCount = result.RetryCount;
                outcome.ValueMatchesWarm = result.Value != null &&
                                          string.Equals(result.Value.Word, warmWord.Word, StringComparison.Ordinal) &&
                                          SameDefinitions(result.Value.Definitions, warmWord.Definitions);
            }
            outcome.Ms = watch.Elapsed.TotalMilliseconds;
            return outcome;
        }

        private static Action<HttpListenerContext> BuildHandler(FixtureCase scenario, Counter attempts, Counter keyFetches)
        {
            return delegate(HttpListenerContext ctx)
            {
                var path = ctx.Request.Url.AbsolutePath;
                if (path == "/webtranslate/key")
                {
                    keyFetches.Next();
                    FixtureServer.RespondJson(ctx, FixturePayloads.KeyPayload(AesKeyText, AesIvText));
                    return;
                }

                if (path.StartsWith("/webtranslate", StringComparison.Ordinal))
                {
                    FixtureServer.ReadBody(ctx);
                    if (scenario.Name != "key_poison")
                    {
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(FixturePayloads.TranslationJson("敏捷的棕色狐狸跳过了懒狗。"),
                                AesKeyText, AesIvText));
                        return;
                    }
                }

                var attempt = attempts.Next();
                switch (scenario.Name)
                {
                    case "healthy":
                        FixtureServer.RespondAfter(ctx, 60, 200, "application/json",
                            Bytes(FixturePayloads.WordJsonObjects));
                        return;
                    case "slow_1500":
                        FixtureServer.RespondAfter(ctx, 1500, 200, "application/json",
                            Bytes(FixturePayloads.WordJsonObjects));
                        return;
                    case "timeout":
                        // First attempt outlives the client budget; a second attempt would recover.
                        FixtureServer.RespondAfter(ctx, attempt == 1 ? 1900 : 60, 200, "application/json",
                            Bytes(FixturePayloads.WordJsonObjects));
                        return;
                    case "http_429":
                        if (attempt == 1)
                            FixtureServer.RespondAfter(ctx, 120, 429, "text/plain", Bytes("rate limited"));
                        else
                            FixtureServer.RespondAfter(ctx, 60, 200, "application/json",
                                Bytes(FixturePayloads.WordJsonObjects));
                        return;
                    case "http_500":
                        if (attempt == 1)
                            FixtureServer.RespondAfter(ctx, 120, 500, "text/plain", Bytes("internal error"));
                        else
                            FixtureServer.RespondAfter(ctx, 60, 200, "application/json",
                                Bytes(FixturePayloads.WordJsonObjects));
                        return;
                    case "http_500_persistent":
                        // Outage stays down: one bounded retry, then ServerError (or stale).
                        FixtureServer.RespondAfter(ctx, 120, 500, "text/plain", Bytes("internal error"));
                        return;
                    case "key_poison":
                        // The call and the provider's own key refresh both see a poisoned body.
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(FixturePayloads.TranslationJson("坏密钥译文"),
                                BadKeyText, AesIvText));
                        return;
                    case "not_found":
                        if (path.StartsWith("/jsonapi", StringComparison.Ordinal))
                            FixtureServer.RespondJson(ctx, FixturePayloads.EmptyJsonApi);
                        else
                            FixtureServer.RespondJson(ctx, FixturePayloads.SuggestOther);
                        return;
                    case "parse":
                        if (path.StartsWith("/jsonapi", StringComparison.Ordinal))
                            FixtureServer.RespondText(ctx, "{\"oops\"", "application/json");
                        else
                            FixtureServer.RespondText(ctx, "still not json", "application/json");
                        return;
                    default:
                        FixtureServer.Respond(ctx, 404, "text/plain", new byte[0]);
                        return;
                }
            };
        }

        /// <summary>Frozen decision table: the providers' own retry recovers transient failures, stale only covers unreachable upstreams.</summary>
        private static Expectation Expected(string scenario, Strategy strategy)
        {
            var usesStale = strategy == Strategy.Stale || strategy == Strategy.StaleRetry;
            switch (scenario)
            {
                case "healthy":
                case "slow_1500":
                    return Expectation.Fresh(1, 0);
                case "timeout":
                    // The policy never re-sends a timed-out call, so only stale can rescue it.
                    return usesStale ? Expectation.StaleHit(1, 0) : Expectation.Failure(ErrorCode.Timeout, 1, 0);
                case "http_429":
                    // Transient 429: the provider's own backoff retry recovers on request two.
                    return Expectation.Fresh(2, 1);
                case "http_500":
                    // Transient 5xx: classified ServerError, retried once, request two succeeds.
                    return Expectation.Fresh(2, 1);
                case "http_500_persistent":
                    // Persistent 5xx: one bounded retry, then ServerError; only stale can rescue it.
                    return usesStale
                        ? Expectation.StaleHit(2, 1)
                        : Expectation.Failure(ErrorCode.ServerError, 2, 1);
                case "key_poison":
                {
                    // The provider's own key refresh makes two posts; KeyPoisoned is never re-sent.
                    var expect = usesStale
                        ? Expectation.StaleHit(2, 0)
                        : Expectation.Failure(ErrorCode.KeyPoisoned, 2, 0);
                    expect.KeyFetches = 2;
                    return expect;
                }
                case "not_found":
                    return Expectation.Failure(ErrorCode.NotFound, 2, 0);
                case "parse":
                    return Expectation.Failure(ErrorCode.Parse, 2, 0);
                default:
                    return Expectation.Failure(ErrorCode.Parse, 2, 0);
            }
        }

        private static List<string> Validate(Expectation expect, RunOutcome outcome, int requests, int keyFetches)
        {
            var problems = new List<string>();
            if (expect.Kind == Expectation.FreshKind)
            {
                if (outcome.Error != ErrorCode.None) problems.Add("expected fresh success, got " + outcome.Error);
                else if (outcome.IsStale || outcome.Source == "stale") problems.Add("expected fresh, got stale");
                else if (!outcome.ValueMatchesWarm) problems.Add("fresh value differs from the warm value");
            }
            else if (expect.Kind == Expectation.StaleKind)
            {
                if (outcome.Error != ErrorCode.None) problems.Add("expected stale rescue, got " + outcome.Error);
                else if (!outcome.IsStale) problems.Add("IsStale flag missing on the stale result");
                else if (outcome.Source != "stale") problems.Add("stale source=" + outcome.Source);
                else if (!outcome.ValueMatchesWarm) problems.Add("stale value differs from the warm value");
            }
            else
            {
                if (outcome.Error != expect.Error) problems.Add("expected " + expect.Error + ", got " + outcome.Error);
                if (outcome.IsStale || outcome.Source == "stale") problems.Add(expect.Error + " must never return stale");
            }

            if (requests != expect.Requests) problems.Add("requests=" + requests + " expected " + expect.Requests);
            if (expect.KeyFetches >= 0 && keyFetches != expect.KeyFetches)
                problems.Add("key fetches=" + keyFetches + " expected " + expect.KeyFetches);
            if (outcome.RetryCount != expect.RetryCount)
                problems.Add("retryCount=" + outcome.RetryCount + " expected " + expect.RetryCount);
            return problems;
        }

        private sealed class Expectation
        {
            public const string FreshKind = "fresh";
            public const string StaleKind = "stale";
            public const string ErrorKind = "error";

            public string Kind;
            public ErrorCode Error;
            public int Requests;
            public int KeyFetches = -1;
            public int RetryCount;
            public string Text;

            public static Expectation Fresh(int requests, int retryCount)
            {
                return new Expectation
                {
                    Kind = FreshKind, Requests = requests, RetryCount = retryCount,
                    Text = "fresh, " + requests + " request(s)"
                };
            }

            public static Expectation StaleHit(int requests, int retryCount)
            {
                return new Expectation
                {
                    Kind = StaleKind, Requests = requests, RetryCount = retryCount,
                    Text = "stale, " + requests + " request(s)"
                };
            }

            public static Expectation Failure(ErrorCode error, int requests, int retryCount)
            {
                return new Expectation
                {
                    Kind = ErrorKind, Error = error, Requests = requests, RetryCount = retryCount,
                    Text = error + " (never stale), " + requests + " request(s)"
                };
            }
        }

        private sealed class RunOutcome
        {
            public ErrorCode Error;
            public string Source;
            public bool IsStale;
            public int RetryCount;
            public bool ValueMatchesWarm;
            public double Ms;
        }

        private sealed class FixtureCase
        {
            public string Name;
            public bool Sentence;
            public int TotalMs = FixtureTotalMs;
        }

        private sealed class Counter
        {
            private int _value;

            public int Value { get { return Volatile.Read(ref _value); } }

            public int Next()
            {
                return Interlocked.Increment(ref _value);
            }
        }

        private static bool SameDefinitions(string[] left, string[] right)
        {
            if (left == null || right == null) return left == right;
            if (left.Length != right.Length) return false;
            for (var i = 0; i < left.Length; i++)
                if (!string.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
            return true;
        }

        private static byte[] Bytes(string text)
        {
            return Encoding.UTF8.GetBytes(text);
        }

        private enum Strategy { Baseline, Retry, Stale, StaleRetry }

        private static string StrategyName(Strategy strategy)
        {
            switch (strategy)
            {
                case Strategy.Retry: return "retry";
                case Strategy.Stale: return "stale";
                case Strategy.StaleRetry: return "stale_retry";
                default: return "baseline";
            }
        }

        private static Strategy ParseStrategy(string name)
        {
            switch (name)
            {
                case "retry": return Strategy.Retry;
                case "stale": return Strategy.Stale;
                case "stale_retry": return Strategy.StaleRetry;
                default: return Strategy.Baseline;
            }
        }

        // ---- bounded retry (stands in until the coordinator ships it) ---------------------------

        /// <summary>
        /// Same rule as the frozen flight policy: one retry, only for Network / RateLimited / 5xx,
        /// only when the remaining flight budget stays above 1800 ms.
        /// </summary>
        private static bool CanRetry(ErrorCode error, long elapsedMs)
        {
            if (error != ErrorCode.Network && error != ErrorCode.RateLimited && error != ErrorCode.ServerError)
                return false;
            return elapsedMs + RetryMinRemainingMs < FlightBudgetMs;
        }

        private static async Task<LookupResult<T>> WithBoundedRetry<T>(Func<CancellationToken, Task<LookupResult<T>>> call,
            CancellationToken ct) where T : class
        {
            var budget = Stopwatch.StartNew();
            var first = await call(ct).ConfigureAwait(false);
            if (first == null || !CanRetry(first.Error, budget.ElapsedMilliseconds)) return first;

            await Task.Delay(RetryBackoffMs, ct).ConfigureAwait(false);
            if (budget.ElapsedMilliseconds + RetryMinRemainingMs > FlightBudgetMs) return first;

            var second = await call(ct).ConfigureAwait(false);
            if (second == null) return first;
            second.NetMs += first.NetMs;
            second.DecodeMs += first.DecodeMs;
            second.RetryCount = 1;
            return second;
        }

        private sealed class RetryingWordProvider : ILookupProvider
        {
            private readonly ILookupProvider _inner;

            public RetryingWordProvider(ILookupProvider inner)
            {
                _inner = inner;
            }

            public Task<LookupResult<WordEntry>> LookupAsync(string word, CancellationToken ct)
            {
                return WithBoundedRetry(token => _inner.LookupAsync(word, token), ct);
            }
        }

        private sealed class RetryingSentenceProvider : ISentenceProvider
        {
            private readonly ISentenceProvider _inner;

            public RetryingSentenceProvider(ISentenceProvider inner)
            {
                _inner = inner;
            }

            public Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
            {
                return WithBoundedRetry(token => _inner.TranslateAsync(text, token), ct);
            }
        }

        // ---- optional live corpus run ----------------------------------------------------------

        private static int RunLive(Args args, int repeat, string network)
        {
            var outDir = Program.OutDir(args);
            var result = new BenchResult("fallback");
            var modes = args.GetList("faults", new[] { "network", "timeout", "rate_limited", "server_error" });

            double rate;
            if (!double.TryParse(args.Get("fault-rate", "0.3"), NumberStyles.Float, CultureInfo.InvariantCulture,
                    out rate) || rate < 0 || rate > 1)
                return Program.Fail("fallback", "--fault-rate must be between 0 and 1");

            List<SampleItem> words, sentences;
            SampleSourceInfo source;
            SampleBuilder.Build(args.Get("corpus", ""), args.GetInt("words", 20), args.GetInt("sentences", 20),
                out words, out sentences, out source);
            DisposeImages(words);
            DisposeImages(sentences);

            var items = new List<SampleItem>();
            foreach (var item in words.Concat(sentences))
                if (item != null && !string.IsNullOrWhiteSpace(item.Text)) items.Add(item);
            if (items.Count == 0) return Program.Fail("fallback", "no corpus or synthetic sample text");

            result.AddData(source.ToJson());
            result.AddData(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "network", network },
                { "faults", string.Join(",", modes) },
                { "faultRate", rate },
                { "repeat", repeat },
                { "items", items.Count }
            });
            if (source.CorpusMode != "real")
                result.Skip("fallback/corpus_real", SampleSourceInfo.SyntheticNote);

            var table = new List<string[]>
            {
                new[]
                {
                    "strategy", "n", "ok", "stale", "fail", "failWarmed", "okPct", "p50", "p95", "max",
                    "requests", "injected"
                }
            };
            var storeNotes = new List<string>();

            using (var temp = new TempWorkspace())
            {
                var storePath = Path.Combine(temp.Create("fallback-live"), "stale.json");
                using (var store = new StaleCacheStore(storePath, 86400000L, 500, storeNotes.Add))
                using (var transport = new WinHttpTransport())
                {
                    // Warm pass first: the stale store must hold real upstream values before faults start.
                    var warm = new LookupCoordinator(
                        new YoudaoWordProvider(transport, BaseUrl),
                        new YoudaoSentenceProvider(transport), 200, store);
                    var warmed = new Dictionary<string, bool>(StringComparer.Ordinal);
                    foreach (var item in items) warmed[KeyOf(item)] = Lookup(warm, item).Error == ErrorCode.None;
                    store.Flush();
                    var warmCount = warmed.Count(pair => pair.Value);
                    result.AddData(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "warmed", warmCount },
                        { "warmFailed", items.Count - warmCount }
                    });

                    if (warmCount == 0)
                    {
                        result.Skip("fallback/live", "upstream unreachable from this machine; live mode skipped");
                        return Program.Finish(result, outDir, "fallback");
                    }

                    foreach (var name in new[] { "baseline", "stale", "retry", "stale_retry" })
                    {
                        var strategy = ParseStrategy(name);
                        var ok = 0;
                        var staleHits = 0;
                        var fail = 0;
                        var failWarmed = 0;
                        var requests = 0;
                        var injected = 0;
                        var times = new List<double>();

                        for (var round = 0; round < repeat; round++)
                        {
                            var attempts = new Counter();
                            var injectedCounter = new Counter();
                            var coordinator = BuildLive(strategy, transport, modes, rate, round,
                                attempts, injectedCounter, store);

                            foreach (var item in items)
                            {
                                var watch = Stopwatch.StartNew();
                                var outcome = Lookup(coordinator, item);
                                watch.Stop();
                                times.Add(watch.Elapsed.TotalMilliseconds);

                                if (outcome.Error != ErrorCode.None)
                                {
                                    fail++;
                                    bool wasWarmed;
                                    if (warmed.TryGetValue(KeyOf(item), out wasWarmed) && wasWarmed) failWarmed++;
                                }
                                else if (outcome.IsStale) staleHits++;
                                else ok++;
                            }

                            requests += attempts.Value;
                            injected += injectedCounter.Value;
                        }

                        times.Sort();
                        var total = items.Count * repeat;
                        table.Add(new[]
                        {
                            name, total.ToString(CultureInfo.InvariantCulture),
                            ok.ToString(CultureInfo.InvariantCulture),
                            staleHits.ToString(CultureInfo.InvariantCulture),
                            fail.ToString(CultureInfo.InvariantCulture),
                            failWarmed.ToString(CultureInfo.InvariantCulture),
                            (100.0 * (ok + staleHits) / total).ToString("0.0", CultureInfo.InvariantCulture),
                            Stats.NearestRank(times, 0.50).ToString("0.0", CultureInfo.InvariantCulture),
                            Stats.NearestRank(times, 0.95).ToString("0.0", CultureInfo.InvariantCulture),
                            Stats.NearestRank(times, 1.0).ToString("0.0", CultureInfo.InvariantCulture),
                            requests.ToString(CultureInfo.InvariantCulture),
                            injected.ToString(CultureInfo.InvariantCulture)
                        });

                        if (strategy == Strategy.Stale || strategy == Strategy.StaleRetry)
                        {
                            result.Check(failWarmed == 0, "fallback/live/" + name,
                                staleHits + " stale rescues, no failure that had a stale value",
                                failWarmed + " failures had a warmed stale value but were not rescued");
                        }
                        else
                        {
                            result.Pass("fallback/live/" + name,
                                ok + " fresh, " + fail + " failed, " + injected + " injected faults");
                        }
                    }

                    result.Check(storeNotes.Count == 0, "fallback/live/stale_store",
                        "no stale cache read/write errors", string.Join("; ", storeNotes.ToArray()));
                }
            }

            result.AddTable(table.ToArray());
            return Program.Finish(result, outDir, "fallback");
        }

        private static LookupCoordinator BuildLive(Strategy strategy, WinHttpTransport transport, string[] modes,
            double rate, int round, Counter attempts, Counter injected, IStaleCache store)
        {
            var usesStale = strategy == Strategy.Stale || strategy == Strategy.StaleRetry;
            var usesRetry = strategy == Strategy.Retry || strategy == Strategy.StaleRetry;

            ILookupProvider word = new FaultWordProvider(new YoudaoWordProvider(transport, BaseUrl), modes, rate,
                round, attempts, injected);
            ISentenceProvider sentence = new FaultSentenceProvider(new YoudaoSentenceProvider(transport), modes, rate,
                round, attempts, injected);
            if (usesRetry)
            {
                word = new RetryingWordProvider(word);
                sentence = new RetryingSentenceProvider(sentence);
            }

            return new LookupCoordinator(word, sentence, 200, usesStale ? store : null);
        }

        private static LiveOutcome Lookup(LookupCoordinator coordinator, SampleItem item)
        {
            try
            {
                if (item.IsSentence)
                {
                    var sentence = FixtureSuite.Sync(
                        coordinator.TranslateSentenceAsync(item.Text, CancellationToken.None));
                    return new LiveOutcome
                    {
                        Error = sentence.Error, IsStale = sentence.IsStale, Source = sentence.Source
                    };
                }

                var word = FixtureSuite.Sync(coordinator.LookupWordAsync(item.Text, CancellationToken.None));
                return new LiveOutcome { Error = word.Error, IsStale = word.IsStale, Source = word.Source };
            }
            catch (OperationCanceledException)
            {
                return new LiveOutcome { Error = ErrorCode.Timeout, Source = "canceled" };
            }
        }

        private static string KeyOf(SampleItem item)
        {
            return item.IsSentence
                ? TextRules.MakeCacheKey(true, TextRules.NormalizeSentenceKey(item.Text))
                : TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(item.Text));
        }

        private static void DisposeImages(List<SampleItem> items)
        {
            foreach (var item in items)
            {
                if (item == null || item.Image == null) continue;
                item.Image.Dispose();
                item.Image = null;
            }
        }

        private sealed class LiveOutcome
        {
            public ErrorCode Error;
            public bool IsStale;
            public string Source;
        }

        /// <summary>Deterministic per-(text, round, attempt) faults, so a retry can land on a healthy attempt.</summary>
        private sealed class FaultPlan
        {
            private readonly string[] _modes;
            private readonly double _rate;
            private readonly int _round;
            private readonly Counter _attempts;
            private readonly Counter _injected;

            public FaultPlan(string[] modes, double rate, int round, Counter attempts, Counter injected)
            {
                _modes = modes;
                _rate = rate;
                _round = round;
                _attempts = attempts;
                _injected = injected;
            }

            public Task<LookupResult<T>> Run<T>(string text, CancellationToken ct,
                Func<CancellationToken, Task<LookupResult<T>>> call) where T : class
            {
                var attempt = _attempts.Next();
                var fault = Pick(text, attempt);
                if (fault == ErrorCode.None) return call(ct);

                _injected.Next();
                return Injected<T>(fault, DelayMs(fault), ct);
            }

            private static async Task<LookupResult<T>> Injected<T>(ErrorCode fault, int delayMs, CancellationToken ct)
                where T : class
            {
                if (delayMs > 0) await Task.Delay(delayMs, ct).ConfigureAwait(false);
                return new LookupResult<T> { Error = fault, Source = "injected", NetMs = delayMs };
            }

            private ErrorCode Pick(string text, int attempt)
            {
                var hash = Hash(text + "|" + _round.ToString(CultureInfo.InvariantCulture) + "|" +
                                attempt.ToString(CultureInfo.InvariantCulture));
                if (hash % 10000 >= (int)(_rate * 10000)) return ErrorCode.None;
                if (_modes.Length == 0) return ErrorCode.None;
                switch (_modes[(int)(hash >> 16) % _modes.Length].Trim().ToLowerInvariant())
                {
                    case "timeout": return ErrorCode.Timeout;
                    case "rate_limited": return ErrorCode.RateLimited;
                    case "server_error": return ErrorCode.ServerError;
                    default: return ErrorCode.Network;
                }
            }

            /// <summary>Injected faults cost real time so latency stays comparable with live failures.</summary>
            private static int DelayMs(ErrorCode code)
            {
                switch (code)
                {
                    case ErrorCode.Timeout: return InjectedTimeoutMs;
                    case ErrorCode.RateLimited: return InjectedRateLimitedMs;
                    default: return InjectedNetworkMs;
                }
            }

            private static uint Hash(string value)
            {
                var hash = 2166136261u;
                for (var i = 0; i < value.Length; i++)
                {
                    hash ^= value[i];
                    hash *= 16777619u;
                }
                return hash;
            }
        }

        private sealed class FaultWordProvider : ILookupProvider
        {
            private readonly ILookupProvider _inner;
            private readonly FaultPlan _plan;

            public FaultWordProvider(ILookupProvider inner, string[] modes, double rate, int round,
                Counter attempts, Counter injected)
            {
                _inner = inner;
                _plan = new FaultPlan(modes, rate, round, attempts, injected);
            }

            public Task<LookupResult<WordEntry>> LookupAsync(string word, CancellationToken ct)
            {
                return _plan.Run(word, ct, token => _inner.LookupAsync(word, token));
            }
        }

        private sealed class FaultSentenceProvider : ISentenceProvider
        {
            private readonly ISentenceProvider _inner;
            private readonly FaultPlan _plan;

            public FaultSentenceProvider(ISentenceProvider inner, string[] modes, double rate, int round,
                Counter attempts, Counter injected)
            {
                _inner = inner;
                _plan = new FaultPlan(modes, rate, round, attempts, injected);
            }

            public Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
            {
                return _plan.Run(text, ct, token => _inner.TranslateAsync(text, token));
            }
        }
    }
}