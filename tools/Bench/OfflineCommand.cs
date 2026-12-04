using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Capture;
using ScreenDict.Core;
using ScreenDict.Ocr;

namespace ScreenDict.Bench
{
    /// <summary>offline: six self-contained local verifications, loopback only, no external traffic.</summary>
    public static class OfflineCommand
    {
        public static int Run(string[] argv)
        {
            var args = Args.Parse(argv, 1, new[] { "corpus", "out" }, new string[0]);
            if (args.Error.Length > 0) return Program.Fail("offline", args.Error);

            var outDir = Program.OutDir(args);
            var result = new BenchResult("offline");
            result.AddData(new Dictionary<string, object>
            {
                { "network", "off (loopback fixtures only)" },
                { "corpus", args.Get("corpus", "") },
                { "host", MachineInfo.Collect() }
            });

            NetFixtures(result);
            CoreStoreSm2(result);
            OcrLocal(result, args.Get("corpus", ""));
            CaptureLocal(result);
            RenderLocal(result);
            StatsSelfCheck(result);

            return Program.Finish(result, outDir, "offline");
        }

        // ---- 1. local provider fixtures -------------------------------------------------------

        private static void NetFixtures(BenchResult result)
        {
            var failuresBefore = result.FailCount;
            var countBefore = result.Checks.Count;
            FixtureSuite.Run(result, "offline/net_fixtures");
            var added = result.Checks.Count - countBefore;
            var failed = result.FailCount - failuresBefore;
            result.Check(failed == 0, "offline/net_fixtures",
                added + " local fixture checks passed",
                failed + "/" + added + " local fixture checks failed");
        }

        // ---- 2. core store + SM-2 + settings + timing log + coordinator ----------------------

        private static void CoreStoreSm2(BenchResult result)
        {
            var failuresBefore = result.FailCount;
            var now = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Local);

            Case(result, "offline/core_store_sm2/text_rules", delegate
            {
                if (TextRules.CleanOcrText("inter-\nnational") != "international") return "hyphen merge failed";
                if (TextRules.CleanOcrText("hello\r\n\r\nworld") != "hello world") return "line join failed";
                if (TextRules.NormalizeWordKey("  \"Hello, World\"  ") != "hello, world") return "word key failed";
                if (TextRules.NormalizeWordKey("‘Test’") != "test") return "apostrophe normalize failed";
                if (TextRules.CountEffectiveWords("The quick, brown!") != 3) return "effective word count failed";
                if (!TextRules.IsSentence("The quick brown fox jumps.", false)) return "sentence detection failed";
                if (TextRules.IsSentence("apple", false)) return "apple treated as sentence";
                if (!TextRules.IsSentence("apple", true)) return "force sentence failed";
                if (TextRules.MakeCacheKey(false, "a") != "W:a" || TextRules.MakeCacheKey(true, "a") != "S:a")
                    return "cache key failed";
                return null;
            });

