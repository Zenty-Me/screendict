using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;

namespace ScreenDict.Net
{
    /// <summary>
    /// fanyi.youdao.com/webtranslate client: signed key exchange, AES-128-CBC payloads,
    /// and a single cache-refresh retry when the cached key stops working.
    /// </summary>
    public sealed class YoudaoSentenceProvider : ICaptureSentenceProvider, IProviderProfile
    {
        private const string ClientName = "fanyideskweb";
        private const string ProductName = "webfanyi";
        private const string KeyId = "webfanyi";
        private const string StaticKey = "asdjnjfenknafdfsdfsd";
        private const long KeyTtlMs = 60L * 60L * 1000L;

        private readonly IHttpTransport _transport;
        private readonly Func<string> _getUserId;
        private readonly Action<string> _setUserId;
        private readonly string _baseUrl;
        private readonly int _connectTimeoutMs;
        private readonly int _totalTimeoutMs;

        private readonly object _sync = new object();
        private readonly SemaphoreSlim _keyGate = new SemaphoreSlim(1, 1);

        private KeyData _key;
        private string _userId;
        private string _ncoo;

        public YoudaoSentenceProvider(IHttpTransport transport,
            Func<string> getUserId = null,
            Action<string> setUserId = null,
            string baseUrl = "https://dict.youdao.com",
            int connectTimeoutMs = 2000,
            int totalTimeoutMs = 4000)
        {
            if (transport == null) throw new ArgumentNullException("transport");
            _transport = transport;
            _getUserId = getUserId;
            _setUserId = setUserId;
            _baseUrl = string.IsNullOrEmpty(baseUrl) ? "https://dict.youdao.com" : baseUrl.TrimEnd('/');
            _connectTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : WinHttpTransport.DefaultConnectTimeoutMs;
            _totalTimeoutMs = totalTimeoutMs > 0 ? totalTimeoutMs : WinHttpTransport.DefaultTotalTimeoutMs;
        }

        public string CacheId { get { return "youdao"; } }
        public int TotalBudgetMs { get { return _totalTimeoutMs; } }

        /// <summary>Auto-detect source and translate to the account default target.</summary>
        public async Task<LookupResult<string>> TranslateAsync(string text, CancellationToken ct)
        {
            PostOutcome post = await TranslateCoreAsync(text, "", ct).ConfigureAwait(false);
            var result = new LookupResult<string>
            {
                Error = post.Error,
                NetMs = post.NetMs,
                DecodeMs = post.DecodeMs
            };
            if (post.Error == ErrorCode.None)
            {
                result.Value = post.Text;
                result.Source = "webtranslate";
            }
            return result;
        }

        /// <summary>
        /// Same request path with to=zh-CHS. Outer translateResult slots are preserved in order,
        /// each as src text plus its concatenated tgt text.
        /// </summary>
        public async Task<LookupResult<TextPair[]>> TranslateToChineseParagraphsAsync(string text, CancellationToken ct)
        {
            PostOutcome post = await TranslateCoreAsync(text, "zh-CHS", ct).ConfigureAwait(false);
            var result = new LookupResult<TextPair[]>
            {
                Error = post.Error,
                NetMs = post.NetMs,
                DecodeMs = post.DecodeMs
            };
            if (post.Error == ErrorCode.None)
            {
                result.Value = post.Pairs;
                result.Source = "webtranslate";
            }
            return result;
        }

        private async Task<PostOutcome> TranslateCoreAsync(string text, string to, CancellationToken ct)
        {
            var outcome = new PostOutcome();
            string input = (text ?? "").Trim();
            if (input.Length == 0)
            {
                outcome.Error = ErrorCode.Parse;
                return outcome;
            }

            var stopwatch = Stopwatch.StartNew();
            double netMs = 0;
            double decodeMs = 0;
            string userId = EnsureUserId();
            bool refreshed = false;

            while (true)
            {
                int remaining = RemainingMs(stopwatch);
                if (remaining <= 0)
                {
                    outcome.Error = ErrorCode.Timeout;
                    break;
                }

                KeyFetch keyFetch = await EnsureKeyAsync(stopwatch, ct).ConfigureAwait(false);
                netMs += keyFetch.NetMs;
                decodeMs += keyFetch.DecodeMs;

                if (keyFetch.Key == null)
                {
                    outcome.Error = keyFetch.Error;
                    break;
                }

                remaining = RemainingMs(stopwatch);
                if (remaining <= 0)
                {
                    outcome.Error = ErrorCode.Timeout;
                    break;
                }

                PostOutcome post = await PostAsync(input, to, keyFetch.Key, userId, remaining, ct)
                    .ConfigureAwait(false);
                netMs += post.NetMs;
                decodeMs += post.DecodeMs;

                if (post.Error != ErrorCode.None)
                {
                    outcome.Error = post.Error;
                    break;
                }
                if (post.Success)
                {
                    outcome.Success = true;
                    outcome.Text = post.Text;
                    outcome.Pairs = post.Pairs;
                    break;
                }
                if (post.RateLimited)
                {
                    outcome.Error = ErrorCode.RateLimited;
                    break;
                }

                // Poisoned key: drop it and refresh once inside the same budget.
                // Never a fast retry: the refresh is the only recourse.
                InvalidateKeyCache();
                if (refreshed)
                {
                    outcome.Error = ErrorCode.KeyPoisoned;
                    break;
                }
                refreshed = true;
            }

            outcome.NetMs = netMs;
            outcome.DecodeMs = decodeMs;
            return outcome;
        }

