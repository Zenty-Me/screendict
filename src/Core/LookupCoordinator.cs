using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenDict.Core
{
    public sealed class LookupCoordinator
    {
        private const int TotalBudgetMs = 4000;
        private const int RetryMinRemainingMs = 1800;
        private const int RetryBackoffMs = 250;

        private readonly object _gate = new object();
        private readonly ILookupProvider _wordProvider;
        private readonly ISentenceProvider _sentenceProvider;
        private readonly int _cacheCapacity;
        private readonly FileLookupCache _staleCache;
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cacheIndex =
            new Dictionary<string, LinkedListNode<CacheEntry>>(StringComparer.Ordinal);
        private readonly LinkedList<CacheEntry> _cacheOrder = new LinkedList<CacheEntry>();

        private Flight _current;
        private volatile bool _allowStaleCache = true;

        public LookupCoordinator(
            ILookupProvider wordProvider,
            ISentenceProvider sentenceProvider,
            int cacheCapacity = 200)
            : this(wordProvider, sentenceProvider, null, cacheCapacity)
        {
        }

        public LookupCoordinator(
            ILookupProvider wordProvider,
            ISentenceProvider sentenceProvider,
            FileLookupCache staleCache,
            int cacheCapacity = 200)
        {
            if (wordProvider == null) throw new ArgumentNullException("wordProvider");
            if (sentenceProvider == null) throw new ArgumentNullException("sentenceProvider");
            _wordProvider = wordProvider;
            _sentenceProvider = sentenceProvider;
            _staleCache = staleCache;
            _cacheCapacity = cacheCapacity;
        }

        /// <summary>
        /// Toggled by the tray menu; takes effect immediately. Only gates the persistent
        /// stale fallback, never the in-memory LRU.
        /// </summary>
        public bool AllowStaleCache
        {
            get { return _allowStaleCache; }
            set { _allowStaleCache = value; }
        }

        public Task<LookupResult<WordEntry>> LookupWordAsync(string rawText, CancellationToken ct, bool useCache = true)
        {
            var text = rawText ?? "";
            var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(text));

            return LookupAsync<WordEntry>(
                key, useCache, ct,
                token => _wordProvider.LookupAsync(text, token));
        }

        public Task<LookupResult<string>> TranslateSentenceAsync(string rawText, CancellationToken ct, bool useCache = true)
        {
            var text = rawText ?? "";
            var key = TextRules.MakeCacheKey(true, TextRules.NormalizeSentenceKey(text));

            return LookupAsync<string>(
                key, useCache, ct,
                token => _sentenceProvider.TranslateAsync(text, token));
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
            Func<CancellationToken, Task<LookupResult<T>>> start) where T : class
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
                        Source = "cache"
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
                        flight.Pending = ExecuteAsync(flight, start);
                    }
                }
            }

            if (cached != null) return cached;

            LookupResult<T> shared;
            try
            {
                shared = await AwaitWithCancellation(flight.Pending, ct).ConfigureAwait(false);
            }
            finally
            {
                Detach(flight);
            }

            // useCache == false bypasses both the LRU read above and the persistent stale fallback.
            if (!useCache) return shared;
            return await WithStaleFallbackAsync(key, shared, ct).ConfigureAwait(false);
        }

        private async Task<LookupResult<T>> WithStaleFallbackAsync<T>(
            string key,
            LookupResult<T> shared,
            CancellationToken ct) where T : class
        {
            if (shared == null || !CanFallback(shared)) return shared;
            if (!AllowStaleCache) return shared;

            var cache = _staleCache;
            if (cache == null) return shared;

            ct.ThrowIfCancellationRequested();

            T stale;
            try
            {
                stale = await cache.ReadAsync<T>(key, DateTime.UtcNow, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return shared;
            }

            if (!HasValue(stale)) return shared;
            ct.ThrowIfCancellationRequested();
            if (!AllowStaleCache) return shared;

            return new LookupResult<T>
            {
                Error = ErrorCode.None,
                Value = stale,
                Source = "stale",
                NetMs = shared.NetMs,
                DecodeMs = shared.DecodeMs
            };
        }

        private async Task<LookupResult<T>> ExecuteAsync<T>(
            Flight<T> flight,
            Func<CancellationToken, Task<LookupResult<T>>> start) where T : class
        {
            var stopwatch = Stopwatch.StartNew();
            var netMs = 0.0;
            var decodeMs = 0.0;

            try
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var remaining = TotalBudgetMs - (int)stopwatch.ElapsedMilliseconds;
                    if (remaining <= 0) return Failure<T>(ErrorCode.Timeout, netMs, decodeMs);

                    var result = await RunAttemptAsync(flight, start, remaining).ConfigureAwait(false);
                    if (result == null) result = Failure<T>(ErrorCode.Parse, 0, 0);

                    netMs += result.NetMs;
                    decodeMs += result.DecodeMs;

                    if (attempt == 0)
                    {
                        var retryable = result.Error == ErrorCode.Network || result.Error == ErrorCode.RateLimited;
                        var left = TotalBudgetMs - (int)stopwatch.ElapsedMilliseconds;
                        if (retryable && left > RetryMinRemainingMs)
                        {
                            await Task.Delay(RetryBackoffMs, flight.Cts.Token).ConfigureAwait(false);

                            if (TotalBudgetMs - (int)stopwatch.ElapsedMilliseconds <= 0)
                                return Failure<T>(ErrorCode.Timeout, netMs, decodeMs);
                            continue;
                        }
                    }

                    result.NetMs = netMs;
                    result.DecodeMs = decodeMs;

                    if (result.Error == ErrorCode.None && HasValue(result.Value) && !IsAbandoned(flight))
                    {
                        AddToCache(flight.Key, result.Value);
                        RememberStale(flight.Key, result.Value);
                    }
                    return result;
                }

                return Failure<T>(ErrorCode.Timeout, netMs, decodeMs);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Failure<T>(ErrorCode.Network, netMs, decodeMs);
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

        /// <summary>
        /// One provider call bounded by the remaining total budget: a provider that ignores the
        /// cancellation token can never hold a subscriber past the deadline.
        /// </summary>
        private static async Task<LookupResult<T>> RunAttemptAsync<T>(
            Flight<T> flight,
            Func<CancellationToken, Task<LookupResult<T>>> start,
            int budgetMs) where T : class
        {
            var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(flight.Cts.Token);
            var delayCts = new CancellationTokenSource();

            try
            {
                Task<LookupResult<T>> pending;
                try
                {
                    pending = start(attemptCts.Token);
                }
                catch (Exception)
                {
                    return Failure<T>(ErrorCode.Network, 0, 0);
                }
                if (pending == null) return Failure<T>(ErrorCode.Parse, 0, 0);

                var completed = await Task.WhenAny(pending, Task.Delay(budgetMs, delayCts.Token)).ConfigureAwait(false);
                if (completed != pending && !pending.IsCompleted)
                {
                    var canceled = flight.Cts.IsCancellationRequested;
                    Cancel(attemptCts);
                    Observe(pending);
                    if (canceled) throw new OperationCanceledException(flight.Cts.Token);
                    return Failure<T>(ErrorCode.Timeout, 0, 0);
                }

                try { delayCts.Cancel(); }
                catch (ObjectDisposedException) { }

                try
                {
                    return await pending.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (flight.Cts.IsCancellationRequested) throw new OperationCanceledException(flight.Cts.Token);
                    return Failure<T>(ErrorCode.Timeout, 0, 0);
                }
                catch (Exception)
                {
                    return Failure<T>(ErrorCode.Network, 0, 0);
                }
            }
            finally
            {
                try { delayCts.Dispose(); }
                catch (Exception) { }
                try { attemptCts.Dispose(); }
                catch (Exception) { }
            }
        }

        private void RememberStale<T>(string key, T value) where T : class
        {
            var cache = _staleCache;
            if (cache == null) return;
            try
            {
                cache.Remember(key, value, DateTime.UtcNow);
            }
            catch (Exception)
            {
                // The stale cache is best effort only.
            }
        }

        private static bool IsAbandoned(Flight flight)
        {
            return flight.CancelRequested || flight.Cts.IsCancellationRequested;
        }

        private static LookupResult<T> Failure<T>(ErrorCode error, double netMs, double decodeMs)
        {
            return new LookupResult<T>
            {
                Error = error,
                Source = "error",
                NetMs = netMs,
                DecodeMs = decodeMs
            };
        }

        /// <summary>
        /// Stale values are allowed only for failures that mean the upstream was unreachable
        /// or unusable, never for "not found", rejected, parse and OCR errors.
        /// </summary>
        private static bool CanFallback<T>(LookupResult<T> fresh)
        {
            if (fresh == null) return false;
            switch (fresh.Error)
            {
                case ErrorCode.Network:
                case ErrorCode.Timeout:
                case ErrorCode.RateLimited:
                case ErrorCode.KeyPoisoned:
                    return true;
                default:
                    return false;
            }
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
            Cancel(flight.Cts);
        }

        private static void Cancel(CancellationTokenSource cts)
        {
            try
            {
                cts.Cancel();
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