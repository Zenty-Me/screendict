using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using ScreenDict.Core;

namespace ScreenDict.Net
{
    /// <summary>
    /// OpenAI-compatible Chat Completions translation provider (supports DeepSeek, Qwen, Gemini,
    /// local Ollama, etc.). API keys are sent only in the Authorization header and never logged.
    /// </summary>
    public sealed class OpenAiSentenceProvider : ICaptureSentenceProvider, IProviderProfile
    {
        public const int DefaultTimeoutMs = 15000;
        public const int MinTimeoutMs = 4000;
        public const int MaxTimeoutMs = 60000;

        private readonly IHttpTransport _transport;
        private readonly string _endpoint;
        private readonly string _apiKey;
        private readonly string _model;
        private readonly int _connectTimeoutMs;
        private readonly int _totalTimeoutMs;
        private readonly string _cacheId;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        public OpenAiSentenceProvider(IHttpTransport transport,
            string baseUrl,
            string apiKey,
            string model,
            int totalTimeoutMs = DefaultTimeoutMs,
            int connectTimeoutMs = 4000)
        {
            if (transport == null) throw new ArgumentNullException("transport");
            _transport = transport;
            _endpoint = NormalizeEndpoint(baseUrl);
            _apiKey = (apiKey ?? "").Trim();
            _model = (model ?? "").Trim();
            _totalTimeoutMs = ClampTimeout(totalTimeoutMs);
            _connectTimeoutMs = connectTimeoutMs > 0 ? Math.Min(connectTimeoutMs, _totalTimeoutMs) : 4000;
            _cacheId = "openai:" + ShortHash(_endpoint + "|" + _model);
        }

        public string CacheId { get { return _cacheId; } }
        public int TotalBudgetMs { get { return _totalTimeoutMs; } }

        public static int ClampTimeout(int timeoutMs)
        {
            if (timeoutMs <= 0) return DefaultTimeoutMs;
            if (timeoutMs < MinTimeoutMs) return MinTimeoutMs;
            if (timeoutMs > MaxTimeoutMs) return MaxTimeoutMs;
            return timeoutMs;
        }

        public async Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
        {
            string input = (text ?? "").Trim();
            if (input.Length == 0) return Failure<string>(ErrorCode.Parse, 0, 0);
            if (!IsConfigured()) return Failure<string>(ErrorCode.ConfigInvalid, 0, 0);

            string systemPrompt = ContainsCjk(input)
                ? "You are a concise translator. Translate the user text into natural English. Output only the translation."
                : "You are a concise translator. Translate the user text into natural Simplified Chinese. Output only the translation.";

            ChatOutcome chat = await CallChatAsync(systemPrompt, input, ct).ConfigureAwait(false);
            if (chat.Error != ErrorCode.None) return Failure<string>(chat.Error, chat.NetMs, chat.DecodeMs);

            string translated = (chat.Content ?? "").Trim();
            if (translated.Length == 0) return Failure<string>(ErrorCode.Parse, chat.NetMs, chat.DecodeMs);

            return new LookupResult<string>
            {
                Error = ErrorCode.None,
                Value = translated,
                Source = "openai",
                NetMs = chat.NetMs,
                DecodeMs = chat.DecodeMs
            };
        }

        public async Task<LookupResult<TextPair[]>> TranslateToChineseParagraphsAsync(string text, CancellationToken ct)
        {
            string input = (text ?? "").Trim();
            if (input.Length == 0) return Failure<TextPair[]>(ErrorCode.Parse, 0, 0);
            if (!IsConfigured()) return Failure<TextPair[]>(ErrorCode.ConfigInvalid, 0, 0);

            string[] blocks = SplitNonEmptyLines(input);
            if (blocks.Length == 0) return Failure<TextPair[]>(ErrorCode.Parse, 0, 0);

            if (blocks.Length == 1)
            {
                ChatOutcome single = await CallChatAsync(
                    "You are a concise translator. Translate the user text into natural Simplified Chinese. Output only the translation with no explanation.",
                    blocks[0], ct).ConfigureAwait(false);
                if (single.Error != ErrorCode.None)
                    return Failure<TextPair[]>(single.Error, single.NetMs, single.DecodeMs);

                string meaning = (single.Content ?? "").Trim();
                if (meaning.Length == 0)
                    return Failure<TextPair[]>(ErrorCode.Parse, single.NetMs, single.DecodeMs);

                return new LookupResult<TextPair[]>
                {
                    Error = ErrorCode.None,
                    Value = new[] { new TextPair { Text = blocks[0], Meaning = meaning } },
                    Source = "openai",
                    NetMs = single.NetMs,
                    DecodeMs = single.DecodeMs
                };
            }

            string payload = _json.Serialize(blocks);
            ChatOutcome batch = await CallChatAsync(
                "You are a concise translator. The user sends a JSON array of text blocks. Translate each block into natural Simplified Chinese. Return ONLY a valid JSON array of strings with the exact same length and order. Do not merge or split items. Do not add markdown fences or commentary.",
                payload, ct).ConfigureAwait(false);
            if (batch.Error != ErrorCode.None)
                return Failure<TextPair[]>(batch.Error, batch.NetMs, batch.DecodeMs);

            string[] translated = TryParseJsonStringArray(batch.Content, blocks.Length);
            if (translated == null)
                return Failure<TextPair[]>(ErrorCode.Parse, batch.NetMs, batch.DecodeMs);

            var pairs = new TextPair[blocks.Length];
            for (int i = 0; i < blocks.Length; i++)
            {
                pairs[i] = new TextPair { Text = blocks[i], Meaning = translated[i] };
            }
            return new LookupResult<TextPair[]>
            {
                Error = ErrorCode.None,
                Value = pairs,
                Source = "openai",
                NetMs = batch.NetMs,
                DecodeMs = batch.DecodeMs
            };
        }

