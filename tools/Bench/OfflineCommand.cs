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
            PolicySuites(result);
            OcrLocal(result, args.Get("corpus", ""));
            Overlay(result);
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

        // ---- 2b. startup policy, toolbar sampling, routed lookup -----------------------------

        private static void PolicySuites(BenchResult result)
        {
            Suite(result, "offline/startup_policy", "startup policy", StartupPolicyChecks.Run);
            Suite(result, "offline/toolbar_sampling", "toolbar sampling", ToolbarSamplingChecks.Run);
            Suite(result, "offline/routed_lookup", "routed lookup", RoutedLookupChecks.Run);
            Suite(result, "offline/update_policy", "update policy", UpdateChecks.Run);
        }

        private static void Suite(BenchResult result, string id, string label, Action<BenchResult> run)
        {
            var failuresBefore = result.FailCount;
            var countBefore = result.Checks.Count;
            run(result);
            var added = result.Checks.Count - countBefore;
            var failed = result.FailCount - failuresBefore;
            result.Check(failed == 0, id,
                added + " " + label + " checks passed",
                failed + "/" + added + " " + label + " checks failed");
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
                    if (defaults.HotkeyModifiers != 1 || defaults.HotkeyVk != 90) return "defaults wrong";

                    defaults.DailyNewLimit = 37;
                    defaults.UsAudio = false;
                    defaults.OutfoxSearchUserId = "user-1";
                    defaults.TranslationProvider = "openai";
                    defaults.OpenAiBaseUrl = "https://api.example.com/v1";
                    defaults.OpenAiApiKey = "sk-test-123";
                    defaults.OpenAiModel = "deepseek-chat";
                    defaults.OpenAiTimeoutMs = 20000;
                    file.Save(defaults);

                    var loaded = new SettingsFile(path).Load();
                    if (loaded.DailyNewLimit != 37 || loaded.UsAudio || loaded.OutfoxSearchUserId != "user-1")
                        return "settings roundtrip failed";
                    if (loaded.TranslationProvider != "openai" || loaded.OpenAiBaseUrl != "https://api.example.com/v1" ||
                        loaded.OpenAiApiKey != "sk-test-123" || loaded.OpenAiModel != "deepseek-chat" ||
                        loaded.OpenAiTimeoutMs != 20000)
                        return "translation settings roundtrip failed";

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

                Case(result, "offline/core_store_sm2/review_schedule_preview", delegate
                {
                    foreach (var q in new[] { 1, 3, 5 })
                    {
                        var path = Path.Combine(root, "preview-" + q + ".json");
                        var store = new JsonStore(path);
                        store.Upsert(new VocabItem
                        {
                            Word = "preview" + q,
                            AddedAt = now.AddDays(-3),
                            Context = "ctx",
                            Phone = "phone",
                            Definitions = new[] { "def one", "def two" }
                        });

                        var before = store.Get("preview" + q);
                        var preview = ReviewSchedule.Preview(before, q, now);

                        // Purity: the source card and its Definitions array must be untouched.
                        if (before.Reps != 0 || before.Interval != 0 || before.Lapses != 0 ||
                            before.Due != before.AddedAt || before.HasBeenGraded)
                            return "q" + q + " Preview mutated its input";
                        if (before.Ease != 2.5) return "q" + q + " Preview changed the source ease";
                        if (before.Context != "ctx" || before.Phone != "phone")
                            return "q" + q + " Preview changed text fields";
                        if (before.Definitions.Length != 2 || before.Definitions[0] != "def one" ||
                            before.Definitions[1] != "def two")
                            return "q" + q + " Preview changed the source definitions";

                        preview.Definitions[0] = "changed";
                        if (before.Definitions[0] != "def one") return "q" + q + " Preview aliased Definitions";

                        var repeat = ReviewSchedule.Preview(before, q, now);
                        if (repeat.Reps != preview.Reps || repeat.Interval != preview.Interval ||
                            Math.Abs(repeat.Ease - preview.Ease) > 1e-9 || repeat.Lapses != preview.Lapses ||
                            repeat.Due != preview.Due)
                            return "q" + q + " Preview is not deterministic";

                        // The persisted grade must land on exactly the previewed schedule.
                        store.Grade("PREVIEW" + q, q, now);
                        var mismatch = SrsMismatch("q" + q, preview, store.Get("preview" + q));
                        if (mismatch != null) return "preview differs from Grade: " + mismatch;
                    }
                    return null;
                });

                Case(result, "offline/core_store_sm2/grade_and_save_quota_flag", delegate
                {
                    var path = Path.Combine(root, "grade-quota-flag.json");
                    var store = new JsonStore(path);
                    store.Upsert(new VocabItem { Word = "quota", AddedAt = now });

                    var first = store.GradeAndSave("QUOTA", 1, now, true);
                    if (first == null || first.Before == null || first.After == null || first.Usage == null)
                        return "first receipt is incomplete";
                    if (first.Before.Item.HasBeenGraded) return "first receipt before was already graded";
                    if (first.Usage.NewUsed != 1 || first.Usage.ReviewUsed != 0)
                        return "counting grade left new=" + first.Usage.NewUsed + " review=" + first.Usage.ReviewUsed;

                    int newUsed, reviewUsed;
                    store.GetDailyUsed(now, out newUsed, out reviewUsed);
                    if (newUsed != 1 || reviewUsed != 0)
                        return "counting grade daily new=" + newUsed + " review=" + reviewUsed;

                    var second = store.GradeAndSave("quota", 5, now, false);
                    var carried = SrsMismatch("second before", first.After, second.Before.Item);
                    if (carried != null) return "second receipt before is stale: " + carried;
                    if (second.Usage.NewUsed != 1 || second.Usage.ReviewUsed != 0)
                        return "no-quota grade changed receipt new=" + second.Usage.NewUsed +
                               " review=" + second.Usage.ReviewUsed;
                    store.GetDailyUsed(now, out newUsed, out reviewUsed);
                    if (newUsed != 1 || reviewUsed != 0)
                        return "no-quota grade changed daily new=" + newUsed + " review=" + reviewUsed;

                    var after = store.Get("quota");
                    if (after.Reps != 1 || after.Interval != 1 || Math.Abs(after.Ease - 2.06) > 1e-9 ||
                        after.Lapses != 1 || !after.HasBeenGraded)
                        return "no-quota grade did not update SRS: reps=" + after.Reps + " interval=" +
                               after.Interval + " ease=" + after.Ease + " lapses=" + after.Lapses;
                    if (after.Due != now.ToUniversalTime().AddDays(1))
                        return "no-quota grade did not set the next review";

                    if (!File.Exists(path)) return "grade did not persist";
                    foreach (var leftover in Directory.GetFiles(root, "*.tmp"))
                        return "temp file left behind: " + leftover;

                    var reloaded = new JsonStore(path);
                    reloaded.Load();
                    var persisted = SrsMismatch("reloaded", after, reloaded.Get("quota"));
                    if (persisted != null) return persisted;
                    reloaded.GetDailyUsed(now, out newUsed, out reviewUsed);
                    if (newUsed != 1 || reviewUsed != 0)
                        return "reloaded quota new=" + newUsed + " review=" + reviewUsed;
                    return null;
                });

                Case(result, "offline/core_store_sm2/restore_snapshot_semantics", delegate
                {
                    var path = Path.Combine(root, "restore-semantics.json");
                    var store = new JsonStore(path);
                    store.Upsert(new VocabItem
                    {
                        Word = "undo",
                        AddedAt = now.AddDays(-2),
                        Definitions = new[] { "old def" }
                    });
                    store.Save();

                    store.GradeAndSave("undo", 5, now, true);
                    var receipt = store.GradeAndSave("undo", 5, now, true);
                    int newUsed, reviewUsed;
                    store.GetDailyUsed(now, out newUsed, out reviewUsed);
                    if (newUsed != 1 || reviewUsed != 1)
                        return "setup counters new=" + newUsed + " review=" + reviewUsed;

                    store.Upsert(new VocabItem
                    {
                        Word = "UNDO",
                        Context = "newer ctx",
                        Phone = "newer phone",
                        Definitions = new[] { "new def a", "new def b" }
                    });
                    store.Upsert(new VocabItem { Word = "added-later", AddedAt = now });
                    store.Save();

                    store.RestoreSnapshot(receipt.Before);

                    var restored = store.Get("undo");
                    if (restored == null) return "restored word is missing";
                    var mismatch = SrsMismatch("restored", receipt.Before.Item, restored);
                    if (mismatch != null) return mismatch;
                    if (restored.Context != "newer ctx") return "restore dropped a newer context";
                    if (restored.Phone != "newer phone") return "restore dropped a newer phone";
                    if (restored.Definitions.Length != 2 || restored.Definitions[0] != "new def a" ||
                        restored.Definitions[1] != "new def b") return "restore dropped newer definitions";
                    if (store.Get("added-later") == null) return "restore dropped a word added after the snapshot";

                    store.GetDailyUsed(now, out newUsed, out reviewUsed);
                    if (newUsed != 1 || reviewUsed != 0)
                        return "restore left daily new=" + newUsed + " review=" + reviewUsed;
                    foreach (var leftover in Directory.GetFiles(root, "*.tmp"))
                        return "temp file left behind: " + leftover;

                    var reloaded = new JsonStore(path);
                    reloaded.Load();
                    mismatch = SrsMismatch("persisted", restored, reloaded.Get("undo"));
                    if (mismatch != null) return mismatch;
                    var persisted = reloaded.Get("undo");
                    if (persisted.Context != "newer ctx" || persisted.Phone != "newer phone" ||
                        persisted.Definitions.Length != 2) return "restore did not persist newer text fields";
                    if (reloaded.Get("added-later") == null) return "restore did not persist the later word";
                    reloaded.GetDailyUsed(now, out newUsed, out reviewUsed);
                    if (newUsed != 1 || reviewUsed != 0)
                        return "persisted quota new=" + newUsed + " review=" + reviewUsed;

                    // A failed save must leave the card, the later word and the counters as they were.
                    var altered = store.Get("undo");
                    altered.Reps = 42;
                    altered.Interval = 99;
                    altered.Ease = 1.5;
                    altered.Lapses = 7;
                    altered.Due = now.AddDays(30);
                    altered.HasBeenGraded = true;
                    var failing = new GradeSnapshot(altered, new DailyUsage("1999-01-01", 9, 9));

                    File.SetAttributes(path, FileAttributes.ReadOnly);
                    var threw = false;
                    try
                    {
                        store.RestoreSnapshot(failing);
                    }
                    catch (Exception)
                    {
                        threw = true;
                    }
                    finally
                    {
                        File.SetAttributes(path, FileAttributes.Normal);
                    }
                    if (!threw) return "restore to a read-only file did not throw";

                    var intact = store.Get("undo");
                    mismatch = SrsMismatch("rolled back", restored, intact);
                    if (mismatch != null) return "failed restore left partial changes: " + mismatch;
                    if (store.Get("added-later") == null) return "failed restore lost the later word";
                    store.GetDailyUsed(now, out newUsed, out reviewUsed);
                    if (newUsed != 1 || reviewUsed != 0)
                        return "failed restore left daily new=" + newUsed + " review=" + reviewUsed;
                    foreach (var leftover in Directory.GetFiles(root, "*.tmp"))
                        return "failed restore left a temp file: " + leftover;
                    return null;
                });

                Case(result, "offline/core_store_sm2/delete_and_save", delegate
                {
                    var path = Path.Combine(root, "delete-and-save.json");
                    var store = new JsonStore(path);
                    store.Upsert(new VocabItem { Word = "alpha", AddedAt = now });
                    store.Upsert(new VocabItem { Word = "beta", AddedAt = now });
                    store.Save();

                    if (!store.Delete("ALPHA")) return "Delete did not match case-insensitively";
                    if (store.Get("alpha") != null) return "Delete left the word in memory";
                    if (store.Delete("alpha")) return "Delete returned true for a missing word";
                    if (store.Delete(null)) return "Delete returned true for null";
                    if (store.Delete("   ")) return "Delete returned true for a blank word";

                    // Delete alone is memory-only; the file keeps alpha until a save.
                    var memoryOnly = new JsonStore(path);
                    memoryOnly.Load();
                    if (memoryOnly.Get("alpha") == null) return "Delete persisted without a save";

                    if (!store.DeleteAndSave("BETA")) return "DeleteAndSave did not match case-insensitively";
                    if (store.Get("beta") != null) return "DeleteAndSave left the word in memory";
                    if (store.DeleteAndSave("beta")) return "DeleteAndSave returned true for a missing word";

                    var reloaded = new JsonStore(path);
                    reloaded.Load();
                    if (reloaded.Count != 0) return "deletions were not persisted: count=" + reloaded.Count;
                    foreach (var leftover in Directory.GetFiles(root, "*.tmp"))
                        return "temp file left behind: " + leftover;

                    // A failed save rolls the in-memory deletion back.
                    var guardedPath = Path.Combine(root, "delete-rollback.json");
                    var guarded = new JsonStore(guardedPath);
                    guarded.Upsert(new VocabItem { Word = "gamma", AddedAt = now });
                    guarded.Save();
                    File.SetAttributes(guardedPath, FileAttributes.ReadOnly);
                    var threw = false;
                    try
                    {
                        guarded.DeleteAndSave("GAMMA");
                    }
                    catch (Exception)
                    {
                        threw = true;
                    }
                    finally
                    {
                        File.SetAttributes(guardedPath, FileAttributes.Normal);
                    }
                    if (!threw) return "DeleteAndSave on a read-only file did not throw";
                    if (guarded.Get("gamma") == null) return "failed DeleteAndSave lost the in-memory word";
                    var kept = new JsonStore(guardedPath);
                    kept.Load();
                    if (kept.Get("gamma") == null) return "failed DeleteAndSave removed the stored word";
                    return null;
                });

                Case(result, "offline/core_store_sm2/settings_new_keys", delegate
                {
                    var path = Path.Combine(root, "settings-new-keys.json");
                    var file = new SettingsFile(path);
                    var defaults = file.Load();
                    if (defaults.QuickHotkeyModifiers != 1 || defaults.QuickHotkeyVk != 81 ||
                        !defaults.ReviewAutoAudio || defaults.QuickLauncherX.HasValue ||
                        defaults.QuickLauncherY.HasValue)
                        return "missing-file defaults mod=" + defaults.QuickHotkeyModifiers + " vk=" +
                               defaults.QuickHotkeyVk + " autoAudio=" + defaults.ReviewAutoAudio +
                               " pos=" + defaults.QuickLauncherX + "," + defaults.QuickLauncherY;

                    defaults.QuickHotkeyModifiers = 3;
                    defaults.QuickHotkeyVk = 112;
                    defaults.ReviewAutoAudio = false;
                    defaults.QuickLauncherX = -420;
                    defaults.QuickLauncherY = 0;
                    file.Save(defaults);

                    var loaded = new SettingsFile(path).Load();
                    if (loaded.QuickHotkeyModifiers != 3 || loaded.QuickHotkeyVk != 112 ||
                        loaded.ReviewAutoAudio || loaded.QuickLauncherX != -420 || loaded.QuickLauncherY != 0)
                        return "roundtrip mod=" + loaded.QuickHotkeyModifiers + " vk=" +
                               loaded.QuickHotkeyVk + " autoAudio=" + loaded.ReviewAutoAudio +
                               " pos=" + loaded.QuickLauncherX + "," + loaded.QuickLauncherY;

                    // An explicit false and saved position survive a re-save and a second reload.
                    new SettingsFile(path).Save(loaded);
                    var again = new SettingsFile(path).Load();
                    if (again.ReviewAutoAudio) return "explicit false was lost on re-save";
                    if (again.QuickHotkeyModifiers != 3 || again.QuickHotkeyVk != 112)
                        return "quick hotkey lost on re-save";
                    if (again.QuickLauncherX != -420 || again.QuickLauncherY != 0)
                        return "quick launcher position lost on re-save";

                    File.WriteAllText(path, "{\"version\":1}", new UTF8Encoding(false));
                    var missing = new SettingsFile(path).Load();
                    if (missing.QuickHotkeyModifiers != 1 || missing.QuickHotkeyVk != 81 ||
                        !missing.ReviewAutoAudio || missing.QuickLauncherX.HasValue ||
                        missing.QuickLauncherY.HasValue) return "missing keys did not fall back";

                    File.WriteAllText(path,
                        "{\"version\":1,\"quickHotkeyModifiers\":null,\"quickHotkeyVk\":null," +
                        "\"reviewAutoAudio\":null,\"quickLauncherX\":null,\"quickLauncherY\":null}",
                        new UTF8Encoding(false));
                    var nulls = new SettingsFile(path).Load();
                    if (nulls.QuickHotkeyModifiers != 1 || nulls.QuickHotkeyVk != 81 ||
                        !nulls.ReviewAutoAudio || nulls.QuickLauncherX.HasValue ||
                        nulls.QuickLauncherY.HasValue) return "null keys did not fall back";

                    // Partial position (only X) is treated as unset so a half-edited file never jumps to (X, 0).
                    File.WriteAllText(path, "{\"version\":1,\"quickLauncherX\":120}", new UTF8Encoding(false));
                    var partial = new SettingsFile(path).Load();
                    if (partial.QuickLauncherX.HasValue || partial.QuickLauncherY.HasValue)
                        return "partial quickLauncherX should clear both coordinates";

                    // String-encoded values that Convert understands still load cleanly.
                    File.WriteAllText(path,
                        "{\"version\":1,\"quickHotkeyVk\":\"65\",\"reviewAutoAudio\":\"false\"}",
                        new UTF8Encoding(false));
                    var coerced = new SettingsFile(path).Load();
                    if (coerced.QuickHotkeyVk != 65) return "string vk did not load as 65";
                    if (coerced.ReviewAutoAudio) return "string 'false' did not load as false";

                    // A malformed value is rejected as a data error and the file is not rewritten.
                    var malformed = "{\"version\":1,\"quickHotkeyVk\":\"eighty-one\"}";
                    File.WriteAllText(path, malformed, new UTF8Encoding(false));
                    var threw = false;
                    try { new SettingsFile(path).Load(); }
                    catch (FormatException) { threw = true; }
                    catch (InvalidDataException) { threw = true; }
                    if (!threw) return "malformed quickHotkeyVk was accepted";
                    if (File.ReadAllText(path) != malformed) return "a failed load rewrote settings.json";
                    return null;
                });

                Case(result, "offline/core_store_sm2/timing_log_rotation", delegate
                {
                    var path = Path.Combine(root, "timing.jsonl");
                    var text = new string('x', 900);
                    var appended = 0;
                    using (var log = new TimingLog(path))
                    {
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
                        log.Flush();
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

                Case(result, "offline/core_store_sm2/file_cache_roundtrip", delegate
                {
                    var path = Path.Combine(root, "stale-roundtrip.json");
                    var stamp = DateTime.UtcNow;
                    var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey("apple"));
                    var sentenceKey = TextRules.MakeCacheKey(true, TextRules.NormalizeSentenceKey("The quick fox."));
                    using (var queue = new BenchSerialQueue("bench-file-cache-roundtrip"))
                    {
                        var cache = new FileLookupCache(path, queue.TryPost);
                        cache.Remember(key, new WordEntry
                        {
                            Word = "apple",
                            UsPhone = "ˈæpl",
                            Definitions = new[] { "苹果", "苹果树" },
                            Forms = new[] { new TextPair { Text = "复数", Meaning = "apples" } }
                        }, stamp);
                        cache.Remember(sentenceKey, "敏捷的棕色狐狸", stamp);
                        cache.Remember(key + "-null", (WordEntry)null, stamp);
                        cache.Remember(sentenceKey + "-empty", "", stamp);

                        var word = FixtureSuite.Sync(cache.ReadAsync<WordEntry>(key, stamp, CancellationToken.None));
                        if (word == null) return "word miss";
                        if (word.Word != "apple" || word.Definitions.Length != 2 || word.Definitions[1] != "苹果树")
                            return "word value changed";
                        if (word.Forms.Length != 1 || word.Forms[0].Meaning != "apples") return "word forms lost";

                        var sentence = FixtureSuite.Sync(cache.ReadAsync<string>(sentenceKey, stamp, CancellationToken.None));
                        if (sentence != "敏捷的棕色狐狸") return "sentence miss";

                        if (FixtureSuite.Sync(cache.ReadAsync<WordEntry>(key + "-null", stamp, CancellationToken.None)) != null)
                            return "null word was stored";
                        if (FixtureSuite.Sync(cache.ReadAsync<string>(sentenceKey + "-empty", stamp, CancellationToken.None)) != null)
                            return "empty sentence was stored";
                        if (FixtureSuite.Sync(cache.ReadAsync<string>(key, stamp, CancellationToken.None)) != null)
                            return "a word entry answered a string read";
                    }

                    // Dispose drained the writer, so a recreated cache reads what production would read.
                    using (var queue = new BenchSerialQueue("bench-file-cache-reload"))
                    {
                        var reloaded = new FileLookupCache(path, queue.TryPost);
                        var fromDisk = FixtureSuite.Sync(reloaded.ReadAsync<WordEntry>(key, stamp, CancellationToken.None));
                        if (fromDisk == null || fromDisk.Word != "apple" || fromDisk.Definitions[0] != "苹果")
                            return "word not persisted";
                        var sentenceFromDisk = FixtureSuite.Sync(
                            reloaded.ReadAsync<string>(sentenceKey, stamp, CancellationToken.None));
                        if (sentenceFromDisk != "敏捷的棕色狐狸") return "sentence not persisted";
                    }
                    return null;
                });

                Case(result, "offline/core_store_sm2/file_cache_ttl", delegate
                {
                    var path = Path.Combine(root, "stale-ttl.json");
                    var stored = DateTime.UtcNow.AddMinutes(-1);
                    var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey("ttl"));
                    var futureKey = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey("future"));
                    using (var queue = new BenchSerialQueue("bench-file-cache-ttl"))
                    {
                        var cache = new FileLookupCache(path, queue.TryPost);
                        cache.Remember(key, new WordEntry { Word = "ttl", Definitions = new[] { "x" } }, stored);
                        cache.Remember(futureKey, new WordEntry { Word = "future" }, DateTime.UtcNow.AddHours(1));

                        var inside = FixtureSuite.Sync(cache.ReadAsync<WordEntry>(key,
                            stored.AddMilliseconds(86399999), CancellationToken.None));
                        if (inside == null) return "an entry inside 24 h was rejected";
                        if (FixtureSuite.Sync(cache.ReadAsync<WordEntry>(key, stored.AddHours(24),
                                CancellationToken.None)) != null) return "the exact 24 h boundary was served";
                        if (FixtureSuite.Sync(cache.ReadAsync<WordEntry>(key, stored.AddHours(25),
                                CancellationToken.None)) != null) return "an expired entry was served";
                        if (FixtureSuite.Sync(cache.ReadAsync<WordEntry>(futureKey, DateTime.UtcNow,
                                CancellationToken.None)) != null) return "a future timestamp was served";
                    }

                    // Loading drops a future timestamp instead of resurrecting it later.
                    using (var queue = new BenchSerialQueue("bench-file-cache-ttl-reload"))
                    {
                        var reloaded = new FileLookupCache(path, queue.TryPost);
                        var kept = FixtureSuite.Sync(reloaded.ReadAsync<WordEntry>(key, stored.AddHours(23),
                            CancellationToken.None));
                        if (kept == null) return "a valid entry did not survive the reload";
                        if (FixtureSuite.Sync(reloaded.ReadAsync<WordEntry>(futureKey, stored.AddHours(2),
                                CancellationToken.None)) != null) return "a future entry survived the reload";
                    }
                    return null;
                });

                Case(result, "offline/core_store_sm2/file_cache_corrupt", delegate
                {
                    var path = Path.Combine(root, "stale-corrupt.json");
                    var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey("apple"));
                    using (var queue = new BenchSerialQueue("bench-file-cache-corrupt"))
                    {
                        File.WriteAllText(path, "{\"version\":1,\"entries\":", Encoding.UTF8);
                        var truncated = new FileLookupCache(path, queue.TryPost);
                        if (FixtureSuite.Sync(truncated.ReadAsync<WordEntry>(key, DateTime.UtcNow,
                                CancellationToken.None)) != null) return "truncated JSON returned a value";

                        File.WriteAllText(path, "{\"version\":99,\"entries\":{\"" + key + "\":{\"storedUtc\":\"" +
                                                  DateTime.UtcNow.ToString("O") + "\",\"value\":{\"Word\":\"apple\"}}}}",
                            Encoding.UTF8);
                        var versioned = new FileLookupCache(path, queue.TryPost);
                        if (FixtureSuite.Sync(versioned.ReadAsync<WordEntry>(key, DateTime.UtcNow,
                                CancellationToken.None)) != null) return "an unsupported version returned a value";
                    }
                    if (File.ReadAllText(path, Encoding.UTF8).IndexOf("\"version\":99", StringComparison.Ordinal) < 0)
                        return "a read rewrote the cache file";
                    return null;
                });

                Case(result, "offline/core_store_sm2/timing_log_fields", delegate
                {
                    var path = Path.Combine(root, "timing-fields.jsonl");
                    const int count = 200;
                    using (var log = new TimingLog(path))
                    {
                        for (var i = 0; i < count; i++)
                        {
                            if (!log.Append(new TimingRecord
                            {
                                Ts = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc).AddSeconds(i),
                                Kind = "lookup",
                                Text = "apple " + i,
                                Capture = i,
                                Ocr = i + 1,
                                Net = i + 2,
                                Decode = i + 3,
                                Render = i + 4,
                                Total = i + 5,
                                Chars = i + 6,
                                Ok = i % 2 == 0,
                                Source = i % 3 == 0 ? "stale" : "network",
                                Error = i % 7 == 0 ? ErrorCode.Network : ErrorCode.None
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
                        "chars", "ok", "source", "error"
                    };
                    foreach (var field in fields)
                        if (!first.ContainsKey(field)) return "missing jsonl field " + field;
                    // Staleness travels in source; the frozen record has no stale flag and no retry counter.
                    if (first.ContainsKey("stale")) return "TimingRecord still serializes a stale flag";
                    if (first.ContainsKey("retries")) return "TimingRecord still serializes retries";
                    if ((string)first["source"] != "stale") return "source field lost the stale marker";
                    if ((string)first["error"] != ErrorCode.Network.ToString()) return "error field is not the enum name";
                    if (Convert.ToInt32(first["total"]) != 5) return "first line total should be 5";

                    var second = BenchJson.Parse(lines[1]) as IDictionary<string, object>;
                    if (second == null) return "line 1 is not a JSON object";
                    if ((string)second["source"] == "stale") return "a fresh line carried a stale source";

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
                const string sentenceText = "The quick brown fox jumps.";
                var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(text));
                var sentenceKey = TextRules.MakeCacheKey(true, TextRules.NormalizeSentenceKey(sentenceText));

                using (var temp = new TempWorkspace())
                using (var queue = new BenchSerialQueue("bench-coordinator-stale"))
                {
                    var cache = new FileLookupCache(Path.Combine(temp.Create("stale"), "stale.json"), queue.TryPost);
                    cache.Remember(key, new WordEntry { Word = "apple", Definitions = new[] { "苹果" } }, DateTime.UtcNow);
                    cache.Remember(sentenceKey, "敏捷的棕色狐狸跳了过去。", DateTime.UtcNow);

                    // Unreachable or unusable upstreams are rescued from the stale cache.
                    foreach (var error in new[]
                    {
                        ErrorCode.Network, ErrorCode.Timeout, ErrorCode.RateLimited, ErrorCode.KeyPoisoned
                    })
                    {
                        var coordinator = new LookupCoordinator(
                            new FakeWordProvider { DefaultDelayMs = 0, Error = error },
                            new FakeSentenceProvider(), cache, 4);
                        var rescued = FixtureSuite.Sync(coordinator.LookupWordAsync(text, CancellationToken.None));
                        if (rescued.Error != ErrorCode.None || rescued.Source != "stale")
                            return error + " did not fall back to stale (error=" + rescued.Error +
                                   " source=" + rescued.Source + ")";
                        if (rescued.Value == null || rescued.Value.Word != "apple" ||
                            rescued.Value.Definitions[0] != "苹果") return error + " stale value wrong";
                    }

                    // Misses, unparseable payloads and definitive rejections are never masked by old data.
                    foreach (var error in new[]
                    {
                        ErrorCode.NotFound, ErrorCode.Parse, ErrorCode.OcrEmpty, ErrorCode.HttpRejected
                    })
                    {
                        var coordinator = new LookupCoordinator(
                            new FakeWordProvider { DefaultDelayMs = 0, Error = error },
                            new FakeSentenceProvider(), cache, 4);
                        var kept = FixtureSuite.Sync(coordinator.LookupWordAsync(text, CancellationToken.None));
                        if (kept.Error != error) return error + " changed to " + kept.Error;
                        if (kept.Source == "stale") return error + " served a stale value";
                    }

                    var poisonedSentence = new LookupCoordinator(
                        new FakeWordProvider { DefaultDelayMs = 0 },
                        new FakeSentenceProvider { Error = ErrorCode.KeyPoisoned }, cache, 4);
                    var staleSentence = FixtureSuite.Sync(
                        poisonedSentence.TranslateSentenceAsync(sentenceText, CancellationToken.None));
                    if (staleSentence.Error != ErrorCode.None || staleSentence.Source != "stale")
                        return "sentence KeyPoisoned did not fall back to stale";
                    if (staleSentence.Value != "敏捷的棕色狐狸跳了过去。") return "sentence stale value wrong";

                    var missSentence = new LookupCoordinator(
                        new FakeWordProvider { DefaultDelayMs = 0 },
                        new FakeSentenceProvider { Error = ErrorCode.NotFound }, cache, 4);
                    var sentenceMiss = FixtureSuite.Sync(
                        missSentence.TranslateSentenceAsync(sentenceText, CancellationToken.None));
                    if (sentenceMiss.Error != ErrorCode.NotFound || sentenceMiss.Source == "stale")
                        return "sentence NotFound was masked by stale";

                    // No cached key keeps the original error; a fresh success is never stale.
                    var missingEntry = FixtureSuite.Sync(new LookupCoordinator(
                        new FakeWordProvider { DefaultDelayMs = 0, Error = ErrorCode.Network },
                        new FakeSentenceProvider(), cache, 4).LookupWordAsync("banana", CancellationToken.None));
                    if (missingEntry.Error != ErrorCode.Network || missingEntry.Source == "stale")
                        return "a missing stale entry should keep the provider error";

                    var fresh = FixtureSuite.Sync(new LookupCoordinator(
                        new FakeWordProvider { DefaultDelayMs = 0 },
                        new FakeSentenceProvider(), cache, 4).LookupWordAsync(text, CancellationToken.None));
                    if (fresh.Error != ErrorCode.None || fresh.Source == "stale")
                        return "a fresh success was marked stale";
                }
                return null;
            });

            Case(result, "offline/core_store_sm2/coordinator_stale_toggle", delegate
            {
                const string text = "apple";
                var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(text));

                using (var temp = new TempWorkspace())
                using (var queue = new BenchSerialQueue("bench-coordinator-toggle"))
                {
                    var cache = new FileLookupCache(Path.Combine(temp.Create("stale"), "stale.json"), queue.TryPost);
                    cache.Remember(key, new WordEntry { Word = "apple", Definitions = new[] { "苹果" } },
                        DateTime.UtcNow);
                    var failing = new FakeWordProvider { DefaultDelayMs = 0, Error = ErrorCode.Network };

                    var coordinator = new LookupCoordinator(failing, new FakeSentenceProvider(), cache, 4);
                    coordinator.AllowStaleCache = false;
                    var blocked = FixtureSuite.Sync(coordinator.LookupWordAsync(text, CancellationToken.None));
                    if (blocked.Error != ErrorCode.Network || blocked.Source == "stale")
                        return "AllowStaleCache=false still served stale";

                    coordinator.AllowStaleCache = true;
                    var allowed = FixtureSuite.Sync(coordinator.LookupWordAsync(text, CancellationToken.None));
                    if (allowed.Error != ErrorCode.None || allowed.Source != "stale")
                        return "AllowStaleCache=true did not serve stale";
                }
                return null;
            });

            Case(result, "offline/core_store_sm2/coordinator_stale_not_in_lru", delegate
            {
                const string text = "apple";
                var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(text));

                using (var temp = new TempWorkspace())
                using (var queue = new BenchSerialQueue("bench-coordinator-lru"))
                {
                    var cache = new FileLookupCache(Path.Combine(temp.Create("stale"), "stale.json"), queue.TryPost);
                    cache.Remember(key, new WordEntry { Word = "apex", Definitions = new[] { "陈旧" } },
                        DateTime.UtcNow);

                    var provider = new FakeWordProvider { DefaultDelayMs = 0, Error = ErrorCode.Network };
                    var coordinator = new LookupCoordinator(provider, new FakeSentenceProvider(), cache, 4);
                    var rescued = FixtureSuite.Sync(coordinator.LookupWordAsync(text, CancellationToken.None));
                    if (rescued.Source != "stale") return "setup: stale was not served";
                    // One flight, one bounded 250 ms retry on Network: two provider calls so far.
                    if (provider.Calls != 2) return "stale serve took " + provider.Calls + " provider calls";

                    // The stale value must not sit in the LRU: recovery has to reach the provider again.
                    provider.Error = ErrorCode.None;
                    var recovered = FixtureSuite.Sync(coordinator.LookupWordAsync(text, CancellationToken.None));
                    if (recovered.Source == "cache") return "the stale result polluted the LRU";
                    if (recovered.Error != ErrorCode.None || recovered.Value.Word != text) return "recovery failed";
                    if (provider.Calls != 3) return "provider calls=" + provider.Calls + " expected 3";

                    var hit = FixtureSuite.Sync(coordinator.LookupWordAsync(text, CancellationToken.None));
                    if (hit.Source != "cache" || provider.Calls != 3) return "the fresh result was not cached";
                }
                return null;
            });

            Case(result, "offline/core_store_sm2/coordinator_mixed_use_cache", delegate
            {
                const string text = "apple";
                var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(text));

                using (var temp = new TempWorkspace())
                using (var queue = new BenchSerialQueue("bench-coordinator-mixed"))
                {
                    var cache = new FileLookupCache(Path.Combine(temp.Create("stale"), "stale.json"), queue.TryPost);
                    cache.Remember(key, new WordEntry { Word = "apple", Definitions = new[] { "苹果" } },
                        DateTime.UtcNow);

                    // Same-key single flight: one provider call, but useCache=false must not be rescued.
                    var failing = new FakeWordProvider { DefaultDelayMs = 300, Error = ErrorCode.Network };
                    var coordinator = new LookupCoordinator(failing, new FakeSentenceProvider(), cache, 4);
                    var withCache = coordinator.LookupWordAsync(text, CancellationToken.None, true);
                    var withoutCache = coordinator.LookupWordAsync(text, CancellationToken.None, false);
                    var stale = FixtureSuite.Sync(withCache);
                    var bypassed = FixtureSuite.Sync(withoutCache);
                    // Both subscribers share one flight; the flight's own retry is the only extra call.
                    if (failing.Calls != 2) return "coalesced calls=" + failing.Calls;
                    if (stale.Error != ErrorCode.None || stale.Source != "stale")
                        return "useCache=true subscriber got " + stale.Error + "/" + stale.Source;
                    if (bypassed.Error != ErrorCode.Network || bypassed.Source == "stale")
                        return "useCache=false subscriber was served stale";

                    // One subscriber canceling leaves its sibling alive and adds no request.
                    var delayed = new FakeWordProvider { DefaultDelayMs = 400 };
                    var second = new LookupCoordinator(delayed, new FakeSentenceProvider(), cache, 4);
                    var survivorTask = second.LookupWordAsync(text, CancellationToken.None, false);
                    using (var cts = new CancellationTokenSource(100))
                    {
                        var canceledTask = second.LookupWordAsync(text, cts.Token, false);
                        var canceled = false;
                        try { FixtureSuite.Sync(canceledTask); }
                        catch (OperationCanceledException) { canceled = true; }
                        if (!canceled) return "subscriber cancel did not throw";
                    }
                    var survivor = FixtureSuite.Sync(survivorTask);
                    if (survivor.Error != ErrorCode.None) return "sibling subscriber harmed: " + survivor.Error;
                    if (delayed.Calls != 1) return "cancel added a request: calls=" + delayed.Calls;
                }
                return null;
            });

            Case(result, "offline/core_store_sm2/coordinator_http_rejected", delegate
            {
                const string text = "apple";
                var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(text));

                using (var temp = new TempWorkspace())
                using (var queue = new BenchSerialQueue("bench-coordinator-rejected"))
                {
                    var cache = new FileLookupCache(Path.Combine(temp.Create("stale"), "stale.json"), queue.TryPost);
                    cache.Remember(key, new WordEntry { Word = "apple" }, DateTime.UtcNow);

                    // A definitive rejection is never retried and never masked by stale.
                    var provider = new FakeWordProvider { DefaultDelayMs = 0, Error = ErrorCode.HttpRejected };
                    var rejected = FixtureSuite.Sync(
                        new LookupCoordinator(provider, new FakeSentenceProvider(), cache, 4)
                            .LookupWordAsync(text, CancellationToken.None));
                    if (rejected.Error != ErrorCode.HttpRejected) return "HttpRejected changed to " + rejected.Error;
                    if (rejected.Source == "stale") return "HttpRejected served stale";
                    if (provider.Calls != 1) return "HttpRejected was retried: calls=" + provider.Calls;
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
                "text rules, SM-2, quotas, atomic save, settings, timing log fields, file cache ttl/persistence/" +
                "corruption, stale fallback matrix, mixed useCache single-flight and coordinator verified; " +
                "review preview purity, no-quota grade, snapshot restore/rollback, delete and new settings keys verified",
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

        // ---- 4. overlay -------------------------------------------------------------------------

        private static void Overlay(BenchResult result)
        {
            var failuresBefore = result.FailCount;
            var countBefore = result.Checks.Count;
            OverlayChecks.Run(result, "offline/overlay");
            var added = result.Checks.Count - countBefore;
            var failed = result.FailCount - failuresBefore;
            result.Check(failed == 0, "offline/overlay",
                added + " overlay checks passed",
                failed + "/" + added + " overlay checks failed");
        }

        // ---- 5. capture -------------------------------------------------------------------------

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

                // Scan a grid instead of the exact screen centre: on a multi-monitor desktop the
                // centre can land on the seam between two monitors, where no window exists.
                Point center = Point.Empty;
                var probed = new List<string>();
                var found = false;
                foreach (var fx in new[] { 0.5, 0.25, 0.75, 0.1, 0.9 })
                {
                    foreach (var fy in new[] { 0.5, 0.25, 0.75, 0.1, 0.9 })
                    {
                        var point = new Point(bounds.X + (int)(bounds.Width * fx),
                            bounds.Y + (int)(bounds.Height * fy));
                        probed.Add(point.X + "x" + point.Y);
                        var candidate = VirtualScreenCapture.GetWindowRectAtPoint(point, IntPtr.Zero);
                        if (candidate.Width <= 0 || candidate.Height <= 0) continue;
                        center = point;
                        found = true;
                        break;
                    }
                    if (found) break;
                }
                if (!found) { Fail(result, id, "no window under " + string.Join(",", probed)); return; }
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

        // ---- 6. render probe ---------------------------------------------------------------------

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

        // ---- 7. stats self-check -----------------------------------------------------------------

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

        internal static void Case(BenchResult result, string id, Func<string> body)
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

        private static string SrsMismatch(string label, VocabItem expected, VocabItem actual)
        {
            if (expected == null) return label + ": expected card missing";
            if (actual == null) return label + ": card missing";
            if (actual.Reps != expected.Reps) return label + ": reps " + actual.Reps + " != " + expected.Reps;
            if (actual.Interval != expected.Interval)
                return label + ": interval " + actual.Interval + " != " + expected.Interval;
            if (Math.Abs(actual.Ease - expected.Ease) > 1e-9)
                return label + ": ease " + actual.Ease + " != " + expected.Ease;
            if (actual.Lapses != expected.Lapses)
                return label + ": lapses " + actual.Lapses + " != " + expected.Lapses;
            if (actual.Due != expected.Due)
                return label + ": next review " + actual.Due + " != " + expected.Due;
            if (actual.HasBeenGraded != expected.HasBeenGraded)
                return label + ": hasBeenGraded " + actual.HasBeenGraded + " != " + expected.HasBeenGraded;
            return null;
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
                return Delay(DefaultDelayMs, text, ct);
            }

            private async Task<LookupResult<WordEntry>> Delay(int ms, string text, CancellationToken ct)
            {
                if (ms > 0) await Task.Delay(ms, ct).ConfigureAwait(false);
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