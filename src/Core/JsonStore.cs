using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace ScreenDict.Core
{
    public sealed class JsonStore : IStore
    {
        private const int SchemaVersion = 1;
        private const string TimeFormat = "o";
        private const string DayFormat = "yyyy-MM-dd";

        private readonly object _gate = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly List<VocabItem> _items = new List<VocabItem>();
        private readonly Dictionary<string, VocabItem> _index =
            new Dictionary<string, VocabItem>(StringComparer.Ordinal);

        private string _dailyDay = "";
        private int _dailyNew;
        private int _dailyReview;

        public JsonStore()
            : this(DefaultPath(), 100, 100)
        {
        }

        public JsonStore(string filePath, int dailyNewLimit = 100, int dailyReviewLimit = 100)
        {
            if (string.IsNullOrEmpty(filePath)) throw new ArgumentException("filePath is required.", "filePath");
            FilePath = Path.GetFullPath(filePath);
            DailyNewLimit = dailyNewLimit;
            DailyReviewLimit = dailyReviewLimit;
        }

        public string FilePath { get; private set; }

        public int DailyNewLimit { get; private set; }

        public int DailyReviewLimit { get; private set; }

        public int Count
        {
            get { lock (_gate) { return _items.Count; } }
        }

        private static string DefaultPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "screendict",
                "vocab.json");
        }

        public void Load()
        {
            lock (_gate)
            {
                var items = new List<VocabItem>();
                var index = new Dictionary<string, VocabItem>(StringComparer.Ordinal);
                var day = "";
                var newUsed = 0;
                var reviewUsed = 0;

                if (File.Exists(FilePath))
                {
                    var text = File.ReadAllText(FilePath);
                    var root = ParseRoot(text);

                    object dailyValue;
                    if (root.TryGetValue("daily", out dailyValue) && dailyValue != null)
                    {
                        var daily = dailyValue as Dictionary<string, object>;
                        if (daily == null)
                            throw new InvalidDataException("vocab.json 'daily' must be an object.");

                        day = ReadDailyDay(daily);
                        newUsed = ReadDailyCounter(daily, "new");
                        reviewUsed = ReadDailyCounter(daily, "review");
                    }

                    foreach (var raw in JsonValues.RequireObjectArray(root, "words", "vocab.json 'words' must be an array."))
                    {
                        var node = raw as Dictionary<string, object>;
                        if (node == null)
                            throw new InvalidDataException("vocab.json contains a non-object word entry.");

                        VocabItem item;
                        try
                        {
                            item = ParseItem(node);
                        }
                        catch (InvalidDataException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            throw new InvalidDataException("vocab.json contains a malformed word entry.", ex);
                        }

                        var key = TextRules.NormalizeWordKey(item.Word);
                        if (index.ContainsKey(key)) continue;
                        index[key] = item;
                        items.Add(item);
                    }
                }

                _items.Clear();
                _items.AddRange(items);
                _index.Clear();
                foreach (var pair in index) _index[pair.Key] = pair.Value;
                _dailyDay = day;
                _dailyNew = newUsed;
                _dailyReview = reviewUsed;
            }
        }

        public void Save()
        {
            lock (_gate)
            {
                SaveCore();
            }
        }

        public void Upsert(VocabItem item)
        {
            lock (_gate)
            {
                UpsertCore(item);
            }
        }

        public void UpsertAndSave(VocabItem item)
        {
            lock (_gate)
            {
                var snapshot = TakeSnapshot();
                try
                {
                    UpsertCore(item);
                    SaveCore();
                }
                catch
                {
                    Restore(snapshot);
                    throw;
                }
            }
        }

        public bool Delete(string word)
        {
            lock (_gate)
            {
                var key = TextRules.NormalizeWordKey(word);
                VocabItem item;
                if (key.Length == 0 || !_index.TryGetValue(key, out item)) return false;

                _index.Remove(key);
                _items.Remove(item);
                return true;
            }
        }

        public bool DeleteAndSave(string word)
        {
            lock (_gate)
            {
                var key = TextRules.NormalizeWordKey(word);
                VocabItem item;
                if (key.Length == 0 || !_index.TryGetValue(key, out item)) return false;

                var snapshot = TakeSnapshot();
                try
                {
                    _index.Remove(key);
                    _items.Remove(item);
                    SaveCore();
                }
                catch
                {
                    Restore(snapshot);
                    throw;
                }
                return true;
            }
        }

        public VocabItem Get(string word)
        {
            var key = TextRules.NormalizeWordKey(word);
            if (key.Length == 0) return null;
            lock (_gate)
            {
                VocabItem item;
                return _index.TryGetValue(key, out item) ? VocabClone.Clone(item) : null;
            }
        }

        public VocabItem[] All()
        {
            lock (_gate)
            {
                var result = new VocabItem[_items.Count];
                for (var i = 0; i < _items.Count; i++) result[i] = VocabClone.Clone(_items[i]);
                return result;
            }
        }

        public void GetDailyUsed(DateTime now, out int newUsed, out int reviewUsed)
        {
            lock (_gate)
            {
                EnsureDay(now);
                newUsed = _dailyNew;
                reviewUsed = _dailyReview;
            }
        }

        public int CountDue(DateTime now)
        {
            lock (_gate)
            {
                var nowUtc = now.ToUniversalTime();
                var count = 0;
                foreach (var item in _items)
                {
                    if (item.Due <= nowUtc) count++;
                }
                return count;
            }
        }

        public VocabItem[] Due(DateTime now, int limit)
        {
            lock (_gate)
            {
                if (limit <= 0) return new VocabItem[0];

                EnsureDay(now);
                var nowUtc = now.ToUniversalTime();
                var due = new List<VocabItem>();
                foreach (var item in _items)
                {
                    if (item.Due <= nowUtc) due.Add(item);
                }

                due.Sort(delegate(VocabItem a, VocabItem b)
                {
                    var byDue = a.Due.CompareTo(b.Due);
                    return byDue != 0 ? byDue : string.CompareOrdinal(a.Word ?? "", b.Word ?? "");
                });

                var newLeft = DailyNewLimit - _dailyNew;
                var reviewLeft = DailyReviewLimit - _dailyReview;
                var result = new List<VocabItem>();

                foreach (var item in due)
                {
                    if (item.HasBeenGraded)
                    {
                        if (reviewLeft <= 0) continue;
                        reviewLeft--;
                    }
                    else
                    {
                        if (newLeft <= 0) continue;
                        newLeft--;
                    }

                    result.Add(VocabClone.Clone(item));
                    if (result.Count >= limit) break;
                }

                return result.ToArray();
            }
        }

        public void Grade(string word, int q, DateTime now)
        {
            lock (_gate)
            {
                GradeCore(word, q, now, true);
            }
        }

        public void GradeAndSave(string word, int q, DateTime now)
        {
            GradeAndSave(word, q, now, true);
        }

        public GradeReceipt GradeAndSave(string word, int q, DateTime now, bool countQuota)
        {
            lock (_gate)
            {
                var snapshot = TakeSnapshot();
                try
                {
                    var receipt = GradeCore(word, q, now, countQuota);
                    SaveCore();
                    return receipt;
                }
                catch
                {
                    Restore(snapshot);
                    throw;
                }
            }
        }

        public void RestoreSnapshot(GradeSnapshot snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException("snapshot");
            if (snapshot.Item == null) throw new ArgumentNullException("snapshot", "Snapshot item is required.");
            if (snapshot.Usage == null) throw new ArgumentNullException("snapshot", "Snapshot usage is required.");

            lock (_gate)
            {
                var key = TextRules.NormalizeWordKey(snapshot.Item.Word);
                VocabItem item;
                if (key.Length == 0 || !_index.TryGetValue(key, out item))
                    throw new KeyNotFoundException("Word not found: " + (snapshot.Item.Word ?? ""));

                var undo = TakeSnapshot();
                try
                {
                    // Only the SRS fields are reverted; newer context, phone or definitions stay.
                    var source = snapshot.Item;
                    item.Ease = source.Ease;
                    item.Interval = source.Interval;
                    item.Due = source.Due;
                    item.Reps = source.Reps;
                    item.Lapses = source.Lapses;
                    item.HasBeenGraded = source.HasBeenGraded;

                    _dailyDay = snapshot.Usage.Day ?? "";
                    _dailyNew = snapshot.Usage.NewUsed;
                    _dailyReview = snapshot.Usage.ReviewUsed;
                    SaveCore();
                }
                catch
                {
                    Restore(undo);
                    throw;
                }
            }
        }

        private Dictionary<string, object> ParseRoot(string text)
        {
            Dictionary<string, object> root;
            try
            {
                root = _json.DeserializeObject(text) as Dictionary<string, object>;
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("vocab.json is not valid JSON.", ex);
            }

            if (root == null) throw new InvalidDataException("vocab.json root must be an object.");

            object version;
            if (!root.TryGetValue("version", out version) || !(version is int) || (int)version != SchemaVersion)
                throw new InvalidDataException("Unsupported vocab.json version.");
            return root;
        }

        private static string ReadDailyDay(Dictionary<string, object> daily)
        {
            object value;
            if (!daily.TryGetValue("day", out value) || value == null) return "";

            var text = value as string;
            if (text == null || (text.Length > 0 && !IsDayString(text)))
                throw new InvalidDataException("vocab.json 'daily.day' must be a yyyy-MM-dd date string.");
            return text;
        }

        private static bool IsDayString(string text)
        {
            DateTime parsed;
            return DateTime.TryParseExact(text, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed);
        }

        private static int ReadDailyCounter(Dictionary<string, object> daily, string key)
        {
            object value;
            if (!daily.TryGetValue(key, out value) || value == null) return 0;
            if (!(value is int))
                throw new InvalidDataException("vocab.json 'daily." + key + "' must be a non-negative integer.");

            var number = (int)value;
            if (number < 0)
                throw new InvalidDataException("vocab.json 'daily." + key + "' must be a non-negative integer.");
            return number;
        }

        private static string[] ParseDefinitions(Dictionary<string, object> node)
        {
            var values = JsonValues.OptionalObjectArray(node, "defs", "vocab.json 'defs' must be an array.");
            if (values == null) return new string[0];

            var result = new string[values.Length];
            for (var i = 0; i < values.Length; i++)
            {
                if (values[i] != null && !(values[i] is string))
                    throw new InvalidDataException("vocab.json 'defs' entries must be strings.");
                result[i] = (string)values[i] ?? "";
            }
            return result;
        }

        private static VocabItem ParseItem(Dictionary<string, object> node)
        {
            object wordValue;
            if (!node.TryGetValue("w", out wordValue) || !(wordValue is string))
                throw new InvalidDataException("vocab.json contains a word entry without 'w'.");
            var word = (string)wordValue;
            if (word.Length == 0)
                throw new InvalidDataException("vocab.json contains a word entry without 'w'.");

            var addedAt = ReadOptionalDate(node, "addedAt", DateTime.UtcNow);
            var reps = ReadOptionalCount(node, "reps");
            var lapses = ReadOptionalCount(node, "lapses");
            return new VocabItem
            {
                Word = word,
                Phone = ReadOptionalString(node, "phone"),
                Definitions = ParseDefinitions(node),
                Context = ReadOptionalString(node, "ctx"),
                AddedAt = addedAt,
                Ease = ReadOptionalEase(node),
                Interval = ReadOptionalCount(node, "interval"),
                Due = ReadOptionalDate(node, "due", addedAt),
                Reps = reps,
                Lapses = lapses,
                HasBeenGraded = ReadOptionalBool(node, "hasBeenGraded", reps > 0 || lapses > 0)
            };
        }

        private static string ReadOptionalString(Dictionary<string, object> node, string key)
        {
            object value;
            if (!node.TryGetValue(key, out value) || value == null) return "";

            var text = value as string;
            if (text == null)
                throw new InvalidDataException("vocab.json '" + key + "' must be a string.");
            return text;
        }

        private static DateTime ReadOptionalDate(Dictionary<string, object> node, string key, DateTime fallback)
        {
            object value;
            if (!node.TryGetValue(key, out value) || value == null) return fallback;

            var text = value as string;
            DateTime parsed;
            if (text == null || !DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsed))
                throw new InvalidDataException("vocab.json '" + key + "' must be a valid timestamp string.");

            if (parsed.Kind == DateTimeKind.Utc) return parsed;
            if (parsed.Kind == DateTimeKind.Unspecified) return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            return parsed.ToUniversalTime();
        }

        private static double ReadOptionalEase(Dictionary<string, object> node)
        {
            object value;
            if (!node.TryGetValue("ease", out value) || value == null) return 2.5;

            double ease;
            if (value is int) ease = (int)value;
            else if (value is long) ease = (long)value;
            else if (value is double) ease = (double)value;
            else if (value is decimal) ease = (double)(decimal)value;
            else throw new InvalidDataException("vocab.json 'ease' must be a finite number >= 1.3.");

            if (double.IsNaN(ease) || double.IsInfinity(ease) || ease < 1.3)
                throw new InvalidDataException("vocab.json 'ease' must be a finite number >= 1.3.");
            return ease;
        }

        private static int ReadOptionalCount(Dictionary<string, object> node, string key)
        {
            object value;
            if (!node.TryGetValue(key, out value) || value == null) return 0;

            if (value is int)
            {
                var number = (int)value;
                if (number >= 0) return number;
            }
            else if (value is long)
            {
                var wide = (long)value;
                if (wide >= 0 && wide <= int.MaxValue) return (int)wide;
            }

            throw new InvalidDataException("vocab.json '" + key + "' must be a non-negative integer.");
        }

        private static bool ReadOptionalBool(Dictionary<string, object> node, string key, bool fallback)
        {
            object value;
            if (!node.TryGetValue(key, out value) || value == null) return fallback;

            if (value is bool) return (bool)value;
            throw new InvalidDataException("vocab.json '" + key + "' must be a boolean.");
        }

        private void UpsertCore(VocabItem item)
        {
            if (item == null) throw new ArgumentNullException("item");

            var key = TextRules.NormalizeWordKey(item.Word);
            if (key.Length == 0) throw new ArgumentException("Word must not be empty.", "item");

            VocabItem existing;
            if (_index.TryGetValue(key, out existing))
            {
                if (!string.IsNullOrEmpty(item.Context)) existing.Context = item.Context;
                if (!string.IsNullOrEmpty(item.Phone)) existing.Phone = item.Phone;
                if (item.Definitions != null && item.Definitions.Length > 0)
                    existing.Definitions = (string[])item.Definitions.Clone();
                return;
            }

            var addedAt = item.AddedAt == default(DateTime) ? DateTime.UtcNow : item.AddedAt.ToUniversalTime();
            var card = new VocabItem
            {
                Word = item.Word.Trim(),
                Phone = item.Phone ?? "",
                Definitions = item.Definitions == null ? new string[0] : (string[])item.Definitions.Clone(),
                Context = item.Context ?? "",
                AddedAt = addedAt,
                Due = addedAt,
                Ease = 2.5,
                Interval = 0,
                Reps = 0,
                Lapses = 0,
                HasBeenGraded = false
            };

            _items.Add(card);
            _index[key] = card;
        }

        private GradeReceipt GradeCore(string word, int q, DateTime now, bool countQuota)
        {
            if (q != 1 && q != 3 && q != 5)
                throw new ArgumentOutOfRangeException("q", q, "Grade must be 1, 3 or 5.");

            var key = TextRules.NormalizeWordKey(word);
            VocabItem item;
            if (key.Length == 0 || !_index.TryGetValue(key, out item))
                throw new KeyNotFoundException("Word not found: " + (word ?? ""));

            var beforeUsage = new DailyUsage(_dailyDay, _dailyNew, _dailyReview);
            var beforeItem = VocabClone.Clone(item);

            var after = ReviewSchedule.Preview(item, q, now);
            item.Ease = after.Ease;
            item.Interval = after.Interval;
            item.Due = after.Due;
            item.Reps = after.Reps;
            item.Lapses = after.Lapses;
            item.HasBeenGraded = after.HasBeenGraded;

            EnsureDay(now);
            if (countQuota)
            {
                if (beforeItem.HasBeenGraded) _dailyReview++;
                else _dailyNew++;
            }

            return new GradeReceipt(
                new GradeSnapshot(beforeItem, beforeUsage),
                VocabClone.Clone(item),
                new DailyUsage(_dailyDay, _dailyNew, _dailyReview));
        }

        private void EnsureDay(DateTime now)
        {
            var day = now.ToLocalTime().ToString(DayFormat, CultureInfo.InvariantCulture);
            if (string.Equals(_dailyDay, day, StringComparison.Ordinal)) return;
            _dailyDay = day;
            _dailyNew = 0;
            _dailyReview = 0;
        }

        private void SaveCore()
        {
            AtomicTextFile.Write(FilePath, Serialize());
        }

        private string Serialize()
        {
            var words = new object[_items.Count];
            for (var i = 0; i < _items.Count; i++) words[i] = ToWordObject(_items[i]);

            var daily = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "day", _dailyDay },
                { "new", _dailyNew },
                { "review", _dailyReview }
            };

            var root = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "version", SchemaVersion },
                { "daily", daily },
                { "words", words }
            };
            return _json.Serialize(root);
        }

        private static Dictionary<string, object> ToWordObject(VocabItem item)
        {
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "w", item.Word ?? "" },
                { "phone", item.Phone ?? "" },
                { "defs", (item.Definitions ?? new string[0]).Clone() },
                { "ctx", item.Context ?? "" },
                { "addedAt", FormatUtc(item.AddedAt) },
                { "ease", item.Ease },
                { "interval", item.Interval },
                { "due", FormatUtc(item.Due) },
                { "reps", item.Reps },
                { "lapses", item.Lapses },
                { "hasBeenGraded", item.HasBeenGraded }
            };
        }

        private static string FormatUtc(DateTime value)
        {
            return value.ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture);
        }

        private StateSnapshot TakeSnapshot()
        {
            var items = new VocabItem[_items.Count];
            for (var i = 0; i < _items.Count; i++) items[i] = VocabClone.Clone(_items[i]);
            return new StateSnapshot
            {
                Items = items,
                DailyDay = _dailyDay,
                DailyNew = _dailyNew,
                DailyReview = _dailyReview
            };
        }

        private void Restore(StateSnapshot snapshot)
        {
            _items.Clear();
            _index.Clear();
            foreach (var item in snapshot.Items)
            {
                _items.Add(item);
                _index[TextRules.NormalizeWordKey(item.Word)] = item;
            }
            _dailyDay = snapshot.DailyDay;
            _dailyNew = snapshot.DailyNew;
            _dailyReview = snapshot.DailyReview;
        }

        private sealed class StateSnapshot
        {
            public VocabItem[] Items;
            public string DailyDay;
            public int DailyNew;
            public int DailyReview;
        }
    }

    internal static class AtomicTextFile
    {
        public static void Write(string path, string text)
        {
            var fullPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(text);
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(fullPath)) File.Replace(tempPath, fullPath, null);
                else File.Move(tempPath, fullPath);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                }
                throw;
            }
        }
    }

    internal static class JsonValues
    {
        public static string GetString(Dictionary<string, object> node, string key)
        {
            object value;
            if (node == null || !node.TryGetValue(key, out value) || value == null) return "";
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        }

        public static int GetInt(Dictionary<string, object> node, string key, int fallback)
        {
            object value;
            if (node == null || !node.TryGetValue(key, out value) || value == null) return fallback;
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        public static int? GetNullableInt(Dictionary<string, object> node, string key)
        {
            object value;
            if (node == null || !node.TryGetValue(key, out value) || value == null) return null;
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        public static double GetDouble(Dictionary<string, object> node, string key, double fallback)
        {
            object value;
            if (node == null || !node.TryGetValue(key, out value) || value == null) return fallback;
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        public static bool GetBool(Dictionary<string, object> node, string key, bool fallback)
        {
            object value;
            if (node == null || !node.TryGetValue(key, out value) || value == null) return fallback;
            return Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        }

        public static DateTime GetDate(Dictionary<string, object> node, string key, DateTime fallback)
        {
            var text = GetString(node, key);
            if (text.Length == 0) return fallback;

            DateTime parsed;
            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsed))
                throw new InvalidDataException("Invalid timestamp for '" + key + "'.");

            if (parsed.Kind == DateTimeKind.Utc) return parsed;
            if (parsed.Kind == DateTimeKind.Unspecified) return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            return parsed.ToUniversalTime();
        }

        public static object[] RequireObjectArray(Dictionary<string, object> node, string key, string message)
        {
            object value;
            if (node == null || !node.TryGetValue(key, out value) || !(value is object[]))
                throw new InvalidDataException(message);
            return (object[])value;
        }

        public static object[] OptionalObjectArray(Dictionary<string, object> node, string key, string message)
        {
            object value;
            if (node == null || !node.TryGetValue(key, out value) || value == null) return null;
            var array = value as object[];
            if (array == null) throw new InvalidDataException(message);
            return array;
        }
    }
}