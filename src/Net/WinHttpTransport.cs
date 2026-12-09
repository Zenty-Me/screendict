using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;

namespace ScreenDict.Net
{
    /// <summary>Raw HTTP outcome. StatusCode is 0 when the exchange never completed.</summary>
    public sealed class HttpResponseData
    {
        public int StatusCode { get; set; }
        public string ContentType { get; set; } = "";
        public byte[] Body { get; set; } = new byte[0];
        public ErrorCode Error { get; set; }
        public double NetMs { get; set; }
    }

    public interface IHttpTransport : IDisposable
    {
        Task<HttpResponseData> SendAsync(string method, string url, byte[] body, string contentType,
            IDictionary<string, string> headers, int connectTimeoutMs, int totalTimeoutMs, CancellationToken ct);
    }

    /// <summary>
    /// WinHTTP-backed transport. Blocking WinHTTP calls run inside Task.Run so no async
    /// callback GCHandle is kept alive across a cancelled handle close.
    /// </summary>
    public sealed class WinHttpTransport : IHttpTransport
    {
        public const string BrowserUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
            "Chrome/122.0.0.0 Safari/537.36";

        public const int DefaultConnectTimeoutMs = 2000;
        public const int DefaultTotalTimeoutMs = 4000;

        private const int AccessTypeAutomaticProxy = 4;
        private const int AccessTypeNamedProxy = 3;
        private const int AccessTypeNoProxy = 1;
        private const int AccessTypeDefaultProxy = 0;

        private const int OptionDecompression = 118;
        private const int DecompressionGzipAndDeflate = 3;

        private const int QueryInfoContentType = 1;
        private const int QueryInfoStatusCode = 19;
        private const int QueryFlagNumber = 0x20000000;

        private const int FlagSecure = 0x00800000;
        private const int FlagRefresh = 0x00000100;      // WINHTTP_FLAG_BYPASS_PROXY_CACHE

        private const int AddReqFlagAdd = 0x20000000;
        private const int AddReqHeaderModifiers = unchecked((int)0xA0000000); // ADD | REPLACE

        private const int ErrorWinHttpTimeout = 12002;
        private const int ErrorWinHttpCannotConnect = 12029;
        private const int ErrorWinHttpConnectionAborted = 12030;
        private const int ErrorWinHttpConnectionReset = 12031;

        private const uint CallbackFlagConnectedToServer = 0x00000008;
        private const uint CallbackFlagSendingRequest = 0x00000010;

        /// <summary>One shared delegate: a per-request delegate would need pinning and could outlive its request.</summary>
        private static readonly WinHttpStatusCallback StatusCallbackDelegate = OnWinHttpStatus;
        private static readonly ConcurrentDictionary<IntPtr, AbortState> ActiveRequests =
            new ConcurrentDictionary<IntPtr, AbortState>();

        private static void OnWinHttpStatus(IntPtr hInternet, IntPtr dwContext, uint dwInternetStatus,
            IntPtr statusInformation, uint statusInformationLength)
        {
            if (dwInternetStatus != CallbackFlagConnectedToServer &&
                dwInternetStatus != CallbackFlagSendingRequest)
                return;
            try
            {
                AbortState state;
                if (ActiveRequests.TryGetValue(hInternet, out state))
                    Interlocked.Exchange(ref state.Connected, 1);
            }
            catch (Exception)
            {
                // Never let an exception escape a native callback: it would terminate the process.
            }
        }

        private const long ProxyCacheTtlTicks = TimeSpan.TicksPerSecond * 5;

        private readonly object _sessionLock = new object();
        private IntPtr _session;
        private IntPtr _directSession;
        private string _sessionProxyKey;
        private long _proxyCheckedTick;
        private bool _cachedHasManualProxy;
        private string _cachedProxy;
        private string _cachedBypass;
        private readonly List<IntPtr> _retiredSessions = new List<IntPtr>();
        private bool _disposed;

        public Task<HttpResponseData> SendAsync(string method, string url, byte[] body, string contentType,
            IDictionary<string, string> headers, int connectTimeoutMs, int totalTimeoutMs, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                return Task.FromCanceled<HttpResponseData>(ct);

            return Task.Run(() => SendCore(method, url, body, contentType, headers,
                connectTimeoutMs, totalTimeoutMs, ct));
        }