        public void InvalidateKeyCache()
        {
            lock (_sync) { _key = null; }
        }

        private int RemainingMs(Stopwatch stopwatch)
        {
            long left = _totalTimeoutMs - (long)stopwatch.Elapsed.TotalMilliseconds;
            int local = left <= 0 ? 0 : (left > int.MaxValue ? int.MaxValue : (int)left);
            return LookupBudget.ClampRemainingMs(local);
        }

        private async Task<KeyFetch> EnsureKeyAsync(Stopwatch stopwatch, CancellationToken ct)
        {
            lock (_sync)
            {
                if (IsKeyFresh(_key)) return new KeyFetch { Key = _key };
            }

            // Queued waiters must not spend their budget on the gate: both the wait and the
            // key fetch are bounded by what is left of the caller's single total budget.
            int waitLeft = RemainingMs(stopwatch);
            if (waitLeft <= 0) return new KeyFetch { Error = ErrorCode.Timeout };
            if (!await _keyGate.WaitAsync(waitLeft, ct).ConfigureAwait(false))
                return new KeyFetch { Error = ErrorCode.Timeout };
            try
            {
                lock (_sync)
                {
                    if (IsKeyFresh(_key)) return new KeyFetch { Key = _key };
                }

                int left = RemainingMs(stopwatch);
                if (left <= 0) return new KeyFetch { Error = ErrorCode.Timeout };
                return await FetchKeyAsync(left, ct).ConfigureAwait(false);
            }
            finally
            {
                _keyGate.Release();
            }
        }

        private static bool IsKeyFresh(KeyData key)
        {
            return key != null && MonoClock.NowMs - key.FetchedAtMs < KeyTtlMs;
        }

        private async Task<KeyFetch> FetchKeyAsync(int remainingMs, CancellationToken ct)
        {
            var fetch = new KeyFetch();
            string mysticTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            string sign = HashUtil.Md5Hex("client=" + ClientName + "&mysticTime=" + mysticTime +
                                          "&product=" + ProductName + "&key=" + StaticKey);
            string url = _baseUrl + "/webtranslate/key?keyid=" + KeyId + "-key-getter"
                         + "&sign=" + sign
                         + "&client=" + ClientName
                         + "&product=" + ProductName
                         + "&appVersion=1.0.0&vendor=web"
                         + "&pointParam=client,mysticTime,product"
                         + "&mysticTime=" + mysticTime
                         + "&keyfrom=fanyi.web&mid=1&screen=1&model=1&network=wifi&abtest=0&yduuid=abcdefg";

            HttpResponseData response = await _transport.SendAsync("GET", url, null, null,
                BuildHeaders("https://fanyi.youdao.com/"), Math.Min(_connectTimeoutMs, remainingMs),
                remainingMs, ct).ConfigureAwait(false);

            fetch.NetMs = response.NetMs;
            fetch.Error = HttpOutcome.Classify(response);
            if (fetch.Error != ErrorCode.None) return fetch;

            var decodeWatch = Stopwatch.StartNew();
            KeyData key = ParseKeyPayload(response.Body);
            fetch.DecodeMs = decodeWatch.Elapsed.TotalMilliseconds;

            if (key == null)
            {
                fetch.Error = ErrorCode.KeyPoisoned;
                return fetch;
            }

            key.FetchedAtMs = MonoClock.NowMs;
            lock (_sync) { _key = key; }
            fetch.Key = key;
            fetch.Error = ErrorCode.None;
            return fetch;
        }

        private static KeyData ParseKeyPayload(byte[] body)
        {
            string text = YoudaoJson.DecodeUtf8(body);
            if (text.Trim().Length == 0) return null;

            try
            {
                IDictionary<string, object> root = YoudaoJson.Dict(YoudaoJson.Parse(text));
                IDictionary<string, object> data = YoudaoJson.Dict(YoudaoJson.Get(root, "data"));
                if (data == null) return null;

                string aesKey = YoudaoJson.TextOf(YoudaoJson.Get(data, "aesKey"));
                string aesIv = YoudaoJson.TextOf(YoudaoJson.Get(data, "aesIv"));
                string secretKey = YoudaoJson.TextOf(YoudaoJson.Get(data, "secretKey"));
                if (aesKey.Length == 0 || aesIv.Length == 0 || secretKey.Length == 0) return null;

                return new KeyData { AesKey = aesKey, AesIv = aesIv, SecretKey = secretKey };
            }
            catch (Exception)
            {
                return null;
            }
        }