            using (var temp = new TempWorkspace())
            {
                var root = temp.Create("store");
                Case(result, "offline/core_store_sm2/roundtrip", delegate
                {
                    var path = Path.Combine(root, "vocab.json");
                    var store = new JsonStore(path, 2, 1);
                    store.Upsert(new VocabItem { Word = "alpha", AddedAt = now });
                    store.Save();
                    var reloaded = new JsonStore(path, 2, 1);
                    reloaded.Load();
                    if (reloaded.Count != 1) return "count=" + reloaded.Count;
                    var item = reloaded.Get("Alpha");
                    if (item == null || item.Word != "alpha") return "get failed";
                    return null;
                });

                Case(result, "offline/core_store_sm2/sm2_grades", delegate
                {
                    var path = Path.Combine(root, "sm2.json");
                    var store = new JsonStore(path);
                    foreach (var word in new[] { "e5", "e3", "e1" })
                        store.Upsert(new VocabItem { Word = word, AddedAt = now });

                    store.Grade("e5", 5, now);
                    var good = store.Get("e5");
                    if (good.Reps != 1 || good.Interval != 1) return "q5 reps/interval";
                    if (Math.Abs(good.Ease - 2.6) > 0.0001) return "q5 ease=" + good.Ease;
                    if (!good.HasBeenGraded) return "q5 not graded";
                    if (good.Due < now.ToUniversalTime().AddHours(23)) return "q5 due not tomorrow";

                    store.Grade("e5", 5, now.AddMinutes(1));
                    if (store.Get("e5").Interval != 6) return "second q5 interval";

                    store.Grade("e3", 3, now);
                    var hard = store.Get("e3");
                    if (hard.Reps != 1 || hard.Interval != 1) return "q3 reps/interval";
                    if (Math.Abs(hard.Ease - 2.36) > 0.0001) return "q3 ease=" + hard.Ease;

                    store.Grade("e1", 1, now);
                    var again = store.Get("e1");
                    if (again.Reps != 0 || again.Interval != 1 || again.Lapses != 1) return "q1 counters";
                    if (Math.Abs(again.Ease - 1.96) > 0.0001) return "q1 ease=" + again.Ease;
                    if (!again.HasBeenGraded) return "q1 not graded";

                    var threw = false;
                    try { store.Grade("e1", 2, now); }
                    catch (ArgumentOutOfRangeException) { threw = true; }
                    if (!threw) return "q=2 accepted";
                    return null;
                });

                Case(result, "offline/core_store_sm2/daily_quotas", delegate
                {
                    var path = Path.Combine(root, "quota.json");
                    var store = new JsonStore(path, 2, 1);
                    foreach (var word in new[] { "delta", "epsilon", "zeta" })
                        store.Upsert(new VocabItem { Word = word, AddedAt = now.AddMinutes(-1) });

                    if (store.Due(now, 10).Length != 2) return "new quota not applied";

                    store.Grade("delta", 5, now);
                    int newUsed, reviewUsed;
                    store.GetDailyUsed(now, out newUsed, out reviewUsed);
                    if (newUsed != 1 || reviewUsed != 0) return "newUsed=" + newUsed + " reviewUsed=" + reviewUsed;

                    store.Grade("delta", 5, now);
                    store.GetDailyUsed(now, out newUsed, out reviewUsed);
                    if (newUsed != 1 || reviewUsed != 1) return "review quota not counted";

                    if (store.Due(now, 10).Length != 1) return "remaining new quota wrong";

                    store.GetDailyUsed(now.AddDays(1), out newUsed, out reviewUsed);
                    if (newUsed != 0 || reviewUsed != 0) return "cross-day reset failed";

                    if (store.Due(now.AddDays(2), 10).Length != 2) return "cross-day new quota set wrong";
                    if (store.Due(now.AddDays(7), 10).Length != 3) return "cross-day review quota set wrong";
                    return null;
                });

                Case(result, "offline/core_store_sm2/atomic_and_rollback", delegate
                {
                    var path = Path.Combine(root, "atomic.json");
                    var store = new JsonStore(path);
                    store.Upsert(new VocabItem { Word = "alpha", AddedAt = now });
                    store.Save();

                    foreach (var leftover in Directory.GetFiles(root, "*.tmp"))
                        return "temp file left behind: " + leftover;

                    File.SetAttributes(path, FileAttributes.ReadOnly);
                    var threw = false;
                    try
                    {
                        store.UpsertAndSave(new VocabItem { Word = "beta", AddedAt = now });
                    }
                    catch (Exception)
                    {
                        threw = true;
                    }
                    finally
                    {
                        File.SetAttributes(path, FileAttributes.Normal);
                    }
                    if (!threw) return "save to read-only file did not throw";
                    if (store.Get("beta") != null) return "in-memory rollback failed";

                    var reloaded = new JsonStore(path);
                    reloaded.Load();
                    if (reloaded.Count != 1 || reloaded.Get("beta") != null) return "file rollback failed";
                    return null;
                });

                Case(result, "offline/core_store_sm2/corrupt_not_overwritten", delegate
                {
                    var path = Path.Combine(root, "corrupt.json");
                    var corrupt = "{ this is not valid json";
                    File.WriteAllText(path, corrupt, new UTF8Encoding(false));
                    var threw = false;
                    try
                    {
                        new JsonStore(path).Load();
                    }
                    catch (InvalidDataException)
                    {
                        threw = true;
                    }
                    if (!threw) return "corrupt file did not throw InvalidDataException";
                    if (File.ReadAllText(path) != corrupt) return "corrupt file was modified";
                    return null;
                });

                Case(result, "offline/core_store_sm2/settings_file", delegate
                {
                    var path = Path.Combine(root, "settings.json");
                    var file = new SettingsFile(path);
                    var defaults = file.Load();
                    if (defaults.HotkeyModifiers != 3 || defaults.HotkeyVk != 68) return "defaults wrong";

                    defaults.DailyNewLimit = 37;
                    defaults.UsAudio = false;
                    defaults.OutfoxSearchUserId = "user-1";
                    file.Save(defaults);

                    var loaded = new SettingsFile(path).Load();
                    if (loaded.DailyNewLimit != 37 || loaded.UsAudio || loaded.OutfoxSearchUserId != "user-1")
                        return "settings roundtrip failed";

                    File.WriteAllText(path, "{ broken", new UTF8Encoding(false));
                    var threw = false;
                    try { new SettingsFile(path).Load(); }
                    catch (InvalidDataException) { threw = true; }
                    if (!threw) return "corrupt settings did not throw";

                    File.WriteAllText(path, "{\"version\":1,\"dailyNewLimit\":-1}", new UTF8Encoding(false));
                    threw = false;
                    try { new SettingsFile(path).Load(); }
                    catch (InvalidDataException) { threw = true; }
                    if (!threw) return "negative limit accepted";
                    return null;
                });

                Case(result, "offline/core_store_sm2/timing_log_rotation", delegate
                {
                    var path = Path.Combine(root, "timing.jsonl");
                    var log = new TimingLog(path);
                    var text = new string('x', 900);
                    var appended = 0;
                    for (var i = 0; i < 1300; i++)
                    {
                        if (!log.Append(new TimingRecord
                        {
                            Ts = DateTime.UtcNow,
                            Kind = "bench",
                            Text = text,
                            Total = i,
                            Ok = true
                        })) return "append failed at " + i;
                        appended++;
                    }
                    if (!File.Exists(path)) return "timing log missing";
                    if (!File.Exists(path + ".1")) return "rotated .1 missing after " + appended + " appends";
                    var length = new FileInfo(path).Length;
                    if (length > 1050000) return "active log too large: " + length;

                    var firstLine = File.ReadLines(path + ".1").FirstOrDefault();
                    if (string.IsNullOrEmpty(firstLine)) return "rotated file empty";
                    var parsed = BenchJson.Parse(firstLine) as IDictionary<string, object>;
                    if (parsed == null || !parsed.ContainsKey("ts") || !parsed.ContainsKey("kind"))
                        return "timing jsonl keys missing";
                    return null;
                });

                Case(result, "offline/core_store_sm2/stale_cache_roundtrip", delegate
                {
                    var path = Path.Combine(root, "stale-roundtrip.json");
                    var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var notes = new List<string>();
                    using (var store = new StaleCacheStore(path, 86400000L, 10, notes.Add))
                    {
                        store.PutWord("W:apple", new WordEntry
                        {
                            Word = "apple",
                            UsPhone = "ˈæpl",
                            Definitions = new[] { "苹果", "苹果树" },
                            Forms = new[] { new TextPair { Text = "复数", Meaning = "apples" } }
                        }, nowMs);
                        store.PutSentence("S:fox", "敏捷的棕色狐狸", nowMs);

                        WordEntry word;
                        if (!store.TryGetWord("W:apple", nowMs, out word)) return "word miss";
                        if (word.Word != "apple" || word.Definitions.Length != 2 || word.Definitions[1] != "苹果树")
                            return "word value changed";
                        if (word.Forms.Length != 1 || word.Forms[0].Meaning != "apples") return "word forms changed";

                        string sentence;
                        if (!store.TryGetSentence("S:fox", nowMs, out sentence) || sentence != "敏捷的棕色狐狸")
                            return "sentence miss";

                        store.PutWord("W:null", null, nowMs);
                        store.PutSentence("S:empty", "", nowMs);
                        if (store.TryGetWord("W:null", nowMs, out word)) return "null word was stored";
                        if (store.TryGetSentence("S:empty", nowMs, out sentence)) return "empty sentence was stored";
                        store.Flush();

                        // A second instance reads both entries back from disk.
                        using (var reloaded = new StaleCacheStore(path, 86400000L, 10, notes.Add))
                        {
                            WordEntry fromDisk;
                            string sentenceFromDisk;
                            if (!reloaded.TryGetWord("W:apple", nowMs, out fromDisk) || fromDisk.Word != "apple")
                                return "word not persisted";
                            if (fromDisk.Definitions.Length != 2 || fromDisk.Definitions[0] != "苹果")
                                return "persisted word changed";
                            if (!reloaded.TryGetSentence("S:fox", nowMs, out sentenceFromDisk) ||
                                sentenceFromDisk != "敏捷的棕色狐狸") return "sentence not persisted";
                        }
                        if (notes.Count != 0) return string.Join("; ", notes.ToArray());
                    }
                    return null;
                });

                Case(result, "offline/core_store_sm2/stale_cache_ttl", delegate
                {
                    var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var path = Path.Combine(root, "stale-ttl.json");
                    using (var store = new StaleCacheStore(path, 1000L, 10))
                    {
                        store.PutWord("W:ttl", new WordEntry { Word = "ttl", Definitions = new[] { "x" } }, nowMs);
                        WordEntry hit;
                        if (!store.TryGetWord("W:ttl", nowMs + 1000, out hit))
                            return "entry expired exactly at the TTL boundary";
                        if (store.TryGetWord("W:ttl", nowMs + 1001, out hit)) return "expired entry still served";
                    }

                    // Entries older than the TTL are dropped by the next load.
                    var expiredPath = Path.Combine(root, "stale-expired.json");
                    using (var writer = new StaleCacheStore(expiredPath, 1000L, 10))
                    {
                        writer.PutWord("W:old", new WordEntry { Word = "old", Definitions = new[] { "y" } },
                            nowMs - 5000);
                        writer.Flush();
                    }
                    using (var reader = new StaleCacheStore(expiredPath, 1000L, 10))
                    {
                        WordEntry hit;
                        if (reader.TryGetWord("W:old", nowMs, out hit)) return "expired entry survived a restart";
                    }
                    return null;
                });

                Case(result, "offline/core_store_sm2/stale_cache_eviction", delegate
                {
                    var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var path = Path.Combine(root, "stale-evict.json");
                    using (var store = new StaleCacheStore(path, 86400000L, 2))
                    {
                        store.PutWord("W:a", new WordEntry { Word = "a", Definitions = new[] { "a" } }, nowMs);
                        store.PutWord("W:b", new WordEntry { Word = "b", Definitions = new[] { "b" } }, nowMs + 1);
                        store.PutWord("W:c", new WordEntry { Word = "c", Definitions = new[] { "c" } }, nowMs + 2);

                        WordEntry hit;
                        if (store.TryGetWord("W:a", nowMs + 10, out hit)) return "oldest entry was not evicted";
                        if (!store.TryGetWord("W:b", nowMs + 10, out hit)) return "middle entry missing";
                        if (!store.TryGetWord("W:c", nowMs + 10, out hit)) return "newest entry missing";

                        store.Flush();
                        using (var reloaded = new StaleCacheStore(path, 86400000L, 2))
                        {
                            if (reloaded.TryGetWord("W:a", nowMs + 10, out hit))
                                return "evicted entry returned after reload";
                            if (!reloaded.TryGetWord("W:c", nowMs + 10, out hit)) return "kept entry lost after reload";
                        }
                    }
                    return null;
                });

                Case(result, "offline/core_store_sm2/stale_cache_corrupt", delegate
                {
                    var path = Path.Combine(root, "stale-corrupt.json");
                    var corrupt = "{\"version\":1,\"entries\":";
                    File.WriteAllText(path, corrupt, new UTF8Encoding(false));
                    var notes = new List<string>();
                    using (var store = new StaleCacheStore(path, 86400000L, 10, notes.Add))
                    {
                        WordEntry hit;
                        if (store.TryGetWord("W:any", 0, out hit)) return "corrupt file produced an entry";
                        if (notes.Count == 0) return "corrupt file was not reported";
                        if (File.ReadAllText(path) != corrupt) return "corrupt file was rewritten";
                    }
                    if (File.ReadAllText(path) != corrupt) return "corrupt file changed on dispose";
                    return null;
                });

                Case(result, "offline/core_store_sm2/timing_log_async_fields", delegate
                {
                    var path = Path.Combine(root, "timing-async.jsonl");
                    const int count = 200;
                    using (var log = new TimingLog(path))
                    {
                        for (var i = 0; i < count; i++)
                        {
                            if (!log.Append(new TimingRecord
                            {
                                Ts = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc).AddSeconds(i),
                                Kind = "stale",
                                Text = "apple " + i,
                                Capture = i,
                                Ocr = i + 1,
                                Net = i + 2,
                                Decode = i + 3,
                                Render = i + 4,
                                Total = i + 5,
                                Chars = i + 6,
                                Ok = i % 2 == 0,
                                Source = "stale",
                                Error = i % 7 == 0 ? ErrorCode.Network : ErrorCode.None,
                                IsStale = i % 3 == 0,
                                RetryCount = i % 4
                            })) return "append failed at " + i;
                        }
                        log.Flush();
                    }

                    var lines = File.ReadAllLines(path);
                    if (lines.Length != count) return "lines=" + lines.Length + " expected=" + count;

                    var first = BenchJson.Parse(lines[0]) as IDictionary<string, object>;
                    if (first == null) return "line 0 is not a JSON object";
                    var fields = new[]
                    {
                        "ts", "kind", "text", "capture", "ocr", "net", "decode", "render", "total",
                        "chars", "ok", "source", "error", "stale", "retries"
                    };
                    foreach (var field in fields)
                        if (!first.ContainsKey(field)) return "missing jsonl field " + field;
                    if (!(first["stale"] is bool) || !(bool)first["stale"]) return "first line stale should be true";
                    if (!(first["ok"] is bool) || !(bool)first["ok"]) return "first line ok should be true";
                    if (Convert.ToInt32(first["retries"]) != 0) return "first line retries should be 0";
                    if (Convert.ToInt32(first["total"]) != 5) return "first line total should be 5";
                    if ((string)first["error"] != ErrorCode.Network.ToString()) return "error field is not the enum name";

                    var second = BenchJson.Parse(lines[1]) as IDictionary<string, object>;
                    if (second == null) return "line 1 is not a JSON object";
                    if (!(second["stale"] is bool) || (bool)second["stale"]) return "non-stale flag not persisted";
                    if (Convert.ToInt32(second["retries"]) != 1) return "non-stale retries wrong";

                    var third = BenchJson.Parse(lines[3]) as IDictionary<string, object>;
                    if (third == null) return "line 3 is not a JSON object";
                    if (!(third["stale"] is bool) || !(bool)third["stale"]) return "stale flag not persisted";
                    if (Convert.ToInt32(third["retries"]) != 3) return "retries field not persisted";

                    // Dispose drains records still queued and then refuses new ones.
                    var unsynced = Path.Combine(root, "timing-unsynced.jsonl");
                    var pending = new TimingLog(unsynced);
                    if (!pending.Append(new TimingRecord
                    {
                        Ts = DateTime.UtcNow, Kind = "bench", Text = "queued", Total = 1, Ok = true
                    })) return "append before dispose failed";
                    pending.Dispose();
                    if (File.ReadAllText(unsynced, Encoding.UTF8).IndexOf("\"queued\"", StringComparison.Ordinal) < 0)
                        return "dispose dropped a queued record";
                    if (pending.Append(new TimingRecord { Kind = "bench" })) return "append accepted after dispose";
                    return null;
                });
            }