        private HttpResponseData SendCore(string method, string url, byte[] body, string contentType,
            IDictionary<string, string> headers, int connectTimeoutMs, int totalTimeoutMs, CancellationToken ct)
        {
            if (connectTimeoutMs <= 0) connectTimeoutMs = DefaultConnectTimeoutMs;
            if (totalTimeoutMs <= 0) totalTimeoutMs = DefaultTotalTimeoutMs;
            // The connect budget can never outlive the whole-exchange budget.
            if (connectTimeoutMs > totalTimeoutMs) connectTimeoutMs = totalTimeoutMs;

            var stopwatch = Stopwatch.StartNew();
            Uri uri;
            if (!TryParseHttpUri(url, out uri))
            {
                return new HttpResponseData
                {
                    Error = ErrorCode.Network,
                    NetMs = stopwatch.Elapsed.TotalMilliseconds
                };
            }

            bool preferDirect = IsDirectFirstHost(uri);
            bool usedManualProxy;
            int win32Error;
            HttpResponseData first = SendAttempt(method, uri, body, contentType, headers,
                connectTimeoutMs, totalTimeoutMs, ct, stopwatch, preferDirect, out usedManualProxy, out win32Error);

            if (ct.IsCancellationRequested)
                return first;

            // Direct-first domestic endpoints (e.g. Youdao) bypass flaky proxies; only if direct
            // fails before receiving any HTTP status (e.g. corporate intranet), fall back once to proxy.
            if (preferDirect && first.StatusCode == 0 &&
                (first.Error == ErrorCode.Network || first.Error == ErrorCode.Timeout))
            {
                int remaining = totalTimeoutMs - (int)stopwatch.ElapsedMilliseconds;
                if (remaining > 400)
                {
                    int retryConnect = Math.Min(connectTimeoutMs, remaining);
                    bool ignoredProxy;
                    int ignoredErr;
                    return SendAttempt(method, uri, body, contentType, headers,
                        retryConnect, remaining, ct, stopwatch, false, out ignoredProxy, out ignoredErr);
                }
            }

            // If a manual proxy (e.g. stale Clash/V2Ray port after abnormal exit) refuses connection,
            // fall back once to direct inside the remaining budget so direct-reachable endpoints still work.
            if (usedManualProxy && first.Error == ErrorCode.Network && win32Error == ErrorWinHttpCannotConnect)
            {
                int remaining = totalTimeoutMs - (int)stopwatch.ElapsedMilliseconds;
                if (remaining > 400)
                {
                    int retryConnect = Math.Min(connectTimeoutMs, remaining);
                    bool ignoredProxy;
                    int ignoredErr;
                    return SendAttempt(method, uri, body, contentType, headers,
                        retryConnect, remaining, ct, stopwatch, true, out ignoredProxy, out ignoredErr);
                }
            }

            // Stale keep-alive pool after proxy node switch or restart: rotate session and retry once.
            if (usedManualProxy && first.Error == ErrorCode.Network &&
                (win32Error == ErrorWinHttpConnectionAborted || win32Error == ErrorWinHttpConnectionReset))
            {
                int remaining = totalTimeoutMs - (int)stopwatch.ElapsedMilliseconds;
                if (remaining > 400)
                {
                    ResetProxySession();
                    int retryConnect = Math.Min(connectTimeoutMs, remaining);
                    bool ignoredProxy;
                    int ignoredErr;
                    return SendAttempt(method, uri, body, contentType, headers,
                        retryConnect, remaining, ct, stopwatch, false, out ignoredProxy, out ignoredErr);
                }
            }

            return first;
        }

