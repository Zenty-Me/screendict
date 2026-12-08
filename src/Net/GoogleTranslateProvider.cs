using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using ScreenDict.Core;

namespace ScreenDict.Net
{
    /// <summary>
    /// Keyless Google Translate (client=gtx) client supporting both single-sentence and
    /// multi-block paragraph translation.
    /// </summary>
    public sealed class GoogleTranslateProvider : ICaptureSentenceProvider, IProviderProfile
    {
        private readonly IHttpTransport _transport;
        private readonly string _baseUrl;
        private readonly int _connectTimeoutMs;
        private readonly int _totalTimeoutMs;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        public GoogleTranslateProvider(IHttpTransport transport,
            string baseUrl = "https://translate.googleapis.com",
            int connectTimeoutMs = 2000,
            int totalTimeoutMs = 4000)
        {
            if (transport == null) throw new ArgumentNullException("transport");
            _transport = transport;
            _baseUrl = string.IsNullOrEmpty(baseUrl) ? "https://translate.googleapis.com" : baseUrl.TrimEnd('/');
            _connectTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : WinHttpTransport.DefaultConnectTimeoutMs;
            _totalTimeoutMs = totalTimeoutMs > 0 ? totalTimeoutMs : WinHttpTransport.DefaultTotalTimeoutMs;
        }

        public string CacheId { get { return "google"; } }
        public int TotalBudgetMs { get { return _totalTimeoutMs; } }

        public async Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
        {
            string input = (text ?? "").Trim();
            if (input.Length == 0) return Failure<string>(ErrorCode.Parse, 0, 0);

            string targetLang = ContainsCjk(input) ? "en" : "zh-CN";
            FetchOutcome fetch = await FetchSegmentsAsync(input, targetLang, ct).ConfigureAwait(false);
            if (fetch.Error != ErrorCode.None) return Failure<string>(fetch.Error, fetch.NetMs, fetch.DecodeMs);

            var sb = new StringBuilder();
            for (int i = 0; i < fetch.Segments.Count; i++)
                sb.Append(fetch.Segments[i].Meaning);

            string joined = sb.ToString().Trim();
            if (joined.Length == 0) return Failure<string>(ErrorCode.Parse, fetch.NetMs, fetch.DecodeMs);

            return new LookupResult<string>
            {
                Error = ErrorCode.None,
                Value = joined,
                Source = "google",
                NetMs = fetch.NetMs,
                DecodeMs = fetch.DecodeMs
            };
        }

        public async Task<LookupResult<TextPair[]>> TranslateToChineseParagraphsAsync(string text, CancellationToken ct)
        {
            string input = (text ?? "").Trim();
            if (input.Length == 0) return Failure<TextPair[]>(ErrorCode.Parse, 0, 0);

            FetchOutcome fetch = await FetchSegmentsAsync(input, "zh-CN", ct).ConfigureAwait(false);
            if (fetch.Error != ErrorCode.None) return Failure<TextPair[]>(fetch.Error, fetch.NetMs, fetch.DecodeMs);

            TextPair[] pairs = BuildParagraphPairs(input, fetch.Segments);
            if (pairs == null || pairs.Length == 0)
                return Failure<TextPair[]>(ErrorCode.Parse, fetch.NetMs, fetch.DecodeMs);

            return new LookupResult<TextPair[]>
            {
                Error = ErrorCode.None,
                Value = pairs,
                Source = "google",
                NetMs = fetch.NetMs,
                DecodeMs = fetch.DecodeMs
            };
        }

