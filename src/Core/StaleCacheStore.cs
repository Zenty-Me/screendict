using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;

namespace ScreenDict.Core
{
    /// <summary>
    /// JSON-file backed stale cache (24 h TTL, bounded capacity). Reads are in-memory and
    /// thread-safe; writes return immediately and are persisted by one background thread.
    /// The file never contains anything but words/translations and their timestamps.
    /// </summary>
    public sealed class StaleCacheStore : IStaleCache
    {
        private const int SchemaVersion = 1;

        private readonly object _gate = new object();
        private readonly Dictionary<string, CacheItem> _items =
            new Dictionary<string, CacheItem>(StringComparer.Ordinal);
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly long _ttlMs;
        private readonly int _maxEntries;
        private readonly Action<string> _onError;

        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly Thread _writer;
        private Dictionary<string, CacheItem> _pending;
        private bool _writing;
        private bool _stopping;
        private bool _disposed;

        public StaleCacheStore(string path, long ttlMs = 86400000L, int maxEntries = 500, Action<string> onError = null)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("path is required.", "path");
            if (ttlMs < 0) throw new ArgumentOutOfRangeException("ttlMs");
            if (maxEntries < 0) throw new ArgumentOutOfRangeException("maxEntries");

            FilePath = Path.GetFullPath(path);
            _ttlMs = ttlMs;
            _maxEntries = maxEntries;
            _onError = onError;

            Load();

            _writer = new Thread(WriteLoop);
            _writer.IsBackground = true;
            _writer.Name = "ScreenDict.StaleCache";
            _writer.Start();
        }

        public string FilePath { get; private set; }

        public long TtlMs { get { return _ttlMs; } }

        public int MaxEntries { get { return _maxEntries; } }

        public bool TryGetWord(string key, long nowUnixMs, out WordEntry entry)
        {
            entry = null;
            var item = TryGet(key, nowUnixMs);
            if (item == null) return false;
            entry = item.Value as WordEntry;
            return entry != null;
        }

        public bool TryGetSentence(string key, long nowUnixMs, out string translation)
        {
            translation = null;
            var item = TryGet(key, nowUnixMs);
            if (item == null) return false;
            translation = item.Value as string;
            return !string.IsNullOrEmpty(translation);
        }

        public void PutWord(string key, WordEntry entry, long nowUnixMs)
        {
            if (entry == null) return;
            Put(key, entry, nowUnixMs);
        }

        public void PutSentence(string key, string translation, long nowUnixMs)
        {
            if (string.IsNullOrEmpty(translation)) return;
            Put(key, translation, nowUnixMs);
        }

        /// <summary>Waits until every entry queued so far is on disk (or writing failed).</summary>
        public void Flush()
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_stopping || (_pending == null && !_writing)) return;
                }
                _signal.Set();
                Thread.Sleep(5);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _stopping = true;
            }

            try { _signal.Set(); }
            catch (ObjectDisposedException) { }

            if (!ReferenceEquals(Thread.CurrentThread, _writer) && _writer.IsAlive) _writer.Join();
            _signal.Dispose();
        }

        private CacheItem TryGet(string key, long nowUnixMs)
        {
            if (string.IsNullOrEmpty(key)) return null;

            lock (_gate)
            {
                CacheItem item;
                if (!_items.TryGetValue(key, out item)) return null;
                if (nowUnixMs - item.UpdatedAtMs > _ttlMs) return null;
                return item;
            }
        }

        private void Put(string key, object value, long nowUnixMs)
        {
            if (string.IsNullOrEmpty(key) || value == null) return;

            lock (_gate)
            {
                if (_disposed) return;

                // Items are immutable once stored, so a snapshot can share references.
                _items[key] = new CacheItem { UpdatedAtMs = nowUnixMs, Value = value };
                EvictLocked();
                _pending = new Dictionary<string, CacheItem>(_items, StringComparer.Ordinal);
            }

            try { _signal.Set(); }
            catch (ObjectDisposedException) { }
        }

        private void EvictLocked()
        {
            while (_maxEntries >= 0 && _items.Count > _maxEntries)
            {
                string oldestKey = null;
                var oldestAt = long.MaxValue;
                foreach (var pair in _items)
                {
                    if (pair.Value.UpdatedAtMs < oldestAt)
                    {
                        oldestAt = pair.Value.UpdatedAtMs;
                        oldestKey = pair.Key;
                    }
                }
                if (oldestKey == null) return;
                _items.Remove(oldestKey);
            }
        }

        private void WriteLoop()
        {
            while (true)
            {
                Dictionary<string, CacheItem> snapshot;
                lock (_gate)
                {
                    snapshot = _pending;
                    _pending = null;
                    _writing = snapshot != null;
                    if (snapshot == null && _stopping) return;
                }

                if (snapshot == null)
                {
                    _signal.WaitOne();
                    continue;
                }

                WriteSnapshot(snapshot);

                lock (_gate) { _writing = false; }
            }
        }

        private void WriteSnapshot(Dictionary<string, CacheItem> snapshot)
        {
            try
            {
                var root = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "version", SchemaVersion },
                    { "entries", ToNodes(snapshot) }
                };
                AtomicTextFile.Write(FilePath, _json.Serialize(root));
            }
            catch (Exception ex)
            {
                Report("Stale cache write failed: " + ex.GetType().Name);
            }
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;

                var root = _json.DeserializeObject(File.ReadAllText(FilePath)) as Dictionary<string, object>;
                if (root == null) throw new InvalidDataException("stale cache root must be an object");

                if (JsonValues.GetInt(root, "version", -1) != SchemaVersion)
                    throw new InvalidDataException("unsupported stale cache version");

                object entriesNode;
                if (!root.TryGetValue("entries", out entriesNode)) return;

                var entries = entriesNode as Dictionary<string, object>;
                if (entries == null) throw new InvalidDataException("stale cache entries must be an object");

                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var pair in entries)
                {
                    var node = pair.Value as Dictionary<string, object>;
                    if (node == null) continue;

                    var updatedAt = (long)JsonValues.GetDouble(node, "updatedAtMs", 0);
                    if (now - updatedAt > _ttlMs) continue;

                    object raw;
                    if (!node.TryGetValue("value", out raw) || raw == null) continue;

                    if (raw is string)
                    {
                        var text = (string)raw;
                        if (text.Length > 0) _items[pair.Key] = new CacheItem { UpdatedAtMs = updatedAt, Value = text };
                        continue;
                    }

                    var wordNode = raw as Dictionary<string, object>;
                    if (wordNode == null) continue;
                    _items[pair.Key] = new CacheItem { UpdatedAtMs = updatedAt, Value = ToWordEntry(wordNode) };
                }

                EvictLocked();
            }
            catch (Exception ex)
            {
                _items.Clear();
                Report("Stale cache load failed: " + ex.GetType().Name);
            }
        }

        private void Report(string message)
        {
            var handler = _onError;
            if (handler == null) return;
            try { handler(message); }
            catch (Exception) { }
        }

        private static Dictionary<string, object> ToNodes(Dictionary<string, CacheItem> items)
        {
            var entries = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var pair in items)
            {
                entries[pair.Key] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "updatedAtMs", pair.Value.UpdatedAtMs },
                    { "value", pair.Value.Value }
                };
            }
            return entries;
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
                if (item == null) continue;
                var text = item as string;
                if (text == null) continue;
                list.Add(text);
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

        private sealed class CacheItem
        {
            public long UpdatedAtMs { get; set; }
            public object Value { get; set; }
        }
    }
}