        private bool IsConfigured()
        {
            return _endpoint.Length > 0 && _model.Length > 0;
        }

        private async Task<ChatOutcome> CallChatAsync(string systemPrompt, string userPrompt, CancellationToken ct)
        {
            var outcome = new ChatOutcome();
            int remaining = LookupBudget.ClampRemainingMs(_totalTimeoutMs);
            if (remaining <= 0)
            {
                outcome.Error = ErrorCode.Timeout;
                return outcome;
            }

            var requestObj = new Dictionary<string, object>
            {
                { "model", _model },
                { "temperature", 0.1 },
                {
                    "messages", new object[]
                    {
                        new Dictionary<string, object> { { "role", "system" }, { "content", systemPrompt } },
                        new Dictionary<string, object> { { "role", "user" }, { "content", userPrompt } }
                    }
                }
            };

            byte[] body = Encoding.UTF8.GetBytes(_json.Serialize(requestObj));
            Dictionary<string, string> headers = null;
            if (_apiKey.Length > 0)
            {
                headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "Authorization", "Bearer " + _apiKey }
                };
            }

            HttpResponseData response = await _transport.SendAsync(
                "POST", _endpoint, body, "application/json; charset=utf-8", headers,
                Math.Min(_connectTimeoutMs, remaining), remaining, ct).ConfigureAwait(false);

            outcome.NetMs = response.NetMs;
            if (response.Error != ErrorCode.None)
            {
                if (response.StatusCode == 401 || response.StatusCode == 403)
                    outcome.Error = ErrorCode.AuthFailed;
                else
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
                var root = _json.DeserializeObject(jsonText) as Dictionary<string, object>;
                if (root == null) { outcome.Error = ErrorCode.Parse; return outcome; }

                object choicesObj;
                if (!root.TryGetValue("choices", out choicesObj)) { outcome.Error = ErrorCode.Parse; return outcome; }
                object[] choices = choicesObj as object[];
                if (choices == null || choices.Length == 0) { outcome.Error = ErrorCode.Parse; return outcome; }

                var first = choices[0] as Dictionary<string, object>;
                if (first == null) { outcome.Error = ErrorCode.Parse; return outcome; }

                object msgObj;
                if (!first.TryGetValue("message", out msgObj)) { outcome.Error = ErrorCode.Parse; return outcome; }
                var msg = msgObj as Dictionary<string, object>;
                if (msg == null) { outcome.Error = ErrorCode.Parse; return outcome; }

                object contentObj;
                if (!msg.TryGetValue("content", out contentObj)) { outcome.Error = ErrorCode.Parse; return outcome; }
                string content = contentObj as string;
                if (string.IsNullOrWhiteSpace(content)) { outcome.Error = ErrorCode.Parse; return outcome; }

                outcome.Content = content;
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

        private string[] TryParseJsonStringArray(string raw, int expectedCount)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string text = raw.Trim();
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                int firstNl = text.IndexOf('\n');
                int lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
                if (firstNl > 0 && lastFence > firstNl)
                    text = text.Substring(firstNl + 1, lastFence - firstNl - 1).Trim();
            }

            int start = text.IndexOf('[');
            int end = text.LastIndexOf(']');
            if (start < 0 || end <= start) return null;
            string slice = text.Substring(start, end - start + 1);

            try
            {
                object[] arr = _json.DeserializeObject(slice) as object[];
                if (arr == null || arr.Length != expectedCount) return null;
                var result = new string[expectedCount];
                for (int i = 0; i < expectedCount; i++)
                {
                    string item = arr[i] == null ? "" : Convert.ToString(arr[i]).Trim();
                    if (item.Length == 0) return null;
                    result[i] = item;
                }
                return result;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string NormalizeEndpoint(string baseUrl)
        {
            string trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
            if (trimmed.Length == 0) return "";
            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            return trimmed + "/chat/completions";
        }

        private static string[] SplitNonEmptyLines(string text)
        {
            string[] raw = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var list = new List<string>(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                string line = raw[i].Trim();
                if (line.Length > 0) list.Add(line);
            }
            return list.ToArray();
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

        private static string ShortHash(string value)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? ""));
                var sb = new StringBuilder(12);
                for (int i = 0; i < 6; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static LookupResult<T> Failure<T>(ErrorCode error, double netMs, double decodeMs)
        {
            return new LookupResult<T> { Error = error, NetMs = netMs, DecodeMs = decodeMs };
        }

        private sealed class ChatOutcome
        {
            public ErrorCode Error;
            public string Content;
            public double NetMs;
            public double DecodeMs;
        }
    }
}
