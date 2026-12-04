using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;

namespace ScreenDict.Net
{
    /// <summary>
    /// dict.youdao.com/jsonapi word lookup with a /suggest downgrade for one-word hits.
    /// Both attempts share a single total timeout budget.
    /// </summary>
    public sealed class YoudaoWordProvider : ILookupProvider
    {
        private const int SuggestBudgetFloorMs = 200;

        private readonly IHttpTransport _transport;
        private readonly string _baseUrl;
        private readonly int _connectTimeoutMs;
        private readonly int _totalTimeoutMs;

        public YoudaoWordProvider(IHttpTransport transport,
            string baseUrl = "https://dict.youdao.com",
            int connectTimeoutMs = 2000,
            int totalTimeoutMs = 4000)
        {
            if (transport == null) throw new ArgumentNullException("transport");
            _transport = transport;
            _baseUrl = string.IsNullOrEmpty(baseUrl) ? "https://dict.youdao.com" : baseUrl.TrimEnd('/');
            _connectTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : WinHttpTransport.DefaultConnectTimeoutMs;
            _totalTimeoutMs = totalTimeoutMs > 0 ? totalTimeoutMs : WinHttpTransport.DefaultTotalTimeoutMs;
        }

        public async Task<LookupResult<WordEntry>> LookupAsync(string word, CancellationToken ct)
        {
            var result = new LookupResult<WordEntry>();
            string query = (word ?? "").Trim();
            if (query.Length == 0)
            {
                result.Error = ErrorCode.NotFound;
                return result;
            }

            var stopwatch = Stopwatch.StartNew();
            double netMs = 0;
            double decodeMs = 0;
            int retryCount = 0;

            ErrorCode primaryError = ErrorCode.Timeout;
            WordEntry entry = null;

            while (true)
            {
                int remaining = RemainingMs(stopwatch);
                if (remaining <= 0)
                {
                    primaryError = ErrorCode.Timeout;
                    break;
                }

                HttpResponseData response = await _transport.SendAsync(
                    "GET",
                    _baseUrl + "/jsonapi?q=" + Uri.EscapeDataString(query),
                    null, null,
                    BuildHeaders(),
                    Math.Min(_connectTimeoutMs, remaining),
                    remaining,
                    ct).ConfigureAwait(false);

                netMs += response.NetMs;

                if (response.Error != ErrorCode.None)
                {
                    primaryError = MapHttpError(response);
                }
                else
                {
                    var decodeWatch = Stopwatch.StartNew();
                    primaryError = ParseJsonApi(response.Body, query, out entry);
                    decodeMs += decodeWatch.Elapsed.TotalMilliseconds;
                }

                if (primaryError == ErrorCode.None) break;

                // One short retry for transient transport faults, sharing this total budget.
                // A definitive 4xx rejection is deterministic, so it is never repeated.
                if (IsHardClientRejection(response)) break;
                if (!RetryPolicy.CanRetry(primaryError, retryCount, RemainingMs(stopwatch))) break;
                await Task.Delay(RetryPolicy.BackoffMs, ct).ConfigureAwait(false);
                retryCount++;
            }

            if (primaryError == ErrorCode.None)
            {
                result.Error = ErrorCode.None;
                result.Value = entry;
                result.Source = "jsonapi";
                result.NetMs = netMs;
                result.DecodeMs = decodeMs;
                result.RetryCount = retryCount;
                return result;
            }

            // Only a healthy but empty/invalid jsonapi answer is worth a suggest retry.
            bool canDowngrade = primaryError == ErrorCode.NotFound || primaryError == ErrorCode.Parse;
            if (canDowngrade)
            {
                int suggestRemaining = RemainingMs(stopwatch);
                if (suggestRemaining > SuggestBudgetFloorMs)
                {
                    HttpResponseData suggest = await _transport.SendAsync(
                        "GET",
                        _baseUrl + "/suggest?num=5&ver=3.0&doctype=json&q=" + Uri.EscapeDataString(query),
                        null, null,
                        BuildHeaders(),
                        Math.Min(_connectTimeoutMs, suggestRemaining),
                        suggestRemaining,
                        ct).ConfigureAwait(false);

                    netMs += suggest.NetMs;

                    ErrorCode suggestError;
                    if (suggest.Error != ErrorCode.None)
                    {
                        suggestError = suggest.Error;
                    }
                    else
                    {
                        var decodeWatch = Stopwatch.StartNew();
                        WordEntry suggestEntry;
                        suggestError = ParseSuggest(suggest.Body, query, out suggestEntry);
                        decodeMs += decodeWatch.Elapsed.TotalMilliseconds;

                        if (suggestError == ErrorCode.None)
                        {
                            result.Error = ErrorCode.None;
                            result.Value = suggestEntry;
                            result.Source = "suggest";
                            result.NetMs = netMs;
                            result.DecodeMs = decodeMs;
                            result.RetryCount = retryCount;
                            return result;
                        }
                    }

                    // The downgrade ran and failed on its own merits (429, timeout, network,
                    // unparseable or missing): report that, not the jsonapi miss that triggered it.
                    result.Error = suggestError;
                    result.Source = "suggest";
                    result.NetMs = netMs;
                    result.DecodeMs = decodeMs;
                    result.RetryCount = retryCount;
                    return result;
                }
            }

            result.Error = primaryError;
            result.Source = "jsonapi";
            result.NetMs = netMs;
            result.DecodeMs = decodeMs;
            result.RetryCount = retryCount;
            return result;
        }

