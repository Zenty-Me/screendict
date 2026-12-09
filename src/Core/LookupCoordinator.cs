using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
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
        private CancellationTokenSource _cancelAllCts = new CancellationTokenSource();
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
            var key = SentenceCachePrefix() + TextRules.MakeCacheKey(true, TextRules.NormalizeSentenceKey(text));

            return LookupAsync<string>(
                key, useCache, ct,
                token => _sentenceProvider.TranslateAsync(text, token),
                SentenceBudgetMs());
        }

        /// <summary>
        /// Translates one or more OCR blocks to Chinese. Blocks travel as a single joined request
        /// when the provider supports paragraph translation; a misaligned response falls back to
        /// one serial call per block inside the same flight. Result values align 1:1 with blocks.
        /// </summary>
        public async Task<LookupResult<string[]>> TranslateBlocksAsync(string[] blockTexts, CancellationToken ct,
            bool useCache = true)
        {
            ct.ThrowIfCancellationRequested();

            var capture = _sentenceProvider as ICaptureSentenceProvider;
            if (capture == null)
            {
                throw new InvalidOperationException(
                    "The sentence provider does not support paragraph translation.");
            }

            var blocks = NormalizeBlocks(blockTexts);
            if (blocks == null) return Failure<string[]>(ErrorCode.Parse, 0, 0);

            var key = SentenceCachePrefix() + "B:zh-CHS:v1:" + string.Join("\n", blocks);
            return await TranslateBlocksCoreAsync(key, capture, blocks, ct, useCache).ConfigureAwait(false);
        }

        private string SentenceCachePrefix()
        {
            var profile = _sentenceProvider as IProviderProfile;
            if (profile == null || string.IsNullOrEmpty(profile.CacheId)) return "";
            return profile.CacheId + ":";
        }

        private int SentenceBudgetMs()
        {
            var profile = _sentenceProvider as IProviderProfile;
            if (profile != null && profile.TotalBudgetMs > TotalBudgetMs) return profile.TotalBudgetMs;
            return TotalBudgetMs;
        }

        private async Task<LookupResult<string[]>> TranslateBlocksCoreAsync(
            string key, ICaptureSentenceProvider capture, string[] blocks, CancellationToken ct, bool useCache)
        {
            var shared = await LookupAsync<string>(
                key, useCache, ct,
                token => TranslateBlocksFetchAsync(capture, blocks, token),
                SentenceBudgetMs()).ConfigureAwait(false);

            var result = new LookupResult<string[]>
            {
                Error = shared.Error,
                Source = shared.Source,
                NetMs = shared.NetMs,
                DecodeMs = shared.DecodeMs
            };
            if (shared.Error != ErrorCode.None) return result;

            var lines = SingleLineParts(shared.Value);
            if (lines.Length != blocks.Length) return Failure<string[]>(ErrorCode.Parse, shared.NetMs, shared.DecodeMs);
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) return Failure<string[]>(ErrorCode.Parse, shared.NetMs, shared.DecodeMs);
            }

            result.Value = lines;
            return result;
        }

        /// <summary>
        /// Runs inside the flight: batch first, then a serial per-block fallback when the batch
        /// response cannot be trusted against the input blocks. Never calls back into this class.
        /// </summary>
        private static async Task<LookupResult<string>> TranslateBlocksFetchAsync(
            ICaptureSentenceProvider capture, string[] blocks, CancellationToken ct)
        {
            var netMs = 0.0;
            var decodeMs = 0.0;

            if (blocks.Length == 1)
            {
                var single = await capture.TranslateToChineseParagraphsAsync(blocks[0], ct).ConfigureAwait(false);
                netMs += single.NetMs;
                decodeMs += single.DecodeMs;
                if (single.Error != ErrorCode.None) return Failure<string>(single.Error, netMs, decodeMs);

                var text = JoinMeanings(single.Value);
                if (text.Length == 0) return Failure<string>(ErrorCode.Parse, netMs, decodeMs);
                return new LookupResult<string>
                {
                    Error = ErrorCode.None,
                    Value = text,
                    Source = single.Source,
                    NetMs = netMs,
                    DecodeMs = decodeMs
                };
            }

            var batch = await capture.TranslateToChineseParagraphsAsync(string.Join("\n", blocks), ct)
                .ConfigureAwait(false);
            netMs += batch.NetMs;
            decodeMs += batch.DecodeMs;

            // A transport-level failure says nothing about per-block worthiness; never fan out.
            if (IsTransportFailure(batch.Error)) return Failure<string>(batch.Error, netMs, decodeMs);

            string[] aligned;
            if (batch.Error == ErrorCode.None && TryAlign(batch.Value, blocks, out aligned))
            {
                return new LookupResult<string>
                {
                    Error = ErrorCode.None,
                    Value = string.Join("\n", aligned),
                    Source = batch.Source,
                    NetMs = netMs,
                    DecodeMs = decodeMs
                };
            }

            var translations = new string[blocks.Length];
            var source = "";
            for (int i = 0; i < blocks.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (LookupBudget.ClampRemainingMs(int.MaxValue) <= 0)
                    return Failure<string>(ErrorCode.Timeout, netMs, decodeMs);

                var one = await capture.TranslateToChineseParagraphsAsync(blocks[i], ct).ConfigureAwait(false);
                netMs += one.NetMs;
                decodeMs += one.DecodeMs;

                var line = one.Error == ErrorCode.None ? JoinMeanings(one.Value) : "";
                if (line.Length == 0)
                    return Failure<string>(one.Error == ErrorCode.None ? ErrorCode.Parse : one.Error, netMs, decodeMs);
                translations[i] = line;
                source = one.Source;
            }

            return new LookupResult<string>
            {
                Error = ErrorCode.None,
                Value = string.Join("\n", translations),
                Source = source,
                NetMs = netMs,
                DecodeMs = decodeMs
            };
        }

        /// <summary>Single-line blocks, or null when the input cannot be translated as blocks.</summary>
        private static string[] NormalizeBlocks(string[] blockTexts)
        {
            if (blockTexts == null || blockTexts.Length == 0) return null;

            var blocks = new string[blockTexts.Length];
            for (int i = 0; i < blockTexts.Length; i++)
            {
                var line = SingleLine(blockTexts[i]);
                if (line.Length == 0) return null;
                blocks[i] = line;
            }
            return blocks;
        }

        /// <summary>Batch alignment: same pair count, every translation present, src in input order.</summary>
        private static bool TryAlign(TextPair[] pairs, string[] blocks, out string[] meanings)
        {
            meanings = null;
            if (pairs == null || pairs.Length != blocks.Length) return false;

            var lines = new string[blocks.Length];
            for (int i = 0; i < blocks.Length; i++)
            {
                var pair = pairs[i];
                if (pair == null) return false;

                var src = SingleLine(pair.Text);
                var tgt = SingleLine(pair.Meaning);
                if (src.Length == 0 || tgt.Length == 0) return false;
                // Ordinal after FormC folding: a case-only difference means the batch reordered
                // or re-cased the paragraphs, so the pairing cannot be trusted.
                if (!string.Equals(StripWhitespace(src), StripWhitespace(blocks[i]), StringComparison.Ordinal))
                    return false;
                lines[i] = tgt;
            }

            meanings = lines;
            return true;
        }

        private static bool IsTransportFailure(ErrorCode error)
        {
            switch (error)
            {
                case ErrorCode.Network:
                case ErrorCode.Timeout:
                case ErrorCode.RateLimited:
                case ErrorCode.KeyPoisoned:
                case ErrorCode.HttpRejected:
                case ErrorCode.AuthFailed:
                case ErrorCode.ConfigInvalid:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Joins the non-empty paragraph translations of one call with a space.</summary>
        private static string JoinMeanings(TextPair[] pairs)
        {
            if (pairs == null) return "";

            var parts = new List<string>(pairs.Length);
            for (int i = 0; i < pairs.Length; i++)
            {
                var line = SingleLine(pairs[i] == null ? null : pairs[i].Meaning);
                if (line.Length > 0) parts.Add(line);
            }
            return string.Join(" ", parts.ToArray());
        }

        /// <summary>Collapses every line break into a single space and trims each line.</summary>
        private static string SingleLine(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";

            var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(line);
            }
            return sb.ToString();
        }

        /// <summary>Newline-delimited parts of a cached block translation; empty parts are kept.</summary>
        private static string[] SingleLineParts(string value)
        {
            if (string.IsNullOrEmpty(value)) return new string[0];

            var parts = value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < parts.Length; i++) parts[i] = SingleLine(parts[i]);
            return parts;
        }

        private static string StripWhitespace(string text)
        {
            var normalized = (text ?? "").Normalize(NormalizationForm.FormC);
            var sb = new StringBuilder(normalized.Length);
            for (int i = 0; i < normalized.Length; i++)
            {
                if (!char.IsWhiteSpace(normalized[i])) sb.Append(normalized[i]);
            }
            return sb.ToString();
        }

        public void CancelAll()
        {
            Flight current;
            CancellationTokenSource previous;

            lock (_gate)
            {
                previous = _cancelAllCts;
                _cancelAllCts = new CancellationTokenSource();

                current = _current;
                if (current != null && !current.Completed) current.CancelRequested = true;
            }

            // Both cancels run outside the lock: their callbacks wake subscribers.
            if (current != null && !current.Completed) Cancel(current);
            Cancel(previous);
            try { previous.Dispose(); }
            catch (Exception) { }
        }

        public void ClearCache()
        {
            lock (_gate)
            {
                _cacheIndex.Clear();
                _cacheOrder.Clear();
            }
        }

        /// <summary>True when the normalized key for the query is already in the in-memory LRU.</summary>
        public bool IsCached(string rawText, bool forceSentence)
        {
            var intent = TextRules.Classify(rawText, forceSentence);
            if (intent == LookupIntent.Empty) return false;
            var text = rawText ?? "";
            var key = intent == LookupIntent.Word
                ? TextRules.MakeCacheKey(false, TextRules.NormalizeWordKey(text))
                : SentenceCachePrefix() + TextRules.MakeCacheKey(true, TextRules.NormalizeSentenceKey(text));
            lock (_gate)
            {
                return _cacheCapacity > 0 && _cacheIndex.ContainsKey(key);
            }
        }

        private async Task<LookupResult<T>> LookupAsync<T>(
            string key,
            bool useCache,
            CancellationToken ct,
            Func<CancellationToken, Task<LookupResult<T>>> start,
            int budgetMs = TotalBudgetMs) where T : class
        {
            ct.ThrowIfCancellationRequested();

            Flight<T> flight = null;
            LookupResult<T> cached = null;
            CancellationTokenSource linkedCts = null;
            var linkedToken = ct;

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
                        flight.Pending = ExecuteAsync(flight, start, budgetMs);
                    }
                }

                if (cached == null)
                {
                    // Linked under the lock so CancelAll can never dispose the source first.
                    linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancelAllCts.Token);
                    linkedToken = linkedCts.Token;
                }
            }

            if (cached != null) return cached;

            try
            {
                LookupResult<T> shared;
                try
                {
                    shared = await AwaitWithCancellation(flight.Pending, linkedToken).ConfigureAwait(false);
                }
                finally
                {
                    Detach(flight);
                }

                // useCache == false bypasses both the LRU read above and the persistent stale fallback.
                if (!useCache) return shared;
                return await WithStaleFallbackAsync(key, shared, linkedToken).ConfigureAwait(false);
            }
            finally
            {
                try { linkedCts.Dispose(); }
                catch (Exception) { }
            }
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
            Func<CancellationToken, Task<LookupResult<T>>> start,
            int budgetMs) where T : class
        {
            var totalBudgetMs = budgetMs > 0 ? budgetMs : TotalBudgetMs;
            var stopwatch = Stopwatch.StartNew();
            var netMs = 0.0;
            var decodeMs = 0.0;
            var deadlineTimestamp = Stopwatch.GetTimestamp() +
                (long)(totalBudgetMs * (Stopwatch.Frequency / 1000.0));

            try
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var remaining = totalBudgetMs - (int)stopwatch.ElapsedMilliseconds;
                    if (remaining <= 0) return Failure<T>(ErrorCode.Timeout, netMs, decodeMs);

                    var result = await RunAttemptAsync(flight, start, remaining, deadlineTimestamp).ConfigureAwait(false);
                    if (result == null) result = Failure<T>(ErrorCode.Parse, 0, 0);

                    netMs += result.NetMs;
                    decodeMs += result.DecodeMs;

                    if (attempt == 0)
                    {
                        var retryable = result.Error == ErrorCode.Network || result.Error == ErrorCode.RateLimited;
                        var left = totalBudgetMs - (int)stopwatch.ElapsedMilliseconds;
                        if (retryable && left > RetryMinRemainingMs)
                        {
                            await Task.Delay(RetryBackoffMs, flight.Cts.Token).ConfigureAwait(false);

                            if (totalBudgetMs - (int)stopwatch.ElapsedMilliseconds <= 0)
                                return Failure<T>(ErrorCode.Timeout, netMs, decodeMs);
                            continue;
                        }
                    }

                    result.NetMs = netMs;
                    result.DecodeMs = decodeMs;

                    if (result.Error == ErrorCode.None && HasValue(result.Value))
                    {
                        // Validity check, LRU commit and flight completion are one critical section:
                        // a cancel racing with this can never pollute the cache or schedule a write.
                        bool committed;
                        lock (_gate) committed = CommitLocked(flight, result.Value);
                        if (committed) RememberStale(flight.Key, result.Value);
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
            int budgetMs,
            long deadlineTimestamp) where T : class
        {
            var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(flight.Cts.Token);
            // Linked so CancelAll wakes the delay immediately, even when the provider ignores its token.
            var delayCts = CancellationTokenSource.CreateLinkedTokenSource(flight.Cts.Token);

            try
            {
                Task<LookupResult<T>> pending;
                try
                {
                    // Never call the provider on the caller's thread or under _gate: a provider
                    // that blocks synchronously must not delay arming the budget deadline.
                    pending = Task.Run<LookupResult<T>>(async () =>
                    {
                        using (LookupBudget.Enter(deadlineTimestamp))
                        {
                            return await start(attemptCts.Token).ConfigureAwait(false);
                        }
                    });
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

                LookupResult<T> value;
                try
                {
                    value = await pending.ConfigureAwait(false);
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

                // A late success after CancelAll must not be handed back as a fresh result.
                if (flight.Cts.IsCancellationRequested) throw new OperationCanceledException(flight.Cts.Token);
                return value;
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

        private void AddToCacheLocked(string key, object value)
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

        /// <summary>
        /// Caller holds _gate. Commits only while the flight is still live, so an abandoned
        /// result never enters the LRU or the persistent cache.
        /// </summary>
        private bool CommitLocked(Flight flight, object value)
        {
            if (IsAbandoned(flight)) return false;

            AddToCacheLocked(flight.Key, value);
            flight.Completed = true;
            if (ReferenceEquals(_current, flight)) _current = null;
            return true;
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