        private async Task<PostOutcome> PostAsync(string input, string to, KeyData key, string userId,
            int remainingMs, CancellationToken ct)
        {
            var outcome = new PostOutcome();

            string mysticTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            string sign = HashUtil.Md5Hex("client=" + ClientName + "&mysticTime=" + mysticTime +
                                          "&product=" + ProductName + "&key=" + key.SecretKey);

            string form = "i=" + Uri.EscapeDataString(input)
                          + "&from=auto&to=" + (to ?? "") + "&useTerm=false&dictResult=true"
                          + "&keyid=" + KeyId
                          + "&sign=" + sign
                          + "&client=" + ClientName
                          + "&product=" + ProductName
                          + "&appVersion=1.0.0&vendor=web"
                          + "&pointParam=client,mysticTime,product"
                          + "&mysticTime=" + mysticTime
                          + "&keyfrom=fanyi.web&mid=1&screen=1&model=1&network=wifi&abtest=0&yduuid=abcdefg";

            var headers = BuildHeaders("https://fanyi.youdao.com/");
            headers["Cookie"] = "OUTFOX_SEARCH_USER_ID=" + userId + "; OUTFOX_SEARCH_USER_ID_NCOO=" + Ncoo();

            HttpResponseData response = await _transport.SendAsync("POST", _baseUrl + "/webtranslate",
                Encoding.UTF8.GetBytes(form), "application/x-www-form-urlencoded", headers,
                Math.Min(_connectTimeoutMs, remainingMs), remainingMs, ct).ConfigureAwait(false);

            outcome.NetMs = response.NetMs;
            outcome.Error = HttpOutcome.Classify(response);
            if (outcome.Error != ErrorCode.None) return outcome;

            var decodeWatch = Stopwatch.StartNew();
            // Structured calls keep their parsed slots so paragraph alignment can reject them.
            DecodePayload(response.Body, key, outcome, !string.IsNullOrEmpty(to));
            outcome.DecodeMs = decodeWatch.Elapsed.TotalMilliseconds;
            return outcome;
        }

        private static void DecodePayload(byte[] body, KeyData key, PostOutcome outcome,
            bool keepEmptySlots)
        {
            string decrypted;
            try
            {
                decrypted = Decrypt(key, body);
            }
            catch (Exception)
            {
                return; // poison: caller refreshes the key once
            }

            if (decrypted == null) return;

            object node;
            try
            {
                node = YoudaoJson.Parse(decrypted);
            }
            catch (Exception)
            {
                return;
            }

            IDictionary<string, object> root = YoudaoJson.Dict(node);
            if (root == null) return;

            long code = ReadCode(YoudaoJson.Get(root, "code"));
            if (code != 0)
            {
                if (code == 429 || code == 411 || code == 50) outcome.RateLimited = true;
                return;
            }

            // Any non-null array node is a paragraph list, even a zero-length one;
            // a missing, string or object node is not a slot list at all.
            object translateResult = YoudaoJson.Get(root, "translateResult");
            bool slotArray = translateResult is IEnumerable && !(translateResult is string)
                             && !(translateResult is IDictionary<string, object>);

            var segments = new List<string>();
            var pairs = new List<TextPair>();
            foreach (object paragraph in YoudaoJson.Items(translateResult))
            {
                var src = new StringBuilder();
                var tgt = new StringBuilder();
                foreach (object segment in YoudaoJson.Items(paragraph))
                {
                    IDictionary<string, object> dict = YoudaoJson.Dict(segment);
                    if (dict != null)
                    {
                        src.Append(YoudaoJson.TextOf(YoudaoJson.Get(dict, "src")));
                        tgt.Append(YoudaoJson.TextOf(YoudaoJson.Get(dict, "tgt")));
                    }
                    else
                    {
                        tgt.Append(YoudaoJson.TextOf(segment));
                    }
                }

                // Every outer slot is kept, empty ones included, so paragraph order survives.
                string line = tgt.ToString().Trim();
                pairs.Add(new TextPair { Text = src.ToString().Trim(), Meaning = line });
                if (line.Length > 0) segments.Add(line);
            }

            string translated = string.Join("\n", segments.ToArray());
            if (translated.Length == 0)
            {
                // A code-0 translateResult whose slots carry no meaning is a paragraph mismatch,
                // not a poisoned key: the caller aligns the slots and falls back per block.
                // Zero slots from an empty array are a valid answer, so keep them too.
                if (keepEmptySlots && (pairs.Count > 0 || slotArray))
                {
                    outcome.Success = true;
                    outcome.Pairs = pairs.ToArray();
                }
                return; // plain path: poison, caller refreshes the key once
            }

            outcome.Success = true;
            outcome.Text = translated;
            outcome.Pairs = pairs.ToArray();
        }