            Case(result, "offline/core_store_sm2/lookup_coordinator", delegate
            {
                var wordProvider = new FakeWordProvider { DefaultDelayMs = 300 };
                var coordinator = new LookupCoordinator(wordProvider, new FakeSentenceProvider());
                var first = coordinator.LookupWordAsync("hello", CancellationToken.None);
                var second = coordinator.LookupWordAsync("hello", CancellationToken.None);
                var r1 = FixtureSuite.Sync(first);
                var r2 = FixtureSuite.Sync(second);
                if (wordProvider.Calls != 1) return "same-key merge calls=" + wordProvider.Calls;
                if (r1.Error != ErrorCode.None || r2.Error != ErrorCode.None) return "merge errors";

                var cached = FixtureSuite.Sync(coordinator.LookupWordAsync("HELLO", CancellationToken.None));
                if (cached.Source != "cache" || cached.NetMs != 0) return "cache hit source=" + cached.Source;

                var uncached = FixtureSuite.Sync(coordinator.LookupWordAsync("hello", CancellationToken.None, false));
                if (uncached.Source == "cache") return "useCache=false served cache";
                return null;
            });

            Case(result, "offline/core_store_sm2/coordinator_cancel_and_supersede", delegate
            {
                var wordProvider = new FakeWordProvider { DefaultDelayMs = 400 };
                var coordinator = new LookupCoordinator(wordProvider, new FakeSentenceProvider());

                using (var cts = new CancellationTokenSource(100))
                {
                    var survivorTask = coordinator.LookupWordAsync("hello", CancellationToken.None);
                    var cancelTask = coordinator.LookupWordAsync("hello", cts.Token);
                    var canceled = false;
                    try { FixtureSuite.Sync(cancelTask); }
                    catch (OperationCanceledException) { canceled = true; }
                    if (!canceled) return "single caller cancel did not throw";
                    var survivor = FixtureSuite.Sync(survivorTask);
                    if (survivor.Error != ErrorCode.None) return "sibling subscriber harmed: " + survivor.Error;
                }

                var coordinator2 = new LookupCoordinator(wordProvider, new FakeSentenceProvider());
                var slow = coordinator2.LookupWordAsync("hello", CancellationToken.None);
                Thread.Sleep(80);
                var fast = coordinator2.LookupWordAsync("world", CancellationToken.None);
                var superseded = false;
                try { FixtureSuite.Sync(slow); }
                catch (OperationCanceledException) { superseded = true; }
                if (!superseded) return "different key did not supersede";
                var fastResult = FixtureSuite.Sync(fast);
                if (fastResult.Error != ErrorCode.None || fastResult.Value.Word != "world") return "replacement failed";
                return null;
            });

