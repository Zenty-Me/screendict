using System;
using System.Collections.Concurrent;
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
    /// fallback: the coordinator's own bounded retry versus the persistent stale cache.
    /// --network off runs a deterministic loopback fault matrix through the real providers,
    /// FixtureServer and LookupCoordinator; --network on adds a live corpus pass with
    /// deterministic per-attempt fault injection.
    /// </summary>
    public static class FallbackCommand
    {
        private const string BaseUrl = "https://dict.youdao.com";
        private const string FixtureWord = "apple";
        private const string FixtureSentence = "The quick brown fox jumps over the lazy dog.";
        private const string FixtureTranslation = "敏捷的棕色狐狸跳过了懒狗。";
        private const string AesKeyText = "0123456789abcdef0123456789abcdef";
        private const string AesIvText = "fedcba9876543210fedcba9876543210";
        private const string BadKeyText = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const int FixtureConnectMs = 1000;

        // Above the coordinator's flight budget so the matrix always measures the coordinator's
        // own deadline instead of racing the transport's total timeout.
        private const int FixtureTotalMs = 8000;
        private const int FlightBudgetMs = 4000;
        private const int RetryBackoffMs = 250;
        private const int FlightRetryMinRemainingMs = 1800;
        private const int InjectedTimeoutMs = 1200;
        private const int InjectedNetworkMs = 600;
        private const int InjectedRateLimitedMs = 350;

        // LookupCoordinator owns the retry now, so the offline axis is only the stale cache;
        // a separate "retry" row would be a byte-for-byte duplicate of baseline.
        private static readonly Strategy[] MatrixStrategies = { Strategy.Baseline, Strategy.Stale };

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
                { "flightBudgetMs", FlightBudgetMs },
                { "retryBackoffMs", RetryBackoffMs },
                { "retryMinRemainingMs", FlightRetryMinRemainingMs },
                { "host", MachineInfo.Collect() }
            });

            var cases = new[]
            {
                new FixtureCase { Name = "healthy" },
                new FixtureCase { Name = "slow_1500" },
                new FixtureCase { Name = "timeout" },
                new FixtureCase { Name = "http_429" },
                new FixtureCase { Name = "http_500" },
                new FixtureCase { Name = "http_500_persistent" },
                new FixtureCase { Name = "fast_disconnect" },
                new FixtureCase { Name = "fast_disconnect_persistent" },
                new FixtureCase { Name = "http_400" },
                new FixtureCase { Name = "http_403" },
                new FixtureCase { Name = "slow_first_attempt" },
                new FixtureCase { Name = "slow_second_attempt" },
                new FixtureCase { Name = "cancel_during_backoff", CancelAfterMs = 150 },
                new FixtureCase { Name = "key_poison", Sentence = true },
                new FixtureCase { Name = "not_found" },
                new FixtureCase { Name = "parse" }
            };

            var table = new List<string[]>
            {
                new[]
                {
                    "scenario", "target", "strategy", "n", "ok", "stale", "fail", "p50", "p95",
                    "requests", "backoffMs", "elapsedMs", "budget", "expected", "verdict"
                }
            };

            using (var temp = new TempWorkspace())
            {
                var storePath = Path.Combine(temp.Create("fallback"), "stale.json");
                using (var server = new FixtureServer())
                using (var transport = new WinHttpTransport())
                {
                    WordEntry warmWord;
                    string warmSentence;

                    // Seed the stale file through the same path production uses, never by hand.
                    using (var seedQueue = new BenchSerialQueue("bench-fallback-seed"))
                    {
                        var seed = new FileLookupCache(storePath, seedQueue.TryPost);
                        server.Handler = BuildHandler(cases[0], new Counter(), new Counter(), new RequestTimes());
                        var warm = new LookupCoordinator(
                            new YoudaoWordProvider(transport, server.BaseUrl, FixtureConnectMs, FixtureTotalMs),
                            new YoudaoSentenceProvider(transport, null, null, server.BaseUrl, FixtureConnectMs,
                                FixtureTotalMs),
                            seed, 8);
                        var warmWordResult = FixtureSuite.Sync(warm.LookupWordAsync(FixtureWord, CancellationToken.None));
                        var warmSentenceResult = FixtureSuite.Sync(
                            warm.TranslateSentenceAsync(FixtureSentence, CancellationToken.None));
                        warmWord = warmWordResult.Value;
                        warmSentence = warmSentenceResult.Value;

                        var warmOk = warmWordResult.Error == ErrorCode.None && warmWord != null &&
                                     warmSentenceResult.Error == ErrorCode.None &&
                                     !string.IsNullOrEmpty(warmSentence);
                        result.Check(warmOk, "fallback/warm",
                            "stale file seeded with one word and one sentence",
                            "warm lookup failed: word=" + warmWordResult.Error +
                            " sentence=" + warmSentenceResult.Error);
                        if (!warmOk) return Program.Finish(result, outDir, "fallback");
                    }

                    // A recreated cache over the drained file proves the seed really reached disk.
                    using (var queue = new BenchSerialQueue("bench-fallback"))
                    {
                        var cache = new FileLookupCache(storePath, queue.TryPost);
                        var offlineWord = FixtureSuite.Sync(new LookupCoordinator(
                            new OfflineWordProvider(), new OfflineSentenceProvider(), cache, 8)
                            .LookupWordAsync(FixtureWord, CancellationToken.None));
                        var offlineSentence = FixtureSuite.Sync(new LookupCoordinator(
                            new OfflineWordProvider(), new OfflineSentenceProvider(), cache, 8)
                            .TranslateSentenceAsync(FixtureSentence, CancellationToken.None));
                        var persisted = offlineWord.Source == "stale" && offlineWord.Value != null &&
                                        string.Equals(offlineWord.Value.Word, warmWord.Word, StringComparison.Ordinal) &&
                                        SameDefinitions(offlineWord.Value.Definitions, warmWord.Definitions) &&
                                        offlineSentence.Source == "stale" &&
                                        string.Equals(offlineSentence.Value, warmSentence, StringComparison.Ordinal);
                        result.Check(persisted, "fallback/stale_persisted",
                            "a recreated FileLookupCache and LookupCoordinator rescue both targets",
                            "reopened cache lost the word or sentence: word=" + offlineWord.Source +
                            " sentence=" + offlineSentence.Source);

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
                                var maxGap = -1.0;
                                var maxElapsed = 0.0;
                                var problems = new HashSet<string>(StringComparer.Ordinal);

                                for (var r = 0; r < repeat; r++)
                                {
                                    var attempts = new Counter();
                                    var keyFetches = new Counter();
                                    var requestTimes = new RequestTimes();
                                    server.Handler = BuildHandler(scenario, attempts, keyFetches, requestTimes);
                                    var outcome = Execute(scenario, strategy, server.BaseUrl, transport, cache,
                                        warmWord, warmSentence);

                                    times.Add(outcome.Ms);
                                    maxElapsed = Math.Max(maxElapsed, outcome.Ms);
                                    maxRequests = Math.Max(maxRequests, attempts.Value);
                                    maxGap = Math.Max(maxGap, requestTimes.GapMs);
                                    if (outcome.Canceled) fail++;
                                    else if (outcome.Error != ErrorCode.None) fail++;
                                    else if (outcome.Source == "stale") staleHits++;
                                    else ok++;

                                    foreach (var problem in Validate(expect, outcome, attempts.Value, keyFetches.Value,
                                        requestTimes.GapMs))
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
                                    maxGap >= 0 ? maxGap.ToString("0", CultureInfo.InvariantCulture) : "-",
                                    maxElapsed.ToString("0", CultureInfo.InvariantCulture),
                                    FlightBudgetMs.ToString(CultureInfo.InvariantCulture) + "ms",
                                    expect.Text,
                                    problems.Count == 0 ? "pass" : "fail"
                                });

                                result.Check(problems.Count == 0,
                                    "fallback/" + scenario.Name + "/" + StrategyName(strategy),
                                    expect.Text + "; " + repeat + " run(s) as expected",
                                    string.Join("; ", problems.ToArray()));
                            }
                        }
                    }
                }
            }

            result.AddTable(table.ToArray());
            return Program.Finish(result, outDir, "fallback");
        }

        private static RunOutcome Execute(FixtureCase scenario, Strategy strategy, string baseUrl,
            WinHttpTransport transport, FileLookupCache cache, WordEntry warmWord, string warmSentence)
        {
            var usesStale = strategy == Strategy.Stale;

            // The coordinator owns the deadline and the single bounded retry; wrapping it in
            // another retry loop would double the request count and hide the real policy.
            ILookupProvider word = new YoudaoWordProvider(transport, baseUrl, FixtureConnectMs, FixtureTotalMs);
            ISentenceProvider sentence = new YoudaoSentenceProvider(transport, null, null, baseUrl,
                FixtureConnectMs, FixtureTotalMs);

            // A fresh coordinator per run keeps the LRU from hiding the network path.
            var coordinator = new LookupCoordinator(word, sentence, usesStale ? cache : null, 8);
            var outcome = new RunOutcome();
            var watch = Stopwatch.StartNew();
            CancellationTokenSource cancel = null;
            try
            {
                if (scenario.CancelAfterMs > 0) cancel = new CancellationTokenSource(scenario.CancelAfterMs);
                var token = cancel == null ? CancellationToken.None : cancel.Token;
                if (scenario.Sentence)
                {
                    var result = FixtureSuite.Sync(coordinator.TranslateSentenceAsync(FixtureSentence, token));
                    outcome.Error = result.Error;
                    outcome.Source = result.Source;
                    outcome.ValueMatchesWarm =
                        string.Equals(result.Value, warmSentence, StringComparison.Ordinal);
                }
                else
                {
                    var result = FixtureSuite.Sync(coordinator.LookupWordAsync(FixtureWord, token));
                    outcome.Error = result.Error;
                    outcome.Source = result.Source;
                    outcome.ValueMatchesWarm = result.Value != null && warmWord != null &&
                                              string.Equals(result.Value.Word, warmWord.Word, StringComparison.Ordinal) &&
                                              SameDefinitions(result.Value.Definitions, warmWord.Definitions);
                }
            }
            catch (OperationCanceledException)
            {
                outcome.Canceled = true;
            }
            finally
            {
                if (cancel != null) cancel.Dispose();
                watch.Stop();
                outcome.Ms = watch.Elapsed.TotalMilliseconds;
            }
            return outcome;
        }

        private static Action<HttpListenerContext> BuildHandler(FixtureCase scenario, Counter attempts,
            Counter keyFetches, RequestTimes times)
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

                var attempt = attempts.Next();
                times.Add();

                if (path.StartsWith("/webtranslate", StringComparison.Ordinal))
                {
                    FixtureServer.ReadBody(ctx);
                    if (scenario.Name == "key_poison")
                    {
                        // The call and the provider's own key refresh both see a poisoned body.
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(
                                FixturePayloads.TranslationJson("坏密钥译文"), BadKeyText, AesIvText));
                        return;
                    }
                    FixtureServer.Respond(ctx, 200, "text/html",
                        FixturePayloads.EncryptTranslation(
                            FixturePayloads.TranslationJson(FixtureTranslation), AesKeyText, AesIvText));
                    return;
                }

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
                        // Past the coordinator's deadline: the attempt is abandoned, never retried.
                        FixtureServer.RespondAfter(ctx, 4200, 200, "application/json",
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
                        // Outage stays down: one bounded retry, then Network (or stale).
                        FixtureServer.RespondAfter(ctx, 120, 500, "text/plain", Bytes("internal error"));
                        return;
                    case "fast_disconnect":
                        // A real TCP reset on attempt one; the bounded retry must recover fresh.
                        if (attempt == 1)
                        {
                            Abort(ctx);
                            return;
                        }
                        FixtureServer.RespondAfter(ctx, 60, 200, "application/json",
                            Bytes(FixturePayloads.WordJsonObjects));
                        return;
                    case "fast_disconnect_persistent":
                        // The connection never completes: one bounded retry, then Network (or stale).
                        Abort(ctx);
                        return;
                    case "http_400":
                        FixtureServer.RespondAfter(ctx, 60, 400, "text/plain", Bytes("bad request"));
                        return;
                    case "http_403":
                        FixtureServer.RespondAfter(ctx, 60, 403, "text/plain", Bytes("forbidden"));
                        return;
                    case "slow_first_attempt":
                        // 2300 ms leaves less than the 1800 ms retry floor, so no second request.
                        FixtureServer.RespondAfter(ctx, 2300, 500, "text/plain", Bytes("internal error"));
                        return;
                    case "slow_second_attempt":
                        // The retry starts with ~3690 ms left and the server holds past the total deadline.
                        if (attempt == 1)
                            FixtureServer.RespondAfter(ctx, 60, 500, "text/plain", Bytes("internal error"));
                        else
                            FixtureServer.RespondAfter(ctx, 5000, 200, "application/json",
                                Bytes(FixturePayloads.WordJsonObjects));
                        return;
                    case "cancel_during_backoff":
                        // Fast failure so the caller cancels while the retry backoff is running.
                        FixtureServer.RespondAfter(ctx, 60, 500, "text/plain", Bytes("internal error"));
                        return;
                    case "key_poison":
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(
                                FixturePayloads.TranslationJson("坏密钥译文"), BadKeyText, AesIvText));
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

        /// <summary>
        /// Frozen decision table: the coordinator retries Network / RateLimited once after 250 ms
        /// while the remaining budget stays above 1800 ms; stale only covers unreachable upstreams.
        /// </summary>
        private static Expectation Expected(string scenario, Strategy strategy)
        {
            var usesStale = strategy == Strategy.Stale;
            switch (scenario)
            {
                case "healthy":
                    return Expectation.Fresh(1, 20, 900);
                case "slow_1500":
                    return Expectation.Fresh(1, 1400, 2600);
                case "timeout":
                    // Timeout is not retryable: one request, only stale can rescue it.
                    return usesStale
                        ? Expectation.Stale(1, 3700, 4400)
                        : Expectation.Failure(ErrorCode.Timeout, 1, 3700, 4400);
                case "http_429":
                    // RateLimited is retried once after the 250 ms backoff; attempt two is healthy.
                    return Expectation.Fresh(2, 250, 1400, 230, 900);
                case "http_500":
                    // 5xx maps to Network and takes the same single bounded retry.
                    return Expectation.Fresh(2, 250, 1400, 230, 900);
                case "http_500_persistent":
                    return usesStale
                        ? Expectation.Stale(2, 300, 1600, 230, 900)
                        : Expectation.Failure(ErrorCode.Network, 2, 300, 1600, 230, 900);
                case "fast_disconnect":
                    // A transport-level reset maps to Network and takes the same single bounded retry.
                    return Expectation.Fresh(2, 250, 1400, 230, 900);
                case "fast_disconnect_persistent":
                    return usesStale
                        ? Expectation.Stale(2, 250, 1600, 230, 900)
                        : Expectation.Failure(ErrorCode.Network, 2, 250, 1600, 230, 900);
                case "http_400":
                case "http_403":
                    // Definitive rejection: never retried and never masked by stale.
                    return Expectation.Failure(ErrorCode.HttpRejected, 1, 20, 800);
                case "slow_first_attempt":
                    return usesStale
                        ? Expectation.Stale(1, 2200, 3100)
                        : Expectation.Failure(ErrorCode.Network, 1, 2200, 3100);
                case "slow_second_attempt":
                    return usesStale
                        ? Expectation.Stale(2, 3700, 4400, 230, 900)
                        : Expectation.Failure(ErrorCode.Timeout, 2, 3700, 4400, 230, 900);
                case "cancel_during_backoff":
                    // The 60 ms first attempt plus the 150 ms cancel lands inside the 250 ms backoff.
                    return Expectation.Canceled(1, 120, 900);
                case "key_poison":
                {
                    var expect = usesStale
                        ? Expectation.Stale(2, 0, 900, 0, 200)
                        : Expectation.Failure(ErrorCode.KeyPoisoned, 2, 0, 900, 0, 200);
                    expect.KeyFetches = 2;
                    return expect;
                }
                case "not_found":
                    // A jsonapi miss plus the /suggest downgrade: two requests, no backoff, no stale.
                    return Expectation.Failure(ErrorCode.NotFound, 2, 0, 900, 0, 200);
                case "parse":
                    return Expectation.Failure(ErrorCode.Parse, 2, 0, 900, 0, 200);
                default:
                    return Expectation.Failure(ErrorCode.Parse, 1, 20, 900);
            }
        }

        private static List<string> Validate(Expectation expect, RunOutcome outcome, int requests, int keyFetches,
            double gapMs)
        {
            var problems = new List<string>();
            if (expect.Kind == Expectation.CanceledKind)
            {
                if (!outcome.Canceled)
                    problems.Add("expected OperationCanceledException, got " +
                                 (outcome.Error == ErrorCode.None ? "success" : outcome.Error.ToString()));
                else if (outcome.Source == "stale") problems.Add("a canceled caller must not receive stale");
            }
            else if (expect.Kind == Expectation.FreshKind)
            {
                if (outcome.Error != ErrorCode.None) problems.Add("expected fresh success, got " + outcome.Error);
                else if (outcome.Source == "stale") problems.Add("expected fresh, got stale");
                else if (!outcome.ValueMatchesWarm) problems.Add("fresh value differs from the warm value");
            }
            else if (expect.Kind == Expectation.StaleKind)
            {
                if (outcome.Error != ErrorCode.None) problems.Add("expected stale rescue, got " + outcome.Error);
                else if (outcome.Source != "stale") problems.Add("stale source=" + outcome.Source);
                else if (!outcome.ValueMatchesWarm) problems.Add("stale value differs from the warm value");
            }
            else
            {
                if (outcome.Error != expect.Error)
                    problems.Add("expected " + expect.Error + ", got " + outcome.Error);
                if (outcome.Source == "stale") problems.Add(expect.Error + " must never return stale");
            }

            if (requests != expect.Requests) problems.Add("requests=" + requests + " expected " + expect.Requests);
            if (expect.KeyFetches >= 0 && keyFetches != expect.KeyFetches)
                problems.Add("key fetches=" + keyFetches + " expected " + expect.KeyFetches);
            if (outcome.Ms < expect.MinMs || outcome.Ms > expect.MaxMs)
                problems.Add("elapsed=" + outcome.Ms.ToString("0", CultureInfo.InvariantCulture) + "ms outside [" +
                             expect.MinMs.ToString(CultureInfo.InvariantCulture) + "," +
                             expect.MaxMs.ToString(CultureInfo.InvariantCulture) + "]");
            if (expect.Requests >= 2)
            {
                if (gapMs < 0) problems.Add("only one request reached the fixture");
                else if (gapMs < expect.GapMinMs || gapMs > expect.GapMaxMs)
                    problems.Add("request gap=" + gapMs.ToString("0", CultureInfo.InvariantCulture) + "ms outside [" +
                                 expect.GapMinMs.ToString(CultureInfo.InvariantCulture) + "," +
                                 expect.GapMaxMs.ToString(CultureInfo.InvariantCulture) + "]");
            }
            return problems;
        }

        private sealed class Expectation
        {
            public const string FreshKind = "fresh";
            public const string StaleKind = "stale";
            public const string ErrorKind = "error";
            public const string CanceledKind = "canceled";

            public string Kind;
            public ErrorCode Error;
            public int Requests;
            public int KeyFetches = -1;
            public double MinMs;
            public double MaxMs;
            public double GapMinMs;
            public double GapMaxMs;
            public string Text;

            public static Expectation Fresh(int requests, int minMs, int maxMs, int gapMin = 0, int gapMax = 0)
            {
                return Make(FreshKind, ErrorCode.None, requests, minMs, maxMs, gapMin, gapMax,
                    "fresh, " + requests + " request(s)");
            }

            public static Expectation Stale(int requests, int minMs, int maxMs, int gapMin = 0, int gapMax = 0)
            {
                return Make(StaleKind, ErrorCode.None, requests, minMs, maxMs, gapMin, gapMax,
                    "stale, " + requests + " request(s)");
            }

            public static Expectation Failure(ErrorCode error, int requests, int minMs, int maxMs, int gapMin = 0,
                int gapMax = 0)
            {
                return Make(ErrorKind, error, requests, minMs, maxMs, gapMin, gapMax,
                    error + " (never stale), " + requests + " request(s)");
            }

            public static Expectation Canceled(int requests, int minMs, int maxMs)
            {
                return Make(CanceledKind, ErrorCode.None, requests, minMs, maxMs, 0, 0,
                    "canceled, " + requests + " request(s)");
            }

            private static Expectation Make(string kind, ErrorCode error, int requests, int minMs, int maxMs,
                int gapMin, int gapMax, string text)
            {
                return new Expectation
                {
                    Kind = kind,
                    Error = error,
                    Requests = requests,
                    MinMs = minMs,
                    MaxMs = maxMs,
                    GapMinMs = gapMin,
                    GapMaxMs = gapMax,
                    Text = text
                };
            }
        }

        private sealed class RunOutcome
        {
            public ErrorCode Error;
            public string Source;
            public bool Canceled;
            public bool ValueMatchesWarm;
            public double Ms;
        }

        private sealed class FixtureCase
        {
            public string Name;
            public bool Sentence;
            public int CancelAfterMs = -1;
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

        /// <summary>Server-side request stamps, so the 250 ms retry backoff is observable end to end.</summary>
        private sealed class RequestTimes
        {
            private readonly object _gate = new object();
            private readonly Stopwatch _watch = Stopwatch.StartNew();
            private readonly List<long> _at = new List<long>();

            public void Add()
            {
                lock (_gate) _at.Add(_watch.ElapsedMilliseconds);
            }

            public double GapMs
            {
                get { lock (_gate) return _at.Count >= 2 ? _at[1] - _at[0] : -1; }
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

        private enum Strategy { Baseline, Stale }

        private static string StrategyName(Strategy strategy)
        {
            return strategy == Strategy.Stale ? "stale" : "baseline";
        }

        // Kept for CLI compatibility: with the retry living in the coordinator, retry is baseline.
        private static Strategy ParseStrategy(string name)
        {
            return name == "stale" || name == "stale_retry" ? Strategy.Stale : Strategy.Baseline;
        }

        // ---- offline providers for the persistence check ----------------------------------------

        private sealed class OfflineWordProvider : ILookupProvider
        {
            public Task<LookupResult<WordEntry>> LookupAsync(string word, CancellationToken ct)
            {
                return Task.FromResult(new LookupResult<WordEntry> { Error = ErrorCode.Network, Source = "offline" });
            }
        }

        private sealed class OfflineSentenceProvider : ISentenceProvider
        {
            public Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
            {
                return Task.FromResult(new LookupResult<string> { Error = ErrorCode.Network, Source = "offline" });
            }
        }

        // ---- optional live corpus run ----------------------------------------------------------

        private static int RunLive(Args args, int repeat, string network)
        {
            var outDir = Program.OutDir(args);
            var result = new BenchResult("fallback");
            var modes = args.GetList("faults", new[] { "network", "timeout", "rate_limited", "http_rejected" });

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

            using (var temp = new TempWorkspace())
            {
                var storePath = Path.Combine(temp.Create("fallback-live"), "stale.json");
                using (var queue = new BenchSerialQueue("bench-fallback-live"))
                using (var transport = new WinHttpTransport())
                {
                    var cache = new FileLookupCache(storePath, queue.TryPost);

                    // Warm pass first: the stale cache must hold real upstream values before faults start.
                    var warm = new LookupCoordinator(
                        new YoudaoWordProvider(transport, BaseUrl),
                        new YoudaoSentenceProvider(transport), cache, 200);
                    var warmed = new Dictionary<string, bool>(StringComparer.Ordinal);
                    foreach (var item in items) warmed[KeyOf(item)] = Lookup(warm, item).Error == ErrorCode.None;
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

                    foreach (var name in new[] { "baseline", "stale" })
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
                                attempts, injectedCounter, cache);

                            foreach (var item in items)
                            {
                                var watch = Stopwatch.StartNew();
                                var outcome = Lookup(coordinator, item);
                                watch.Stop();
                                times.Add(watch.Elapsed.TotalMilliseconds);

                                if (outcome.Error != ErrorCode.None)
                                {
                                    fail++;
                                    // Only an unreachable/unusable upstream is a missed stale rescue; a
                                    // definitive HttpRejected/NotFound/Parse is the correct answer.
                                    bool wasWarmed;
                                    if (IsFallbackEligible(outcome.Error) &&
                                        warmed.TryGetValue(KeyOf(item), out wasWarmed) && wasWarmed)
                                        failWarmed++;
                                }
                                else if (outcome.Source == "stale") staleHits++;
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

                        if (strategy == Strategy.Stale)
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
                }
            }

            result.AddTable(table.ToArray());
            return Program.Finish(result, outDir, "fallback");
        }

        /// <summary>Mirrors LookupCoordinator.CanFallback: stale may mask only an unreachable upstream.</summary>
        private static bool IsFallbackEligible(ErrorCode error)
        {
            return error == ErrorCode.Network || error == ErrorCode.Timeout ||
                   error == ErrorCode.RateLimited || error == ErrorCode.KeyPoisoned;
        }

        /// <summary>Drops the connection with no response, so the client sees a transport failure.</summary>
        private static void Abort(HttpListenerContext ctx)
        {
            try
            {
                ctx.Response.Abort();
            }
            catch (Exception)
            {
            }
        }

        private static LookupCoordinator BuildLive(Strategy strategy, WinHttpTransport transport, string[] modes,
            double rate, int round, Counter attempts, Counter injected, FileLookupCache cache)
        {
            var usesStale = strategy == Strategy.Stale;

            ILookupProvider word = new FaultWordProvider(new YoudaoWordProvider(transport, BaseUrl), modes, rate,
                round, attempts, injected);
            ISentenceProvider sentence = new FaultSentenceProvider(new YoudaoSentenceProvider(transport), modes, rate,
                round, attempts, injected);

            // No retry wrapper: LookupCoordinator already owns the deadline and the bounded retry.
            return new LookupCoordinator(word, sentence, usesStale ? cache : null, 200);
        }

        private static LiveOutcome Lookup(LookupCoordinator coordinator, SampleItem item)
        {
            try
            {
                if (item.IsSentence)
                {
                    var sentence = FixtureSuite.Sync(
                        coordinator.TranslateSentenceAsync(item.Text, CancellationToken.None));
                    return new LiveOutcome { Error = sentence.Error, Source = sentence.Source };
                }

                var word = FixtureSuite.Sync(coordinator.LookupWordAsync(item.Text, CancellationToken.None));
                return new LiveOutcome { Error = word.Error, Source = word.Source };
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
                    case "http_rejected": return ErrorCode.HttpRejected;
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

    /// <summary>
    /// Single-writer queue used as FileLookupCache's tryPost in the bench: one background thread
    /// runs the posted disk work in order, and Dispose drains everything already posted.
    /// </summary>
    internal sealed class BenchSerialQueue : IDisposable
    {
        private readonly BlockingCollection<Action> _queue =
            new BlockingCollection<Action>(new ConcurrentQueue<Action>());

        private readonly Thread _thread;
        private volatile bool _closed;

        public BenchSerialQueue(string name)
        {
            _thread = new Thread(Loop);
            _thread.IsBackground = true;
            _thread.Name = name;
            _thread.Start();
        }

        public bool TryPost(Action work)
        {
            if (work == null || _closed) return false;
            try
            {
                _queue.Add(work);
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private void Loop()
        {
            foreach (var work in _queue.GetConsumingEnumerable())
            {
                try
                {
                    work();
                }
                catch (Exception)
                {
                    // The stale cache is best effort: a failed write must not kill the queue.
                }
            }
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            try
            {
                _queue.CompleteAdding();
            }
            catch (ObjectDisposedException)
            {
            }
            if (!ReferenceEquals(Thread.CurrentThread, _thread) && _thread.IsAlive) _thread.Join();
        }
    }
}