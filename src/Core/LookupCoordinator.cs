using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenDict.Core
{
    public sealed class LookupCoordinator
    {
        private readonly object _gate = new object();
        private readonly ILookupProvider _wordProvider;
        private readonly ISentenceProvider _sentenceProvider;
        private readonly int _cacheCapacity;
        private readonly IStaleCache _staleCache;
        private readonly Func<bool> _allowStaleCache;
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cacheIndex =
            new Dictionary<string, LinkedListNode<CacheEntry>>(StringComparer.Ordinal);
        private readonly LinkedList<CacheEntry> _cacheOrder = new LinkedList<CacheEntry>();

        private Flight _current;
        private volatile bool _allowStaleCacheValue = true;

        public LookupCoordinator(
            ILookupProvider wordProvider,
            ISentenceProvider sentenceProvider,
            int cacheCapacity = 200,
            IStaleCache staleCache = null,
            Func<bool> allowStaleCache = null)
        {
            if (wordProvider == null) throw new ArgumentNullException("wordProvider");
            if (sentenceProvider == null) throw new ArgumentNullException("sentenceProvider");
            _wordProvider = wordProvider;
            _sentenceProvider = sentenceProvider;
            _cacheCapacity = cacheCapacity;
            _staleCache = staleCache;
            _allowStaleCache = allowStaleCache;
        }

        /// <summary>
        /// Toggled by the tray menu; takes effect immediately. Only gates the persistent
        /// stale fallback, never the in-memory LRU.
        /// </summary>
        public bool AllowStaleCache
        {
            get { return _allowStaleCacheValue; }
            set { _allowStaleCacheValue = value; }
        }

        public async Task<LookupResult<WordEntry>> LookupWordAsync(string rawText, CancellationToken ct, bool useCache = true)
        {
            var text = rawText ?? "";
            var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(text));

            LookupResult<WordEntry> result;
            try
            {
                result = await LookupAsync<WordEntry>(
                    key, useCache, ct,
                    token => _wordProvider.LookupAsync(text, token),
                    (k, entry) => RememberWord(k, entry)).ConfigureAwait(false);
            }
            finally
            {
            }

            return FallbackToStaleWord(key, result, ct);
        }

        public async Task<LookupResult<string>> TranslateSentenceAsync(string rawText, CancellationToken ct, bool useCache = true)
        {
            var text = rawText ?? "";
            var key = TextRules.MakeCacheKey(true, TextRules.NormalizeSentenceKey(text));

            var result = await LookupAsync<string>(
                key, useCache, ct,
                token => _sentenceProvider.TranslateAsync(text, token),
                (k, translation) => RememberSentence(k, translation)).ConfigureAwait(false);

            return FallbackToStaleSentence(key, result, ct);
        }

        public void CancelAll()
        {
            lock (_gate)
            {
                if (_current == null || _current.Completed) return;
                _current.CancelRequested = true;
                Cancel(_current);
            }
        }

        public void ClearCache()
        {
            lock (_gate)
            {
                _cacheIndex.Clear();
                _cacheOrder.Clear();
            }
        }

        private async Task<LookupResult<T>> LookupAsync<T>(
            string key,
            bool useCache,
            CancellationToken ct,
            Func<CancellationToken, Task<LookupResult<T>>> start,
            Action<string, T> remember)
        {
            ct.ThrowIfCancellationRequested();

            Flight<T> flight = null;
            LookupResult<T> cached = null;

            lock (_gate)
            {
                LinkedListNode<CacheEntry> node;
                if (useCache && _cacheCapacity > 0 && _cacheIndex.TryGetValue(key, out node))
                {
                    _cacheOrder.Remove(node);
                    _cacheOrder.AddFirst(node);
                    cached = new LookupResult<T>
                    {
                        Error = ErrorCode.None,
                        Value = (T)node.Value.Value,
                        Source = "cache",
                        NetMs = 0,
                        DecodeMs = 0
                    };
                }
                else
                {
                    Flight<T> same = _current as Flight<T>;
                    if (same != null && !same.Completed && !same.CancelRequested &&
                        string.Equals(same.Key, key, StringComparison.Ordinal))
                    {
                        same.Subscribers++;
                        flight = same;
                    }
                    else
                    {
                        if (_current != null && !_current.Completed)
                        {
                            _current.CancelRequested = true;
                            Cancel(_current);
                        }

                        flight = new Flight<T> { Key = key, Cts = new CancellationTokenSource(), Subscribers = 1 };
                        _current = flight;
                        flight.Pending = ExecuteAsync(flight, start, remember);
                    }
                }
            }

            if (cached != null) return cached;

            try
            {
                return await AwaitWithCancellation(flight.Pending, ct).ConfigureAwait(false);
            }
            finally
            {
                Detach(flight);
            }
        }

        private async Task<LookupResult<T>> ExecuteAsync<T>(
            Flight<T> flight,
            Func<CancellationToken, Task<LookupResult<T>>> start,
            Action<string, T> remember)
        {
            try
            {
                var pending = start(flight.Cts.Token);
                if (pending == null) return new LookupResult<T> { Error = ErrorCode.Parse, Source = "error" };

                LookupResult<T> result;
                try
                {
                    result = await AwaitWithCancellation(pending, flight.Cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Observe(pending);
                    throw;
                }

                if (result == null) return new LookupResult<T> { Error = ErrorCode.Parse, Source = "error" };
                if (result.Error == ErrorCode.None)
                {
                    AddToCache(flight.Key, result.Value);
                    if (!flight.CancelRequested && HasValue(result.Value))
                    {
                        try { remember(flight.Key, result.Value); }
                        catch (Exception) { }
                    }
                }
                return result;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return new LookupResult<T> { Error = ErrorCode.Network, Source = "error" };
            }
            finally
            {
                lock (_gate)
                {
                    flight.Completed = true;
                    if (ReferenceEquals(_current, flight)) _current = null;
                }
            }
        }

        private void RememberWord(string key, WordEntry entry)
        {
            var cache = _staleCache;
            if (cache == null || entry == null) return;
            cache.PutWord(key, entry, NowMs());
        }

        private void RememberSentence(string key, string translation)
        {
            var cache = _staleCache;
            if (cache == null || string.IsNullOrEmpty(translation)) return;
            cache.PutSentence(key, translation, NowMs());
        }

        private LookupResult<WordEntry> FallbackToStaleWord(string key, LookupResult<WordEntry> fresh, CancellationToken ct)
        {
            if (!CanFallback(fresh)) return fresh;
            ct.ThrowIfCancellationRequested();
            if (!StaleAllowed()) return fresh;

            var cache = _staleCache;
            if (cache == null) return fresh;

            WordEntry entry = null;
            try
            {
                if (!cache.TryGetWord(key, NowMs(), out entry)) return fresh;
            }
            catch (Exception)
            {
                return fresh;
            }

            if (!HasValue(entry)) return fresh;
            ct.ThrowIfCancellationRequested();
            if (!StaleAllowed()) return fresh;

            return new LookupResult<WordEntry>
            {
                Error = ErrorCode.None,
                Value = entry,
                Source = "stale",
                IsStale = true,
                NetMs = fresh.NetMs,
                DecodeMs = fresh.DecodeMs,
                RetryCount = fresh.RetryCount
            };
        }

        private LookupResult<string> FallbackToStaleSentence(string key, LookupResult<string> fresh, CancellationToken ct)
        {
            if (!CanFallback(fresh)) return fresh;
            ct.ThrowIfCancellationRequested();
            if (!StaleAllowed()) return fresh;

            var cache = _staleCache;
            if (cache == null) return fresh;

            string translation = null;
            try
            {
                if (!cache.TryGetSentence(key, NowMs(), out translation)) return fresh;
            }
            catch (Exception)
            {
                return fresh;
            }

            if (string.IsNullOrEmpty(translation)) return fresh;
            ct.ThrowIfCancellationRequested();
            if (!StaleAllowed()) return fresh;

            return new LookupResult<string>
            {
                Error = ErrorCode.None,
                Value = translation,
                Source = "stale",
                IsStale = true,
                NetMs = fresh.NetMs,
                DecodeMs = fresh.DecodeMs,
                RetryCount = fresh.RetryCount
            };
        }

        /// <summary>
        /// Stale values are allowed only for failures that mean the upstream was unreachable
        /// or unusable, never for "not found", parse and OCR errors.
        /// </summary>
        private static bool CanFallback<T>(LookupResult<T> fresh)
        {
            if (fresh == null) return false;
            switch (fresh.Error)
            {
                case ErrorCode.Network:
                case ErrorCode.Timeout:
                case ErrorCode.RateLimited:
                case ErrorCode.ServerError:
                case ErrorCode.KeyPoisoned:
                    return true;
                default:
                    return false;
            }
        }

        private bool StaleAllowed()
        {
            var provider = _allowStaleCache;
            if (provider == null) return _allowStaleCacheValue;
            try { return provider(); }
            catch (Exception) { return _allowStaleCacheValue; }
        }

        private static bool HasValue(object value)
        {
            if (value == null) return false;
            var text = value as string;
            if (text != null) return text.Length > 0;
            var word = value as WordEntry;
            if (word != null) return !string.IsNullOrEmpty(word.Word);
            return true;
        }

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private void Detach(Flight flight)
        {
            lock (_gate)
            {
                if (flight.Subscribers > 0) flight.Subscribers--;
                if (flight.Subscribers == 0 && !flight.Completed)
                {
                    flight.CancelRequested = true;
                    Cancel(flight);
                    Observe(flight.PendingTask);
                }
            }
        }

        private static void Cancel(Flight flight)
        {
            try
            {
                flight.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void AddToCache(string key, object value)
        {
            lock (_gate)
            {
                if (_cacheCapacity <= 0) return;

                LinkedListNode<CacheEntry> existing;
                if (_cacheIndex.TryGetValue(key, out existing))
                {
                    existing.Value.Value = value;
                    _cacheOrder.Remove(existing);
                    _cacheOrder.AddFirst(existing);
                    return;
                }

                var node = _cacheOrder.AddFirst(new CacheEntry { Key = key, Value = value });
                _cacheIndex[key] = node;
                while (_cacheIndex.Count > _cacheCapacity)
                {
                    var last = _cacheOrder.Last;
                    if (last == null) break;
                    _cacheOrder.RemoveLast();
                    _cacheIndex.Remove(last.Value.Key);
                }
            }
        }

        private static async Task<T> AwaitWithCancellation<T>(Task<T> task, CancellationToken ct)
        {
            if (!ct.CanBeCanceled || task.IsCompleted) return await task.ConfigureAwait(false);

            var cancelSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(state => ((TaskCompletionSource<bool>)state).TrySetResult(true), cancelSignal))
            {
                var completed = await Task.WhenAny(task, cancelSignal.Task).ConfigureAwait(false);
                if (completed != task) throw new OperationCanceledException(ct);
            }
            return await task.ConfigureAwait(false);
        }

        private static void Observe(Task task)
        {
            if (task == null) return;
            task.ContinueWith(
                t => { var ignored = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private sealed class CacheEntry
        {
            public string Key;
            public object Value;
        }

        private abstract class Flight
        {
            public string Key;
            public CancellationTokenSource Cts;
            public int Subscribers;
            public bool Completed;
            public bool CancelRequested;

            public abstract Task PendingTask { get; }
        }

        private sealed class Flight<T> : Flight
        {
            public Task<LookupResult<T>> Pending;

            public override Task PendingTask { get { return Pending; } }
        }
    }
}