            Case(result, "offline/core_store_sm2/coordinator_stale_fallback", delegate
            {
                const string text = "apple";
                var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(text));
                const string sentenceText = "The quick brown fox jumps.";
                var sentenceKey = TextRules.MakeCacheKey(true, TextRules.NormalizeSentenceKey(sentenceText));
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                using (var temp = new TempWorkspace())
                using (var store = new StaleCacheStore(
                    Path.Combine(temp.Create("stale"), "stale.json"), 86400000L, 10))
                {
                    store.PutWord(key, new WordEntry { Word = "apple", Definitions = new[] { "苹果" } }, nowMs);
                    store.PutSentence(sentenceKey, "敏捷的棕色狐狸跳了过去。", nowMs);

                    // Unreachable or unusable upstreams are rescued from the stale cache.
                    foreach (var error in new[]
                    {
                        ErrorCode.Network, ErrorCode.Timeout, ErrorCode.RateLimited,
                        ErrorCode.ServerError, ErrorCode.KeyPoisoned
                    })
                    {
                        var coordinator = new LookupCoordinator(
                            new FakeWordProvider { DefaultDelayMs = 0, Error = error },
                            new FakeSentenceProvider(), 4, store);
                        var rescued = FixtureSuite.Sync(coordinator.LookupWordAsync(text, CancellationToken.None));
                        if (rescued.Error != ErrorCode.None || !rescued.IsStale || rescued.Source != "stale")
                            return error + " did not fall back to stale (error=" + rescued.Error +
                                   " source=" + rescued.Source + ")";
                        if (rescued.Value == null || rescued.Value.Word != "apple" ||
                            rescued.Value.Definitions[0] != "苹果") return error + " stale value wrong";
                    }

                    // Misses and unparseable payloads must never be masked by old data.
                    foreach (var error in new[] { ErrorCode.NotFound, ErrorCode.Parse, ErrorCode.OcrEmpty })
                    {
                        var coordinator = new LookupCoordinator(
                            new FakeWordProvider { DefaultDelayMs = 0, Error = error },
                            new FakeSentenceProvider(), 4, store);
                        var kept = FixtureSuite.Sync(coordinator.LookupWordAsync(text, CancellationToken.None));
                        if (kept.Error != error) return error + " changed to " + kept.Error;
                        if (kept.IsStale || kept.Source == "stale") return error + " served a stale value";
                    }

                    var poisonedSentence = new LookupCoordinator(
                        new FakeWordProvider { DefaultDelayMs = 0 },
                        new FakeSentenceProvider { Error = ErrorCode.KeyPoisoned }, 4, store);
                    var staleSentence = FixtureSuite.Sync(
                        poisonedSentence.TranslateSentenceAsync(sentenceText, CancellationToken.None));
                    if (staleSentence.Error != ErrorCode.None || !staleSentence.IsStale ||
                        staleSentence.Source != "stale") return "sentence KeyPoisoned did not fall back to stale";
                    if (staleSentence.Value != "敏捷的棕色狐狸跳了过去。") return "sentence stale value wrong";

                    var missSentence = new LookupCoordinator(
                        new FakeWordProvider { DefaultDelayMs = 0 },
                        new FakeSentenceProvider { Error = ErrorCode.NotFound }, 4, store);
                    var sentenceMiss = FixtureSuite.Sync(
                        missSentence.TranslateSentenceAsync(sentenceText, CancellationToken.None));
                    if (sentenceMiss.Error != ErrorCode.NotFound || sentenceMiss.IsStale)
                        return "sentence NotFound was masked by stale";

                    // No cached key keeps the original error; a fresh success is never stale.
                    var missingEntry = FixtureSuite.Sync(new LookupCoordinator(
                        new FakeWordProvider { DefaultDelayMs = 0, Error = ErrorCode.Network },
                        new FakeSentenceProvider(), 4, store).LookupWordAsync("banana", CancellationToken.None));
                    if (missingEntry.Error != ErrorCode.Network || missingEntry.IsStale)
                        return "missing stale entry should keep the provider error";

                    var fresh = FixtureSuite.Sync(new LookupCoordinator(
                        new FakeWordProvider { DefaultDelayMs = 0 },
                        new FakeSentenceProvider(), 4, store).LookupWordAsync(text, CancellationToken.None));
                    if (fresh.Error != ErrorCode.None || fresh.IsStale || fresh.Source == "stale")
                        return "fresh success was marked stale";
                }
                return null;
            });

            Case(result, "offline/core_store_sm2/coordinator_stale_toggle", delegate
            {
                const string text = "apple";
                var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(text));
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                using (var temp = new TempWorkspace())
                using (var store = new StaleCacheStore(
                    Path.Combine(temp.Create("stale"), "stale.json"), 86400000L, 10))
                {
                    store.PutWord(key, new WordEntry { Word = "apple", Definitions = new[] { "苹果" } }, nowMs);
                    var failing = new FakeWordProvider { DefaultDelayMs = 0, Error = ErrorCode.Network };

                    var coordinator = new LookupCoordinator(failing, new FakeSentenceProvider(), 4, store);
                    coordinator.AllowStaleCache = false;
                    var blocked = FixtureSuite.Sync(coordinator.LookupWordAsync(text, CancellationToken.None));
                    if (blocked.Error != ErrorCode.Network || blocked.IsStale)
                        return "AllowStaleCache=false still served stale";

                    coordinator.AllowStaleCache = true;
                    var allowed = FixtureSuite.Sync(coordinator.LookupWordAsync(text, CancellationToken.None));
                    if (allowed.Error != ErrorCode.None || !allowed.IsStale)
                        return "AllowStaleCache=true did not serve stale";

                    // The constructor provider keeps the live setting in sync with AppSettings.
                    var flag = false;
                    var dynamicCoordinator = new LookupCoordinator(failing, new FakeSentenceProvider(), 4, store,
                        delegate { return flag; });
                    var dynamicBlocked = FixtureSuite.Sync(
                        dynamicCoordinator.LookupWordAsync(text, CancellationToken.None));
                    if (dynamicBlocked.Error != ErrorCode.Network || dynamicBlocked.IsStale)
                        return "allowStaleCache provider=false still served stale";

                    flag = true;
                    var dynamicAllowed = FixtureSuite.Sync(
                        dynamicCoordinator.LookupWordAsync(text, CancellationToken.None));
                    if (dynamicAllowed.Error != ErrorCode.None || !dynamicAllowed.IsStale)
                        return "allowStaleCache provider=true did not serve stale";
                }
                return null;
            });

            Case(result, "offline/core_store_sm2/lru_200", delegate
            {
                var wordProvider = new FakeWordProvider { DefaultDelayMs = 0 };
                var coordinator = new LookupCoordinator(wordProvider, new FakeSentenceProvider());
                for (var i = 1; i <= 201; i++)
                {
                    var r = FixtureSuite.Sync(coordinator.LookupWordAsync("w" + i, CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "lookup w" + i + " failed";
                }
                if (wordProvider.Calls != 201) return "calls=" + wordProvider.Calls;

                var evicted = FixtureSuite.Sync(coordinator.LookupWordAsync("w1", CancellationToken.None));
                if (wordProvider.Calls != 202) return "w1 still cached (LRU bound wrong)";
                if (evicted.Source == "cache") return "evicted entry served from cache";

                var kept = FixtureSuite.Sync(coordinator.LookupWordAsync("w201", CancellationToken.None));
                if (kept.Source != "cache" || wordProvider.Calls != 202) return "recent entry evicted";
                return null;
            });

            var failed = result.FailCount - failuresBefore;
            result.Check(failed == 0, "offline/core_store_sm2",
                "text rules, SM-2, quotas, atomic save, settings, stale cache TTL/eviction/corruption, " +
                "stale fallback matrix, timing log fields and coordinator verified",
                failed + " core/store checks failed");
        }

        // ---- 3. local OCR ----------------------------------------------------------------------

        private static void OcrLocal(BenchResult result, string corpusPath)
        {
            var id = "offline/ocr_local";
            var watch = Stopwatch.StartNew();
            var failuresBefore = result.FailCount;
            var checksBefore = result.Checks.Count;
            var language = "";
            try
            {
                var service = new WindowsOcrService();
                if (string.IsNullOrEmpty(service.CurrentLanguage))
                {
                    result.Skip(id, "no OCR language pack installed");
                    return;
                }
                language = service.CurrentLanguage;
                result.AddData(new Dictionary<string, object> { { "ocrLanguage", language } });

                if (corpusPath.Length > 0) OcrCorpusSample(result, service, corpusPath);

                // always verify word recognition and the end-of-line hyphen rule on a clean synthetic render
                OcrSynthetic(result, service, "fox",
                    "The quick brown fox jumps over the lazy dog.", "fox");
                OcrSynthetic(result, service, "hyphen",
                    "inter-\nnational cooperation", "international");
            }
            catch (Exception ex)
            {
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
                return;
            }
            watch.Stop();

            var added = result.Checks.Count - checksBefore;
            var failed = result.FailCount - failuresBefore;
            result.Check(failed == 0, id,
                added + " OCR checks passed (lang=" + language + ")",
                failed + "/" + added + " OCR checks failed (lang=" + language + ")",
                watch.Elapsed.TotalMilliseconds);
        }

        private static void OcrCorpusSample(BenchResult result, WindowsOcrService service, string corpusPath)
        {
            const string id = "offline/ocr_local/corpus";
            string truth = null;
            Bitmap image = null;
            try
            {
                var corpus = Corpus.Load(corpusPath);
                foreach (var sample in corpus.Items)
                {
                    if (string.IsNullOrEmpty(sample.Image) || !File.Exists(sample.Image)) continue;
                    var source = Images.Load(sample.Image);
                    image = Images.CropClamped(source, sample.Rect);
                    source.Dispose();
                    truth = TextRules.CleanOcrText(sample.Truth ?? "");
                    break;
                }
                if (image == null)
                {
                    result.Skip(id, "corpus has no usable image sample: " + corpusPath);
                    return;
                }

                var watch = Stopwatch.StartNew();
                var r = FixtureSuite.Sync(service.RecognizeAsync(image, CancellationToken.None));
                watch.Stop();
                if (r.Error != ErrorCode.None)
                {
                    result.Fail(id, "ocr error " + r.Error + " (language " + service.CurrentLanguage + ")");
                    return;
                }
                var cleaned = TextRules.CleanOcrText(r.Value ?? "");
                if (cleaned.Length == 0)
                {
                    result.Fail(id, "empty OCR text (truth: " + ProvidersCommand.Shorten(truth, 60) + ")");
                    return;
                }
                result.AddTable(new[] { "ocr", "truth", "recognized" }, new[] { "corpus", truth, cleaned });
                if (cleaned.IndexOf('\n') >= 0 || cleaned.IndexOf('\r') >= 0)
                {
                    result.Fail(id, "raw newlines survived CleanOcrText: " + ProvidersCommand.Shorten(cleaned, 100));
                    return;
                }
                result.Pass(id, "truth=" + ProvidersCommand.Shorten(truth, 50) +
                                " ocr=" + ProvidersCommand.Shorten(cleaned, 50),
                    watch.Elapsed.TotalMilliseconds);
            }
            finally
            {
                if (image != null) image.Dispose();
            }
        }

        private static void OcrSynthetic(BenchResult result, WindowsOcrService service, string name,
            string sample, string expected)
        {
            var id = "offline/ocr_local/synthetic_" + name;
            try
            {
                using (var image = SyntheticSamples.Render(sample))
                {
                    var watch = Stopwatch.StartNew();
                    var r = FixtureSuite.Sync(service.RecognizeAsync(image, CancellationToken.None));
                    watch.Stop();
                    if (r.Error != ErrorCode.None)
                    {
                        result.Fail(id, "ocr error " + r.Error);
                        return;
                    }
                    var cleaned = TextRules.CleanOcrText(r.Value ?? "");
                    var ok = cleaned.IndexOf(expected, StringComparison.OrdinalIgnoreCase) >= 0;
                    result.Check(ok, id,
                        "contains '" + expected + "': " + ProvidersCommand.Shorten(cleaned, 60),
                        "expected '" + expected + "' in OCR text: " + ProvidersCommand.Shorten(cleaned, 120),
                        watch.Elapsed.TotalMilliseconds);
                }
            }
            catch (Exception ex)
            {
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ---- 4. capture -------------------------------------------------------------------------

        private static void CaptureLocal(BenchResult result)
        {
            var id = "offline/capture_local";
            var watch = Stopwatch.StartNew();
            ScreenFrame frame = null;
            try
            {
                var bounds = VirtualScreenCapture.GetVirtualScreenBounds();
                var monitors = VirtualScreenCapture.GetMonitorCount();
                if (monitors < 1) { Fail(result, id, "monitor count " + monitors); return; }
                if (bounds.Width <= 0 || bounds.Height <= 0) { Fail(result, id, "virtual bounds " + bounds); return; }

                frame = VirtualScreenCapture.CaptureVirtualScreen();
                if (frame.Bitmap == null) { Fail(result, id, "bitmap null"); return; }
                if (frame.Bitmap.Width != bounds.Width || frame.Bitmap.Height != bounds.Height)
                    { Fail(result, id, "bitmap " + frame.Bitmap.Width + "x" + frame.Bitmap.Height + " != bounds"); return; }

                using (var outside = VirtualScreenCapture.CropPhysical(frame,
                    new Rectangle(bounds.X - 100000, bounds.Y, 10, 10)))
                {
                    if (outside != null) { Fail(result, id, "out-of-bounds crop was not null"); return; }
                }

                using (var partial = VirtualScreenCapture.CropPhysical(frame,
                    new Rectangle(bounds.X - 10, bounds.Y - 10, 60, 60)))
                {
                    if (partial == null) { Fail(result, id, "negative-coordinate crop returned null"); return; }
                    if (partial.Width != 50 || partial.Height != 50)
                        { Fail(result, id, "clamped size " + partial.Width + "x" + partial.Height); return; }
                }

                var normalized = VirtualScreenCapture.NormalizeRect(new Point(10, 10), new Point(4, 6));
                if (normalized.Width != 6 || normalized.Height != 4) { Fail(result, id, "normalize " + normalized); return; }

                var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
                var windowRect = VirtualScreenCapture.GetWindowRectAtPoint(center, IntPtr.Zero);
                if (windowRect.Width <= 0 || windowRect.Height <= 0)
                    { Fail(result, id, "window rect empty at " + center); return; }
                var workArea = VirtualScreenCapture.GetMonitorWorkAreaAtPoint(center);
                if (workArea.Width <= 0 || workArea.Height <= 0) { Fail(result, id, "work area empty"); return; }

                var dpi = Native.GetDpiForSystem();
                if (dpi == 0) { Fail(result, id, "DPI query returned 0"); return; }

                watch.Stop();
                result.Pass(id, "monitors=" + monitors + " bounds=" + bounds.Width + "x" + bounds.Height +
                                " dpi=" + dpi + " capture=" + frame.CaptureMs.ToString("0.0") + "ms",
                    watch.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex)
            {
                watch.Stop();
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (frame != null) frame.Dispose();
            }
        }

        private static void Fail(BenchResult result, string id, string detail)
        {
            result.Fail(id, detail);
        }

        // ---- 5. render probe ---------------------------------------------------------------------

        private static void RenderLocal(BenchResult result)
        {
            var id = "offline/render_probe";
            try
            {
                var probe = RenderProbe.Measure("The quick brown fox jumps over the lazy dog.");
                if (!probe.Painted) { Fail(result, id, "first OnPaint not observed"); return; }
                if (!probe.ForegroundUnchanged) { Fail(result, id, "probe stole the foreground window"); return; }
                result.Pass(id, "first paint " + probe.PaintMs.ToString("0.0") + "ms, foreground unchanged",
                    probe.PaintMs);
            }
            catch (Exception ex)
            {
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ---- 6. stats self-check -----------------------------------------------------------------

        private static void StatsSelfCheck(BenchResult result)
        {
            var id = "offline/stats_selfcheck";
            try
            {
                var ten = new double[10];
                for (var i = 0; i < 10; i++) ten[i] = i + 1;
                if (Stats.NearestRank(ten, 0.50) != 5) { Fail(result, id, "p50=" + Stats.NearestRank(ten, 0.50)); return; }
                if (Stats.NearestRank(ten, 0.95) != 10) { Fail(result, id, "p95=" + Stats.NearestRank(ten, 0.95)); return; }
                if (Stats.NearestRank(ten, 1.0) != 10) { Fail(result, id, "p100 wrong"); return; }
                if (Stats.NearestRank(new[] { 7.0 }, 0.95) != 7) { Fail(result, id, "single sample wrong"); return; }

                if (Stats.Levenshtein("kitten", "sitting") != 3) { Fail(result, id, "levenshtein kitten"); return; }
                if (Stats.Levenshtein("abc", "abc") != 0) { Fail(result, id, "levenshtein equal"); return; }
                if (Stats.Levenshtein("", "abc") != 3) { Fail(result, id, "levenshtein empty"); return; }
                if (Stats.Levenshtein("abc", "") != 3) { Fail(result, id, "levenshtein empty b"); return; }

                var cer = (double)Stats.Levenshtein("kitten", "sitting") / "sitting".Length;
                if (Math.Abs(cer - 3.0 / 7.0) > 0.0001) { Fail(result, id, "CER math"); return; }

                if (!TextMatch.WordOk("harbor", "Harbor.")) { Fail(result, id, "TextMatch word punctuation"); return; }
                if (TextMatch.WordOk("harbor", "hammer")) { Fail(result, id, "TextMatch accepted a different word"); return; }
                if (TextMatch.WordOk("anchor", "banker")) { Fail(result, id, "TextMatch accepted banker for anchor"); return; }
                if (!TextMatch.SentenceOk("the quick brown fox", "The quick brown fox.")) { Fail(result, id, "TextMatch sentence"); return; }
                if (TextMatch.SentenceOk("the quick brown fox", "hello world")) { Fail(result, id, "TextMatch accepted unrelated sentence"); return; }

                var p = Stats.Percentiles(new double[] { 10, 20, 30, 40 });
                if (!p.ContainsKey("p50") || Math.Abs((double)p["p50"] - 20) > 0.0001)
                    { Fail(result, id, "Percentiles p50"); return; }
                if (Math.Abs((double)p["max"] - 40) > 0.0001) { Fail(result, id, "Percentiles max"); return; }

                result.Pass(id, "nearest-rank, percentiles, Levenshtein/CER and TextMatch verified");
                return;
            }
            catch (Exception ex)
            {
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
                return;
            }
        }

        private static void Case(BenchResult result, string id, Func<string> body)
        {
            var watch = Stopwatch.StartNew();
            string failure;
            try
            {
                failure = body();
            }
            catch (Exception ex)
            {
                watch.Stop();
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
                return;
            }
            watch.Stop();
            if (failure == null) result.Pass(id, "ok", watch.Elapsed.TotalMilliseconds);
            else result.Fail(id, failure);
        }

        // ---- fakes ------------------------------------------------------------------------------

        private sealed class FakeWordProvider : ILookupProvider
        {
            private readonly object _gate = new object();
            public int Calls;
            public int DefaultDelayMs = 100;
            public ErrorCode Error = ErrorCode.None;

            public Task<LookupResult<WordEntry>> LookupAsync(string text, CancellationToken ct)
            {
                lock (_gate) Calls++;
                return Delay(DefaultDelayMs, text);
            }

            private async Task<LookupResult<WordEntry>> Delay(int ms, string text)
            {
                if (ms > 0) await Task.Delay(ms).ConfigureAwait(false);
                if (Error != ErrorCode.None)
                    return new LookupResult<WordEntry> { Error = Error, Source = "fake" };
                return new LookupResult<WordEntry>
                {
                    Error = ErrorCode.None,
                    Value = new WordEntry { Word = text, Definitions = new[] { "fake" } },
                    Source = "fake"
                };
            }
        }

        private sealed class FakeSentenceProvider : ISentenceProvider
        {
            public ErrorCode Error = ErrorCode.None;

            public Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
            {
                if (Error != ErrorCode.None)
                    return Task.FromResult(new LookupResult<string> { Error = Error, Source = "fake" });
                return Task.FromResult(new LookupResult<string>
                {
                    Error = ErrorCode.None,
                    Value = "译文",
                    Source = "fake"
                });
            }
        }
    }
}