        private async Task<FetchOutcome> FetchSegmentsAsync(string input, string targetLang, CancellationToken ct)
        {
            var outcome = new FetchOutcome();
            int remaining = LookupBudget.ClampRemainingMs(_totalTimeoutMs);
            if (remaining <= 0)
            {
                outcome.Error = ErrorCode.Timeout;
                return outcome;
            }

            string url = _baseUrl + "/translate_a/single?client=gtx&sl=auto&tl=" + Uri.EscapeDataString(targetLang) + "&dt=t";
            string encodedQ = Uri.EscapeDataString(input);
            HttpResponseData response;
            if (encodedQ.Length <= 1600)
            {
                response = await _transport.SendAsync(
                    "GET", url + "&q=" + encodedQ, null, null, null,
                    Math.Min(_connectTimeoutMs, remaining), remaining, ct).ConfigureAwait(false);
            }
            else
            {
                byte[] body = Encoding.UTF8.GetBytes("q=" + encodedQ);
                response = await _transport.SendAsync(
                    "POST", url, body, "application/x-www-form-urlencoded; charset=utf-8", null,
                    Math.Min(_connectTimeoutMs, remaining), remaining, ct).ConfigureAwait(false);
            }

            outcome.NetMs = response.NetMs;
            if (response.Error != ErrorCode.None)
            {
                outcome.Error = HttpOutcome.Classify(response);
                return outcome;
            }
            if (response.Body == null || response.Body.Length == 0)
            {
                outcome.Error = ErrorCode.Parse;
                return outcome;
            }

            var decodeWatch = Stopwatch.StartNew();
            try
            {
                string jsonText = Encoding.UTF8.GetString(response.Body);
                object[] root = _json.DeserializeObject(jsonText) as object[];
                if (root == null || root.Length == 0)
                {
                    outcome.Error = ErrorCode.Parse;
                    return outcome;
                }
                object[] rawSegments = root[0] as object[];
                if (rawSegments == null || rawSegments.Length == 0)
                {
                    outcome.Error = ErrorCode.Parse;
                    return outcome;
                }

                var segments = new List<TextPair>(rawSegments.Length);
                for (int i = 0; i < rawSegments.Length; i++)
                {
                    object[] seg = rawSegments[i] as object[];
                    if (seg == null || seg.Length < 2) continue;
                    string tgt = seg[0] as string;
                    string src = seg[1] as string;
                    if (string.IsNullOrEmpty(tgt) && string.IsNullOrEmpty(src)) continue;
                    segments.Add(new TextPair { Text = src ?? "", Meaning = tgt ?? "" });
                }
                if (segments.Count == 0)
                {
                    outcome.Error = ErrorCode.Parse;
                    return outcome;
                }
                outcome.Segments = segments;
                outcome.Error = ErrorCode.None;
                return outcome;
            }
            catch (Exception)
            {
                outcome.Error = ErrorCode.Parse;
                return outcome;
            }
            finally
            {
                outcome.DecodeMs = decodeWatch.Elapsed.TotalMilliseconds;
            }
        }

        private static TextPair[] BuildParagraphPairs(string input, List<TextPair> segments)
        {
            if (input.IndexOf('\n') < 0)
            {
                var srcAll = new StringBuilder();
                var tgtAll = new StringBuilder();
                for (int i = 0; i < segments.Count; i++)
                {
                    srcAll.Append(segments[i].Text);
                    tgtAll.Append(segments[i].Meaning);
                }
                return new[]
                {
                    new TextPair { Text = srcAll.ToString().Trim(), Meaning = tgtAll.ToString().Trim() }
                };
            }

            var pairs = new List<TextPair>();
            var curSrc = new StringBuilder();
            var curTgt = new StringBuilder();

            for (int i = 0; i < segments.Count; i++)
            {
                string s = (segments[i].Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
                string t = (segments[i].Meaning ?? "").Replace("\r\n", "\n").Replace('\r', '\n');

                string[] sParts = s.Split('\n');
                string[] tParts = t.Split('\n');

                if (sParts.Length == 1 && tParts.Length == 1)
                {
                    curSrc.Append(s);
                    curTgt.Append(t);
                    continue;
                }

                if (sParts.Length == tParts.Length)
                {
                    for (int p = 0; p < sParts.Length; p++)
                    {
                        curSrc.Append(sParts[p]);
                        curTgt.Append(tParts[p]);
                        if (p < sParts.Length - 1)
                            FlushParagraph(pairs, curSrc, curTgt);
                    }
                }
                else
                {
                    // Mismatched newline split inside one segment: flush on trailing newline only.
                    curSrc.Append(s.Replace("\n", " "));
                    curTgt.Append(t.Replace("\n", " "));
                    if (s.EndsWith("\n", StringComparison.Ordinal))
                        FlushParagraph(pairs, curSrc, curTgt);
                }
            }

            FlushParagraph(pairs, curSrc, curTgt);
            return pairs.ToArray();
        }

        private static void FlushParagraph(List<TextPair> pairs, StringBuilder curSrc, StringBuilder curTgt)
        {
            string src = curSrc.ToString().Trim();
            string tgt = curTgt.ToString().Trim();
            curSrc.Clear();
            curTgt.Clear();
            if (src.Length == 0 && tgt.Length == 0) return;
            pairs.Add(new TextPair { Text = src, Meaning = tgt });
        }

        private static bool ContainsCjk(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if ((c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3400' && c <= '\u4DBF'))
                    return true;
            }
            return false;
        }

        private static LookupResult<T> Failure<T>(ErrorCode error, double netMs, double decodeMs)
        {
            return new LookupResult<T> { Error = error, NetMs = netMs, DecodeMs = decodeMs };
        }

        private sealed class FetchOutcome
        {
            public ErrorCode Error;
            public List<TextPair> Segments;
            public double NetMs;
            public double DecodeMs;
        }
    }
}