        /// <summary>
        /// The transport collapses every HTTP rejection into Network; keep 5xx distinct so
        /// the network policy can tell a transient outage from a client error.
        /// </summary>
        private static ErrorCode MapHttpError(HttpResponseData response)
        {
            if (response.Error != ErrorCode.Network && response.Error != ErrorCode.RateLimited)
                return response.Error;
            if (response.StatusCode <= 0) return response.Error;
            return RetryPolicy.ClassifyHttpStatus(response.StatusCode);
        }

        /// <summary>4xx means the request itself was rejected; only 429 is worth repeating.</summary>
        private static bool IsHardClientRejection(HttpResponseData response)
        {
            int status = response.StatusCode;
            return status >= 400 && status <= 499 && status != 429;
        }

        private int RemainingMs(Stopwatch stopwatch)
        {
            long left = _totalTimeoutMs - (long)stopwatch.Elapsed.TotalMilliseconds;
            if (left <= 0) return 0;
            return left > int.MaxValue ? int.MaxValue : (int)left;
        }

        private static Dictionary<string, string> BuildHeaders()
        {
            return new Dictionary<string, string>
            {
                { "User-Agent", WinHttpTransport.BrowserUserAgent },
                { "Referer", "https://dict.youdao.com/" },
                { "Accept", "application/json, text/plain, */*" }
            };
        }

        private static ErrorCode ParseJsonApi(byte[] body, string requestedWord, out WordEntry entry)
        {
            entry = null;
            string text = YoudaoJson.DecodeUtf8(body);
            if (text.Trim().Length == 0) return ErrorCode.Parse;

            object node;
            try
            {
                node = YoudaoJson.Parse(text);
            }
            catch (Exception)
            {
                return ErrorCode.Parse;
            }

            IDictionary<string, object> root = YoudaoJson.Dict(node);
            if (root == null) return ErrorCode.Parse;

            WordEntry parsed = ExtractWord(root, requestedWord);
            if (parsed.Definitions.Length == 0) return ErrorCode.NotFound;

            entry = parsed;
            return ErrorCode.None;
        }

