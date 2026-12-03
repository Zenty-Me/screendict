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
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cacheIndex =
            new Dictionary<string, LinkedListNode<CacheEntry>>(StringComparer.Ordinal);
        private readonly LinkedList<CacheEntry> _cacheOrder = new LinkedList<CacheEntry>();

        private Flight _current;

        public LookupCoordinator(ILookupProvider wordProvider, ISentenceProvider sentenceProvider, int cacheCapacity = 200)
        {
            if (wordProvider == null) throw new ArgumentNullException("wordProvider");
            if (sentenceProvider == null) throw new ArgumentNullException("sentenceProvider");
            _wordProvider = wordProvider;
            _sentenceProvider = sentenceProvider;
            _cacheCapacity = cacheCapacity;
        }

        public Task<LookupResult<WordEntry>> LookupWordAsync(string rawText, CancellationToken ct, bool useCache = true)
        {
            var text = rawText ?? "";
            var key = TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(text));
            return LookupAsync<WordEntry>(key, useCache, ct, token => _wordProvider.LookupAsync(text, token));
        }

        public Task<LookupResult<string>> TranslateSentenceAsync(string rawText, CancellationToken ct, bool useCache = true)
        {
            var text = rawText ?? "";
            var key = TextRules.MakeCacheKey(true, TextRules.NormalizeSentenceKey(text));
            return LookupAsync<string>(key, useCache, ct, token => _sentenceProvider.TranslateAsync(text, token));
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
            Func<CancellationToken, Task<LookupResult<T>>> start)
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
                        flight.Pending = ExecuteAsync(flight, start);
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
            Func<CancellationToken, Task<LookupResult<T>>> start)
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
                if (result.Error == ErrorCode.None) AddToCache(flight.Key, result.Value);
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