        private static long ReadCode(object node)
        {
            if (node == null) return -1;
            var text = node as string;
            if (text != null)
            {
                long parsed;
                return long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
                    ? parsed
                    : -1;
            }
            try { return Convert.ToInt64(node, CultureInfo.InvariantCulture); }
            catch (Exception) { return -1; }
        }

        /// <summary>
        /// AES-128-CBC with MD5(aesKey)/MD5(aesIv) raw 16-byte digests as key and IV.
        /// The 32-char hex form is never the AES key.
        /// </summary>
        private static string Decrypt(KeyData key, byte[] body)
        {
            string cipher = YoudaoJson.DecodeUtf8(body);
            var sb = new StringBuilder(cipher.Length);
            for (int i = 0; i < cipher.Length; i++)
            {
                char c = cipher[i];
                if (char.IsWhiteSpace(c)) continue;
                if (c == '-') c = '+';
                else if (c == '_') c = '/';
                sb.Append(c);
            }
            cipher = sb.ToString();
            if (cipher.Length == 0) return null;

            int pad = cipher.Length % 4;
            if (pad != 0) cipher = cipher.PadRight(cipher.Length + (4 - pad), '=');

            byte[] raw = Convert.FromBase64String(cipher);

            using (Aes aes = Aes.Create())
            {
                aes.KeySize = 128;
                aes.BlockSize = 128;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = HashUtil.Md5Raw(key.AesKey);
                aes.IV = HashUtil.Md5Raw(key.AesIv);

                using (ICryptoTransform decryptor = aes.CreateDecryptor())
                {
                    byte[] plain = decryptor.TransformFinalBlock(raw, 0, raw.Length);
                    string text = Encoding.UTF8.GetString(plain);

                    int start = text.IndexOf('{');
                    if (start > 0) text = text.Substring(start);
                    int end = text.LastIndexOf('}');
                    if (end >= 0) text = text.Substring(0, end + 1);
                    return text;
                }
            }
        }

        private string EnsureUserId()
        {
            lock (_sync)
            {
                if (!string.IsNullOrEmpty(_userId)) return _userId;
            }

            string userId = null;
            if (_getUserId != null)
            {
                try { userId = _getUserId(); }
                catch (Exception) { userId = null; }
            }

            userId = string.IsNullOrEmpty(userId) ? GenerateUserId() : userId.Trim();

            if (_setUserId != null)
            {
                try { _setUserId(userId); }
                catch (Exception) { }
            }

            lock (_sync) { _userId = userId; }
            return userId;
        }

        private string Ncoo()
        {
            lock (_sync)
            {
                if (string.IsNullOrEmpty(_ncoo)) _ncoo = GenerateNcoo();
                return _ncoo;
            }
        }

        private static readonly Random Rng = new Random();

        private static string GenerateUserId()
        {
            lock (Rng)
            {
                string head = Rng.Next(100000000, 1000000000).ToString(CultureInfo.InvariantCulture) + "0";
                return head + "@10." + Rng.Next(0, 256).ToString(CultureInfo.InvariantCulture)
                       + "." + Rng.Next(0, 256).ToString(CultureInfo.InvariantCulture)
                       + "." + Rng.Next(1, 255).ToString(CultureInfo.InvariantCulture);
            }
        }

        private static string GenerateNcoo()
        {
            lock (Rng)
            {
                return Rng.Next(100000000, 1000000000).ToString(CultureInfo.InvariantCulture)
                       + "." + Rng.Next(100000000, 1000000000).ToString(CultureInfo.InvariantCulture);
            }
        }

        private static Dictionary<string, string> BuildHeaders(string referer)
        {
            return new Dictionary<string, string>
            {
                { "User-Agent", WinHttpTransport.BrowserUserAgent },
                { "Referer", referer },
                { "Accept", "application/json, text/plain, */*" }
            };
        }

        private sealed class KeyData
        {
            public string AesKey = "";
            public string AesIv = "";
            public string SecretKey = "";
            public long FetchedAtMs;
        }

        private sealed class KeyFetch
        {
            public KeyData Key;
            public ErrorCode Error = ErrorCode.Network;
            public double NetMs;
            public double DecodeMs;
        }

        private sealed class PostOutcome
        {
            public ErrorCode Error = ErrorCode.None;
            public bool Success;
            public bool RateLimited;
            public string Text = "";
            public TextPair[] Pairs;
            public double NetMs;
            public double DecodeMs;
        }
    }
}