        private static WordEntry ExtractWord(IDictionary<string, object> root, string requestedWord)
        {
            var entry = new WordEntry();

            string phrase = YoudaoJson.TextOf(YoudaoJson.Get(root, "return-phrase"));
            entry.Word = phrase.Length > 0 ? phrase : requestedWord;

            // Modern payloads nest under ec.word[0]; older ones under ce.word[0].
            object wordNode = FirstWord(YoudaoJson.Get(YoudaoJson.Dict(YoudaoJson.Get(root, "ec")), "word"));
            if (wordNode == null)
                wordNode = FirstWord(YoudaoJson.Get(YoudaoJson.Dict(YoudaoJson.Get(root, "ce")), "word"));

            IDictionary<string, object> wordDict = YoudaoJson.Dict(wordNode) ?? root;

            entry.UsPhone = YoudaoJson.TextOf(Take(wordDict, root, "usphone"));
            entry.UkPhone = YoudaoJson.TextOf(Take(wordDict, root, "ukphone"));

            var definitions = new List<string>();
            CollectDefinitions(Take(wordDict, root, "trs"), definitions);
            entry.Definitions = definitions.ToArray();

            entry.Forms = ExtractForms(Take(wordDict, root, "wfs"));
            entry.Examples = ExtractExamples(Take(wordDict, root, "blng_sents_part"));
            entry.Synonyms = ExtractSynonyms(Take(wordDict, root, "syno"));
            entry.Phrases = ExtractPhrases(Take(wordDict, root, "phrs"));

            return entry;
        }

        private static object FirstWord(object wordsNode)
        {
            foreach (object item in YoudaoJson.Items(wordsNode))
                return item;
            return null;
        }

        /// <summary>Word-scoped value, falling back to the document root.</summary>
        private static object Take(IDictionary<string, object> wordDict, IDictionary<string, object> root, string key)
        {
            object value = YoudaoJson.Get(wordDict, key);
            if (value == null && !ReferenceEquals(wordDict, root))
                value = YoudaoJson.Get(root, key);
            return value;
        }

        private static void CollectDefinitions(object trsNode, List<string> sink)
        {
            foreach (object trsItem in YoudaoJson.Items(trsNode))
            {
                IDictionary<string, object> trsDict = YoudaoJson.Dict(trsItem);
                object trNode = trsDict != null ? YoudaoJson.Get(trsDict, "tr") : trsItem;

                foreach (object trItem in YoudaoJson.Items(trNode))
                {
                    IDictionary<string, object> trDict = YoudaoJson.Dict(trItem);
                    object lNode = trDict != null ? YoudaoJson.Get(trDict, "l") : trItem;

                    foreach (object lItem in YoudaoJson.Items(lNode))
                    {
                        IDictionary<string, object> lDict = YoudaoJson.Dict(lItem);
                        object iNode = lDict != null ? YoudaoJson.Get(lDict, "i") : lItem;
                        YoudaoJson.CollectText(iNode, sink);
                    }
                }
            }
        }

        private static TextPair[] ExtractForms(object wfsNode)
        {
            var forms = new List<TextPair>();
            foreach (object item in YoudaoJson.Items(wfsNode))
            {
                IDictionary<string, object> dict = YoudaoJson.Dict(item);
                object wfNode = dict != null ? YoudaoJson.Get(dict, "wf") : item;
                IDictionary<string, object> wf = YoudaoJson.Dict(wfNode);
                if (wf == null) continue;

                string name = YoudaoJson.TextOf(YoudaoJson.Get(wf, "name"));
                string value = YoudaoJson.TextOf(YoudaoJson.Get(wf, "value"));
                if (name.Length == 0 && value.Length == 0) continue;
                forms.Add(new TextPair { Text = name, Meaning = value });
            }
            return forms.ToArray();
        }

        private static TextPair[] ExtractExamples(object sentencePartNode)
        {
            IDictionary<string, object> holder = YoudaoJson.Dict(sentencePartNode);
            object pairs = holder != null ? YoudaoJson.Get(holder, "sentence-pair") : sentencePartNode;

            var examples = new List<TextPair>();
            foreach (object item in YoudaoJson.Items(pairs))
            {
                IDictionary<string, object> dict = YoudaoJson.Dict(item);
                if (dict == null) continue;

                string sentence = YoudaoJson.TextOf(YoudaoJson.Get(dict, "sentence"));
                string translation = YoudaoJson.TextOf(YoudaoJson.Get(dict, "sentence-translation"));
                if (sentence.Length == 0) continue;
                examples.Add(new TextPair { Text = sentence, Meaning = translation });
            }
            return examples.ToArray();
        }

