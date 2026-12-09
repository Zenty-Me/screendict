using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ScreenDict.Core
{
    /// <summary>
    /// Persistent 24 h stale-value cache for words (W: keys) and sentences (S: keys).
    /// All disk I/O runs inside the injected single-writer queue (tryPost): the constructor
    /// never touches the file, and concurrent callers never read or write it directly.
    /// Failing to load, parse or save is always treated as a miss / no-op.
    /// </summary>
    public sealed class FileLookupCache
    {
        private const int SchemaVersion = 1;
        private const string TimeFormat = "O";
        private static readonly TimeSpan Ttl = TimeSpan.FromHours(24);

        private readonly object _gate = new object();
        private readonly string _filePath;
        private readonly Func<Action, bool> _tryPost;
        private readonly JavaScriptSerializer _json =
            new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly Dictionary<string, Node> _entries =
            new Dictionary<string, Node>(StringComparer.Ordinal);

        private bool _loaded;
        private bool _dirty;
        private int _pendingWrites;
        private int _saveScheduled;

        public FileLookupCache(string filePath, Func<Action, bool> tryPost)
        {
            if (string.IsNullOrEmpty(filePath)) throw new ArgumentException("filePath is required.", "filePath");
            if (tryPost == null) throw new ArgumentNullException("tryPost");
            _filePath = Path.GetFullPath(filePath);
            _tryPost = tryPost;
        }

        public string FilePath { get { return _filePath; } }

        /// <summary>Warms the in-memory cache on the writer thread so later reads return in 0ms.</summary>
        public void Preload()
        {
            lock (_gate)
            {
                if (_loaded) return;
            }
            Post(delegate
            {
                lock (_gate)
                {
                    EnsureLoaded();
                }
            });
        }

        public void Remember<T>(string key, T value, DateTime storedUtc) where T : class
        {
            if (string.IsNullOrEmpty(key) || value == null) return;
            if (!(value is WordEntry) && !(value is string)) return;
            var text = value as string;
            if (text != null && text.Length == 0) return;

            var stored = ToUtc(storedUtc);
            lock (_gate) { _pendingWrites++; }
            if (!TryPostRaw(delegate
            {
                lock (_gate)
                {
                    try
                    {
                        EnsureLoaded();
                        _entries[key] = new Node { StoredUtc = stored, Value = value };
                        _dirty = true;
                    }
                    finally
                    {
                        _pendingWrites--;
                    }
                }
                ScheduleCoalescedSave();
            }))
            {
                lock (_gate) { _pendingWrites--; }
            }
        }

        private void ScheduleCoalescedSave()
        {
            if (Interlocked.CompareExchange(ref _saveScheduled, 1, 0) != 0) return;
            if (!TryPostRaw(delegate
            {
                lock (_gate)
                {
                    Interlocked.Exchange(ref _saveScheduled, 0);
                    if (!_dirty) return;
                    _dirty = false;
                    SaveLocked();
                }
            }))
            {
                Interlocked.Exchange(ref _saveScheduled, 0);
            }
        }

        private bool TryPostRaw(Action action)
        {
            try { return _tryPost(action); }
            catch (Exception) { return false; }
        }

        public Task<T> ReadAsync<T>(string key, DateTime utcNow, CancellationToken ct) where T : class
        {
            if (ct.IsCancellationRequested) return Canceled<T>();

            lock (_gate)
            {
                if (_loaded && _pendingWrites == 0)
                {
                    return Task.FromResult(ReadLocked<T>(key, utcNow));
                }
            }

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenRegistration registration = default(CancellationTokenRegistration);
            if (ct.CanBeCanceled)
            {
                registration = ct.Register(delegate { tcs.TrySetCanceled(); });
            }

            bool posted;
            try
            {
                posted = _tryPost(delegate
                {
                    try
                    {
                        if (ct.IsCancellationRequested)
                        {
                            tcs.TrySetCanceled();
                            return;
                        }

                        lock (_gate)
                        {
                            EnsureLoaded();
                            tcs.TrySetResult(ReadLocked<T>(key, utcNow));
                        }
                    }
                    catch (Exception)
                    {
                        tcs.TrySetResult(null);
                    }
                });
            }
            catch (Exception)
            {
                posted = false;
            }

            if (!posted)
            {
                registration.Dispose();
                return Task.FromResult<T>(null);
            }

            var task = tcs.Task;
            if (ct.CanBeCanceled)
            {
                task.ContinueWith(
                    delegate { registration.Dispose(); },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            return task;
        }

        private static Task<T> Canceled<T>() where T : class
        {
            var tcs = new TaskCompletionSource<T>();
            tcs.SetCanceled();
            return tcs.Task;
        }

        private void Post(Action action)
        {
            try
            {
                _tryPost(action);
            }
            catch (Exception)
            {
                // A rejected write is a no-op: the stale cache is best effort only.
            }
        }

        private T ReadLocked<T>(string key, DateTime utcNow) where T : class
        {
            if (string.IsNullOrEmpty(key)) return null;

            Node node;
            if (!_entries.TryGetValue(key, out node)) return null;
            if (!IsValid(node.StoredUtc, utcNow)) return null;

            if (typeof(T) == typeof(string)) return (T)(object)(node.Value as string);
            if (typeof(T) == typeof(WordEntry)) return (T)(object)(node.Value as WordEntry);
            return null;
        }

        private void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;

            try
            {
                if (!File.Exists(_filePath)) return;

                var root = _json.DeserializeObject(File.ReadAllText(_filePath, Encoding.UTF8))
                    as Dictionary<string, object>;
                if (root == null) throw new InvalidDataException("stale cache root must be an object");
                if (JsonValues.GetInt(root, "version", -1) != SchemaVersion)
                    throw new InvalidDataException("unsupported stale cache version");

                object entriesNode;
                if (!root.TryGetValue("entries", out entriesNode) || entriesNode == null) return;

                var entries = entriesNode as Dictionary<string, object>;
                if (entries == null) throw new InvalidDataException("stale cache entries must be an object");

                var now = DateTime.UtcNow;
                foreach (var pair in entries)
                {
                    var node = pair.Value as Dictionary<string, object>;
                    if (node == null) continue;

                    DateTime storedUtc;
                    if (!TryParseUtc(JsonValues.GetString(node, "storedUtc"), out storedUtc)) continue;
                    if (!IsValid(storedUtc, now)) continue;

                    object raw;
                    if (!node.TryGetValue("value", out raw) || raw == null) continue;

                    var text = raw as string;
                    if (text != null)
                    {
                        if (text.Length > 0) _entries[pair.Key] = new Node { StoredUtc = storedUtc, Value = text };
                        continue;
                    }

                    var wordNode = raw as Dictionary<string, object>;
                    if (wordNode == null) continue;
                    _entries[pair.Key] = new Node { StoredUtc = storedUtc, Value = ToWordEntry(wordNode) };
                }
            }
            catch (Exception)
            {
                _entries.Clear();
            }
        }

        private void SaveLocked()
        {
            try
            {
                PruneLocked(DateTime.UtcNow);

                var entries = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var pair in _entries)
                {
                    entries[pair.Key] = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "storedUtc", FormatUtc(pair.Value.StoredUtc) },
                        { "value", pair.Value.Value }
                    };
                }

                var root = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "version", SchemaVersion },
                    { "entries", entries }
                };
                AtomicTextFile.Write(_filePath, _json.Serialize(root));
            }
            catch (Exception)
            {
                // Disk failure must never surface to the caller.
            }
        }

        private void PruneLocked(DateTime utcNow)
        {
            List<string> expired = null;
            foreach (var pair in _entries)
            {
                if (IsValid(pair.Value.StoredUtc, utcNow)) continue;
                if (expired == null) expired = new List<string>();
                expired.Add(pair.Key);
            }
            if (expired == null) return;
            foreach (var key in expired) _entries.Remove(key);
        }

        private static bool IsValid(DateTime storedUtc, DateTime utcNow)
        {
            var age = utcNow - storedUtc;
            return age >= TimeSpan.Zero && age < Ttl;
        }

        private static DateTime ToUtc(DateTime value)
        {
            return value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
        }

        private static string FormatUtc(DateTime value)
        {
            return value.ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture);
        }

        private static bool TryParseUtc(string text, out DateTime utc)
        {
            utc = default(DateTime);
            if (string.IsNullOrEmpty(text)) return false;

            DateTime parsed;
            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsed))
                return false;
            utc = parsed.Kind == DateTimeKind.Utc ? parsed : parsed.ToUniversalTime();
            return true;
        }

        private static WordEntry ToWordEntry(Dictionary<string, object> node)
        {
            return new WordEntry
            {
                Word = JsonValues.GetString(node, "Word"),
                UsPhone = JsonValues.GetString(node, "UsPhone"),
                UkPhone = JsonValues.GetString(node, "UkPhone"),
                Definitions = ToStrings(node, "Definitions"),
                Forms = ToPairs(node, "Forms"),
                Examples = ToPairs(node, "Examples"),
                Synonyms = ToStrings(node, "Synonyms"),
                Phrases = ToPairs(node, "Phrases")
            };
        }

        private static string[] ToStrings(Dictionary<string, object> node, string key)
        {
            var list = new List<string>();
            foreach (var item in ToArray(node, key))
            {
                var text = item as string;
                if (text != null) list.Add(text);
            }
            return list.ToArray();
        }

        private static TextPair[] ToPairs(Dictionary<string, object> node, string key)
        {
            var list = new List<TextPair>();
            foreach (var item in ToArray(node, key))
            {
                var pairNode = item as Dictionary<string, object>;
                if (pairNode == null) continue;
                list.Add(new TextPair
                {
                    Text = JsonValues.GetString(pairNode, "Text"),
                    Meaning = JsonValues.GetString(pairNode, "Meaning")
                });
            }
            return list.ToArray();
        }

        private static IEnumerable ToArray(Dictionary<string, object> node, string key)
        {
            object raw;
            if (node == null || !node.TryGetValue(key, out raw) || raw == null) return new object[0];

            var array = raw as object[];
            if (array != null) return array;

            var enumerable = raw as IEnumerable;
            return enumerable ?? new object[0];
        }

        private sealed class Node
        {
            public DateTime StoredUtc;
            public object Value;
        }
    }
}