        private HttpResponseData SendAttempt(string method, Uri uri, byte[] body, string contentType,
            IDictionary<string, string> headers, int connectTimeoutMs, int totalTimeoutMs, CancellationToken ct,
            Stopwatch stopwatch, bool forceDirect, out bool usedManualProxy, out int win32Error)
        {
            usedManualProxy = false;
            win32Error = 0;
            var result = new HttpResponseData();

            var abort = new AbortState();
            var guard = new RequestHandle();
            IntPtr hConnect = IntPtr.Zero;
            IntPtr hRequest = IntPtr.Zero;

            try
            {
                IntPtr hSession = EnsureSession(uri, forceDirect, out usedManualProxy);

                using (var internalCts = new CancellationTokenSource())
                using (ct.Register(delegate { abort.UserCanceled = true; CancelQuietly(internalCts); }))
                using (new Timer(delegate { abort.TimedOut = true; CancelQuietly(internalCts); },
                                 null, totalTimeoutMs, Timeout.Infinite))
                using (internalCts.Token.Register(guard.Close))
                {
                    if (abort.UserCanceled)
                        throw new OperationCanceledException(ct);

                    hConnect = WinHttpConnect(hSession, uri.Host, uri.Port, 0);
                    if (hConnect == IntPtr.Zero)
                        return Fail(result, stopwatch, abort, ct, totalTimeoutMs, ErrorCode.Network);

                    string verb = string.IsNullOrEmpty(method) ? "GET" : method;
                    IntPtr flags = new IntPtr((uri.Scheme == Uri.UriSchemeHttps ? FlagSecure : 0) | FlagRefresh);
                    hRequest = WinHttpOpenRequest(hConnect, verb, PathOf(uri), null, null,
                        IntPtr.Zero, flags.ToInt32());
                    if (hRequest == IntPtr.Zero)
                        return Fail(result, stopwatch, abort, ct, totalTimeoutMs, ErrorCode.Network);

                    // From here the guard owns hRequest; it is closed exactly once.
                    guard.Set(hRequest);

                    // Direct connections disarm on Connected/Sending; manual proxies skip ConnectedToServer
                    // because connecting to 127.0.0.1:7890 finishes in <1ms before CONNECT + TLS handshake.
                    uint callbackFlags = usedManualProxy
                        ? CallbackFlagSendingRequest
                        : (CallbackFlagConnectedToServer | CallbackFlagSendingRequest);
                    WinHttpSetStatusCallback(hRequest, StatusCallbackDelegate, callbackFlags, IntPtr.Zero);
                    ActiveRequests[hRequest] = abort;

                    // WinHTTP times DNS and TCP separately, so the connect budget below is the only
                    // single deadline for the pair. The per-call timeouts stay as a lower bound.
                    WinHttpSetTimeouts(hRequest, connectTimeoutMs, connectTimeoutMs, totalTimeoutMs, totalTimeoutMs);

                    using (connectTimeoutMs < totalTimeoutMs
                        ? new Timer(delegate
                            {
                                if (Volatile.Read(ref abort.Connected) != 0) return;
                                abort.TimedOut = true;
                                CancelQuietly(internalCts);
                            }, null, connectTimeoutMs, Timeout.Infinite)
                        : null)
                    {
                        EnableDecompression(hRequest);

                        string headerBlock = BuildHeaders(contentType, body, headers);
                        if (headerBlock.Length > 0 &&
                            !WinHttpAddRequestHeaders(hRequest, headerBlock, headerBlock.Length, AddReqHeaderModifiers))
                        {
                            return FailWin32(result, stopwatch, abort, ct, totalTimeoutMs);
                        }

                        int bodyLength = body == null ? 0 : body.Length;
                        if (!WinHttpSendRequest(hRequest, IntPtr.Zero, 0, body, bodyLength, bodyLength, IntPtr.Zero))
                        {
                            win32Error = LastError();
                            return FailWin32(result, stopwatch, abort, ct, totalTimeoutMs, win32Error);
                        }
                        Interlocked.Exchange(ref abort.Connected, 1);

                        if (!WinHttpReceiveResponse(hRequest, IntPtr.Zero))
                        {
                            win32Error = LastError();
                            return FailWin32(result, stopwatch, abort, ct, totalTimeoutMs, win32Error);
                        }

                        int status = QueryStatusCode(hRequest);
                        if (status <= 0)
                            return Fail(result, stopwatch, abort, ct, totalTimeoutMs, ErrorCode.Network);

                        result.StatusCode = status;
                        result.ContentType = QueryContentType(hRequest);

                        ErrorCode readError;
                        result.Body = ReadBody(hRequest, abort, ct, stopwatch, totalTimeoutMs, out readError);
                        if (readError != ErrorCode.None)
                            return Fail(result, stopwatch, abort, ct, totalTimeoutMs, readError);

                        if (status == 429)
                            result.Error = ErrorCode.RateLimited;
                        else if (status >= 400)
                            result.Error = ErrorCode.Network;
                        else
                            result.Error = ErrorCode.None;

                        result.NetMs = stopwatch.Elapsed.TotalMilliseconds;
                        return result;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            finally
            {
                // Close first so no callback can start on a live handle we are about to forget.
                guard.Close();
                if (hRequest != IntPtr.Zero)
                {
                    // Handle values are recycled: drop this entry only while it is still ours.
                    ((ICollection<KeyValuePair<IntPtr, AbortState>>)ActiveRequests)
                        .Remove(new KeyValuePair<IntPtr, AbortState>(hRequest, abort));
                }
                if (hConnect != IntPtr.Zero)
                    WinHttpCloseHandle(hConnect);
            }
        }

        private static HttpResponseData Fail(HttpResponseData result, Stopwatch stopwatch, AbortState abort,
            CancellationToken ct, int totalTimeoutMs, ErrorCode error)
        {
            result.Error = MapFailure(abort, ct, stopwatch, totalTimeoutMs, error);
            result.Body = new byte[0];
            result.NetMs = stopwatch.Elapsed.TotalMilliseconds;
            return result;
        }

        private static HttpResponseData FailWin32(HttpResponseData result, Stopwatch stopwatch, AbortState abort,
            CancellationToken ct, int totalTimeoutMs, int code = -1)
        {
            result.Error = MapTransportError(abort, ct, stopwatch, totalTimeoutMs, code >= 0 ? code : LastError());
            result.Body = new byte[0];
            result.NetMs = stopwatch.Elapsed.TotalMilliseconds;
            return result;
        }

        private static ErrorCode MapFailure(AbortState abort, CancellationToken ct, Stopwatch stopwatch,
            int totalTimeoutMs, ErrorCode observed)
        {
            if (abort.UserCanceled)
                throw new OperationCanceledException(ct);
            if (abort.TimedOut)
                return ErrorCode.Timeout;
            if (observed == ErrorCode.Timeout)
                return ErrorCode.Timeout;
            if (stopwatch.ElapsedMilliseconds >= totalTimeoutMs)
                return ErrorCode.Timeout;
            return observed == ErrorCode.None ? ErrorCode.Network : observed;
        }

        /// <summary>Maps a raw WinHTTP error; cancellation and internal timeouts win over the error code.</summary>
        private static ErrorCode MapTransportError(AbortState abort, CancellationToken ct, Stopwatch stopwatch,
            int totalTimeoutMs, int lastError)
        {
            if (abort.UserCanceled)
                throw new OperationCanceledException(ct);
            if (abort.TimedOut || lastError == ErrorWinHttpTimeout)
                return ErrorCode.Timeout;
            if (stopwatch.ElapsedMilliseconds >= totalTimeoutMs)
                return ErrorCode.Timeout;
            return ErrorCode.Network;
        }

        private static byte[] ReadBody(IntPtr hRequest, AbortState abort, CancellationToken ct,
            Stopwatch stopwatch, int totalTimeoutMs, out ErrorCode error)
        {
            error = ErrorCode.None;
            using (var buffer = new MemoryStream())
            {
                byte[] chunk = new byte[16384];
                while (true)
                {
                    int read;
                    if (!WinHttpReadData(hRequest, chunk, chunk.Length, out read))
                    {
                        error = MapTransportError(abort, ct, stopwatch, totalTimeoutMs, LastError());
                        return new byte[0];
                    }
                    if (read <= 0) break;
                    buffer.Write(chunk, 0, read);
                }
                return buffer.ToArray();
            }
        }

        private static void EnableDecompression(IntPtr hRequest)
        {
            int flags = DecompressionGzipAndDeflate;
            // Optional: an older proxy stack may reject it, in which case bytes stay compressed.
            WinHttpSetOption(hRequest, OptionDecompression, ref flags, sizeof(int));
        }

        private static bool TryReadManualSystemProxy(out string proxy, out string bypass)
        {
            proxy = null;
            bypass = null;
            bool hasPacOrAuto = false;

            WinHttpCurrentUserIeProxyConfig config = new WinHttpCurrentUserIeProxyConfig();
            if (WinHttpGetIEProxyConfigForCurrentUser(ref config))
            {
                try
                {
                    hasPacOrAuto = config.AutoDetect || config.AutoConfigUrl != IntPtr.Zero;
                    if (config.Proxy != IntPtr.Zero)
                    {
                        string normalized = NormalizeProxyString(Marshal.PtrToStringUni(config.Proxy));
                        if (!string.IsNullOrEmpty(normalized))
                        {
                            proxy = normalized;
                            string rawBypass = config.ProxyBypass != IntPtr.Zero ? Marshal.PtrToStringUni(config.ProxyBypass) : "";
                            bypass = EnsureLoopbackBypass(rawBypass);
                            return true;
                        }
                    }
                }
                finally
                {
                    if (config.AutoConfigUrl != IntPtr.Zero) GlobalFree(config.AutoConfigUrl);
                    if (config.Proxy != IntPtr.Zero) GlobalFree(config.Proxy);
                    if (config.ProxyBypass != IntPtr.Zero) GlobalFree(config.ProxyBypass);
                }
            }

            if (hasPacOrAuto) return false;

            string envProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY");
            if (string.IsNullOrWhiteSpace(envProxy)) envProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
            string normalizedEnv = NormalizeProxyString(envProxy);
            if (!string.IsNullOrEmpty(normalizedEnv))
            {
                proxy = normalizedEnv;
                string noProxy = Environment.GetEnvironmentVariable("NO_PROXY") ?? "";
                bypass = EnsureLoopbackBypass(noProxy.Replace(',', ';'));
                return true;
            }

            return false;
        }

        /// <summary>
        /// Normalizes WinINET / env proxy strings into a WinHTTP-compatible named-proxy value,
        /// stripping unsupported socks= entries and URL scheme prefixes.
        /// </summary>
        public static string NormalizeProxyString(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("socks", StringComparison.OrdinalIgnoreCase) && trimmed.IndexOf(';') < 0)
                return "";

            string[] parts = trimmed.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            var kept = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (part.Length == 0) continue;

                int eq = part.IndexOf('=');
                if (eq > 0)
                {
                    string scheme = part.Substring(0, eq).Trim().ToLowerInvariant();
                    string host = StripProxyScheme(part.Substring(eq + 1));
                    if (host.Length == 0) continue;
                    if (scheme == "http" || scheme == "https")
                        kept.Add(scheme + "=" + host);
                }
                else
                {
                    string host = StripProxyScheme(part);
                    if (host.Length > 0) kept.Add(host);
                }
            }
            return string.Join(";", kept.ToArray());
        }

        private static string StripProxyScheme(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            string s = value.Trim();
            if (s.StartsWith("socks", StringComparison.OrdinalIgnoreCase)) return "";
            if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(7);
            else if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(8);
            int slash = s.IndexOf('/');
            if (slash > 0) s = s.Substring(0, slash);
            return s.Trim();
        }

        private static string EnsureLoopbackBypass(string rawBypass)
        {
            string b = (rawBypass ?? "").Trim();
            if (b.Length == 0) return "localhost;127.0.0.1;<local>";
            if (b.IndexOf("127.", StringComparison.OrdinalIgnoreCase) < 0) b += ";127.0.0.1";
            if (b.IndexOf("localhost", StringComparison.OrdinalIgnoreCase) < 0) b += ";localhost";
            if (b.IndexOf("<local>", StringComparison.OrdinalIgnoreCase) < 0) b += ";<local>";
            return b;
        }

        private static string BuildHeaders(string contentType, byte[] body, IDictionary<string, string> headers)
        {
            var sb = new StringBuilder();
            sb.Append("Accept-Encoding: gzip, deflate\r\n");

            bool hasContentType = false;
            if (headers != null)
            {
                foreach (KeyValuePair<string, string> header in headers)
                {
                    if (string.IsNullOrEmpty(header.Key) || string.IsNullOrEmpty(header.Value)) continue;
                    if (string.Equals(header.Key, "Accept-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(header.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                        hasContentType = true;
                    sb.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
                }
            }

            if (!hasContentType && !string.IsNullOrEmpty(contentType) && body != null)
                sb.Append("Content-Type: ").Append(contentType).Append("\r\n");

            return sb.ToString();
        }

        private static int QueryStatusCode(IntPtr hRequest)
        {
            int value = 0;
            int length = sizeof(int);
            bool ok = WinHttpQueryHeadersInt(hRequest, QueryInfoStatusCode | QueryFlagNumber, null,
                ref value, ref length, IntPtr.Zero);
            return ok ? value : 0;
        }

        private static string QueryContentType(IntPtr hRequest)
        {
            byte[] buffer = new byte[2048];
            int length = buffer.Length;
            if (!WinHttpQueryHeadersBytes(hRequest, QueryInfoContentType, null, buffer, ref length, IntPtr.Zero))
                return "";
            if (length <= 0) return "";
            int usable = Math.Min(length, buffer.Length);
            string text = Encoding.Unicode.GetString(buffer, 0, usable);
            int nul = text.IndexOf('\0');
            if (nul >= 0) text = text.Substring(0, nul);
            return text.Trim();
        }

        private static int LastError()
        {
            return Marshal.GetLastWin32Error();
        }

        private static void CancelQuietly(CancellationTokenSource cts)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException) { }
        }

        private static bool TryParseHttpUri(string url, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrEmpty(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return false;
            return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        }

        private static string PathOf(Uri uri)
        {
            string path = uri.PathAndQuery;
            if (string.IsNullOrEmpty(path)) return "/";
            if (path[0] != '/') return "/" + path;
            return path;
        }

        /// <summary>Domestic endpoints reachable directly without a proxy.</summary>
        public static bool IsDirectFirstHost(Uri uri)
        {
            if (uri == null || string.IsNullOrEmpty(uri.Host)) return false;
            string host = uri.Host;
            return host.Equals("youdao.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".youdao.com", StringComparison.OrdinalIgnoreCase);
        }

        private void ResetProxySession()
        {
            lock (_sessionLock)
            {
                _proxyCheckedTick = 0;
                if (_disposed || _session == IntPtr.Zero) return;
                _retiredSessions.Add(_session);
                _session = IntPtr.Zero;
                _sessionProxyKey = null;
            }
        }

        private IntPtr EnsureSession(Uri uri, bool forceDirect, out bool usedManualProxy)
        {
            usedManualProxy = false;
            if (forceDirect || (uri != null && uri.IsLoopback))
            {
                lock (_sessionLock)
                {
                    if (_disposed) throw new ObjectDisposedException("WinHttpTransport");
                    if (_directSession != IntPtr.Zero) return _directSession;
                    _directSession = WinHttpOpen(BrowserUserAgent, AccessTypeNoProxy, null, null, 0);
                    if (_directSession == IntPtr.Zero)
                        throw new InvalidOperationException("WinHttpOpen failed: " + LastError());
                    return _directSession;
                }
            }

            string proxy;
            string bypass;
            bool hasManual;
            bool needRefresh;
            long nowTicks = DateTime.UtcNow.Ticks;
            lock (_sessionLock)
            {
                if (_disposed) throw new ObjectDisposedException("WinHttpTransport");
                needRefresh = _proxyCheckedTick == 0 || (nowTicks - _proxyCheckedTick) >= ProxyCacheTtlTicks;
                hasManual = _cachedHasManualProxy;
                proxy = _cachedProxy;
                bypass = _cachedBypass;
                if (!needRefresh && _session != IntPtr.Zero)
                {
                    usedManualProxy = hasManual;
                    return _session;
                }
            }

            if (needRefresh)
            {
                hasManual = TryReadManualSystemProxy(out proxy, out bypass);
            }
            string key = hasManual ? ("named:" + proxy + "|" + bypass) : "auto";

            lock (_sessionLock)
            {
                if (_disposed) throw new ObjectDisposedException("WinHttpTransport");
                if (needRefresh)
                {
                    _cachedHasManualProxy = hasManual;
                    _cachedProxy = proxy;
                    _cachedBypass = bypass;
                    _proxyCheckedTick = nowTicks;
                }
                if (_session != IntPtr.Zero && string.Equals(_sessionProxyKey, key, StringComparison.Ordinal))
                {
                    usedManualProxy = hasManual;
                    return _session;
                }

                IntPtr next = IntPtr.Zero;
                if (hasManual)
                {
                    next = WinHttpOpen(BrowserUserAgent, AccessTypeNamedProxy, proxy, bypass, 0);
                    if (next != IntPtr.Zero) usedManualProxy = true;
                }
                if (next == IntPtr.Zero)
                    next = WinHttpOpen(BrowserUserAgent, AccessTypeAutomaticProxy, null, null, 0);
                if (next == IntPtr.Zero)
                    next = WinHttpOpen(BrowserUserAgent, AccessTypeDefaultProxy, null, null, 0);
                if (next == IntPtr.Zero)
                    throw new InvalidOperationException("WinHttpOpen failed: " + LastError());

                if (_session != IntPtr.Zero) _retiredSessions.Add(_session);
                _session = next;
                _sessionProxyKey = key;
                return _session;
            }
        }

        public void Dispose()
        {
            lock (_sessionLock)
            {
                if (_disposed) return;
                _disposed = true;
                if (_session != IntPtr.Zero)
                {
                    WinHttpCloseHandle(_session);
                    _session = IntPtr.Zero;
                }
                if (_directSession != IntPtr.Zero)
                {
                    WinHttpCloseHandle(_directSession);
                    _directSession = IntPtr.Zero;
                }
                for (int i = 0; i < _retiredSessions.Count; i++)
                    WinHttpCloseHandle(_retiredSessions[i]);
                _retiredSessions.Clear();
            }
        }

        private sealed class AbortState
        {
            public volatile bool UserCanceled;
            public volatile bool TimedOut;
            public int Connected;
        }

        /// <summary>Closes a request handle at most once, even when a timer and a caller race.</summary>
        private sealed class RequestHandle
        {
            private readonly object _sync = new object();
            private IntPtr _handle;
            private bool _closed;

            public void Set(IntPtr handle)
            {
                bool closeNow;
                lock (_sync)
                {
                    if (_closed) closeNow = true;
                    else { _handle = handle; closeNow = false; }
                }
                if (closeNow && handle != IntPtr.Zero)
                    WinHttpCloseHandle(handle);
            }

            public void Close()
            {
                IntPtr handle;
                lock (_sync)
                {
                    if (_closed) return;
                    _closed = true;
                    handle = _handle;
                    _handle = IntPtr.Zero;
                }
                if (handle != IntPtr.Zero)
                    WinHttpCloseHandle(handle);
            }
        }

        [DllImport("winhttp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr WinHttpOpen(string userAgent, int accessType, string proxyName,
            string proxyBypass, int flags);

        [DllImport("winhttp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr WinHttpConnect(IntPtr session, string serverName, int serverPort, int reserved);

        [DllImport("winhttp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr WinHttpOpenRequest(IntPtr connect, string verb, string objectName,
            string version, string referrer, IntPtr acceptTypes, int flags);

        private delegate void WinHttpStatusCallback(IntPtr hInternet, IntPtr dwContext, uint dwInternetStatus,
            IntPtr statusInformation, uint statusInformationLength);

        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern IntPtr WinHttpSetStatusCallback(IntPtr handle, WinHttpStatusCallback callback,
            uint notificationFlags, IntPtr reserved);

        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpSetTimeouts(IntPtr handle, int resolveTimeout, int connectTimeout,
            int sendTimeout, int receiveTimeout);

        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpSetOption(IntPtr handle, int option, ref int buffer, int bufferLength);

        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpGetIEProxyConfigForCurrentUser(
            ref WinHttpCurrentUserIeProxyConfig proxyConfig);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        [StructLayout(LayoutKind.Sequential)]
        private struct WinHttpCurrentUserIeProxyConfig
        {
            [MarshalAs(UnmanagedType.Bool)]
            public bool AutoDetect;
            public IntPtr AutoConfigUrl;
            public IntPtr Proxy;
            public IntPtr ProxyBypass;
        }

        [DllImport("winhttp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool WinHttpAddRequestHeaders(IntPtr request, string headers, int headersLength,
            int modifiers);

        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpSendRequest(IntPtr request, IntPtr headers, int headersLength,
            byte[] optional, int optionalLength, int totalLength, IntPtr context);

        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpReceiveResponse(IntPtr request, IntPtr reserved);

        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpReadData(IntPtr request, byte[] buffer, int bytesToRead, out int bytesRead);

        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpCloseHandle(IntPtr handle);

        [DllImport("winhttp.dll", SetLastError = true, EntryPoint = "WinHttpQueryHeaders",
            CharSet = CharSet.Unicode)]
        private static extern bool WinHttpQueryHeadersInt(IntPtr request, int infoLevel, string name,
            ref int buffer, ref int bufferLength, IntPtr index);

        [DllImport("winhttp.dll", SetLastError = true, EntryPoint = "WinHttpQueryHeaders",
            CharSet = CharSet.Unicode)]
        private static extern bool WinHttpQueryHeadersBytes(IntPtr request, int infoLevel, string name,
            byte[] buffer, ref int bufferLength, IntPtr index);
    }
}