        private static string[] ExtractSynonyms(object synoNode)
        {
            IDictionary<string, object> holder = YoudaoJson.Dict(synoNode);
            object synos = holder != null ? YoudaoJson.Get(holder, "synos") : synoNode;

            var synonyms = new List<string>();
            foreach (object item in YoudaoJson.Items(synos))
            {
                IDictionary<string, object> dict = YoudaoJson.Dict(item);
                if (dict == null)
                {
                    string plain = YoudaoJson.TextOf(item);
                    if (plain.Length > 0) synonyms.Add(plain);
                    continue;
                }

                string tran = YoudaoJson.TextOf(YoudaoJson.Get(dict, "tran"));
                if (tran.Length > 0)
                {
                    synonyms.Add(tran);
                    continue;
                }

                var words = new List<string>();
                foreach (object hwd in YoudaoJson.Items(YoudaoJson.Get(dict, "hwds")))
                {
                    string word = YoudaoJson.TextOf(YoudaoJson.Get(YoudaoJson.Dict(hwd), "w"));
                    if (word.Length > 0) words.Add(word);
                }
                if (words.Count > 0) synonyms.Add(string.Join(", ", words.ToArray()));
            }
            return synonyms.ToArray();
        }

        private static TextPair[] ExtractPhrases(object phrsNode)
        {
            var phrases = new List<TextPair>();
            foreach (object item in YoudaoJson.Items(phrsNode))
            {
                IDictionary<string, object> dict = YoudaoJson.Dict(item);
                object phrNode = dict != null ? YoudaoJson.Get(dict, "phr") : item;
                IDictionary<string, object> phr = YoudaoJson.Dict(phrNode);
                if (phr == null) continue;

                string headword = YoudaoJson.TextOf(YoudaoJson.Get(phr, "headword"));
                if (headword.Length == 0) headword = YoudaoJson.TextOf(YoudaoJson.Get(phr, "text"));

                var meanings = new List<string>();
                CollectDefinitions(YoudaoJson.Get(phr, "trs"), meanings);
                if (headword.Length == 0 && meanings.Count == 0) continue;

                phrases.Add(new TextPair
                {
                    Text = headword,
                    Meaning = meanings.Count > 0 ? meanings[0] : ""
                });
            }
            return phrases.ToArray();
        }

        private static ErrorCode ParseSuggest(byte[] body, string requestedWord, out WordEntry entry)
        {
            entry = null;
            string text = YoudaoJson.DecodeUtf8(body);
            if (text.Trim().Length == 0) return ErrorCode.Parse;

            object node;
            try
            {
                node = YoudaoJson.Parse(text);
            }
            catch (Exception)
            {
                return ErrorCode.Parse;
            }

            IDictionary<string, object> root = YoudaoJson.Dict(node);
            if (root == null) return ErrorCode.Parse;

            IDictionary<string, object> data = YoudaoJson.Dict(YoudaoJson.Get(root, "data"));
            string normalized = requestedWord.Trim().ToLowerInvariant();

            foreach (object item in YoudaoJson.Items(YoudaoJson.Get(data, "entries")))
            {
                IDictionary<string, object> dict = YoudaoJson.Dict(item);
                if (dict == null) continue;

                string headword = YoudaoJson.TextOf(YoudaoJson.Get(dict, "entry"));
                if (headword.Trim().ToLowerInvariant() != normalized) continue;

                string explain = YoudaoJson.TextOf(YoudaoJson.Get(dict, "explain"));
                if (explain.Length == 0) continue;

                entry = new WordEntry
                {
                    Word = headword.Trim(),
                    Definitions = YoudaoJson.SplitLines(explain)
                };
                return ErrorCode.None;
            }

            return ErrorCode.NotFound;
        }
    }
}