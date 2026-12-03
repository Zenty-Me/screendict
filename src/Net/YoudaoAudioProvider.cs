using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;

namespace ScreenDict.Net
{
    /// <summary>dict.youdao.com/dictvoice with an on-disk mp3 cache.</summary>
    public sealed class YoudaoAudioProvider : IAudioProvider
    {
        private const int MinCachedBytes = 100;

        private readonly IHttpTransport _transport;
        private readonly string _cacheDir;
        private readonly string _baseUrl;
        private readonly int _connectTimeoutMs;
        private readonly int _totalTimeoutMs;

        public YoudaoAudioProvider(IHttpTransport transport,
            string cacheDir = null,
            string baseUrl = "https://dict.youdao.com",
            int connectTimeoutMs = 2000,
            int totalTimeoutMs = 4000)
        {
            if (transport == null) throw new ArgumentNullException("transport");
            _transport = transport;
            _cacheDir = string.IsNullOrEmpty(cacheDir)
                ? Path.Combine(Path.GetTempPath(), "screendict")
                : cacheDir;
            _baseUrl = string.IsNullOrEmpty(baseUrl) ? "https://dict.youdao.com" : baseUrl.TrimEnd('/');
            _connectTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : WinHttpTransport.DefaultConnectTimeoutMs;
            _totalTimeoutMs = totalTimeoutMs > 0 ? totalTimeoutMs : WinHttpTransport.DefaultTotalTimeoutMs;
        }

        public async Task<LookupResult<string>> FetchAsync(string word, bool us, CancellationToken ct)
        {
            var result = new LookupResult<string>();
            string spoken = (word ?? "").Trim();
            string normalized = spoken.ToLowerInvariant();
            if (normalized.Length == 0)
            {
                result.Error = ErrorCode.NotFound;
                return result;
            }

            string path = Path.Combine(_cacheDir, CacheFileName(normalized, us));
            if (TryReadCache(path, result)) return result;

            HttpResponseData response = await _transport.SendAsync("GET",
                _baseUrl + "/dictvoice?audio=" + Uri.EscapeDataString(spoken) + "&type=" + (us ? 2 : 1),
                null, null, BuildHeaders(), _connectTimeoutMs, _totalTimeoutMs, ct).ConfigureAwait(false);

            result.NetMs = response.NetMs;

            if (response.Error != ErrorCode.None)
            {
                result.Error = response.Error;
                return result;
            }

            if (!IsMp3Audio(response))
            {
                result.Error = ErrorCode.AudioUnavailable;
                return result;
            }

            if (!TryWriteCache(path, response.Body))
            {
                result.Error = ErrorCode.AudioUnavailable;
                return result;
            }

            result.Error = ErrorCode.None;
            result.Source = "dictvoice";
            result.Value = AbsolutePath(path);
            return result;
        }

        private static string CacheFileName(string normalizedWord, bool us)
        {
            string hash = HashUtil.Sha256Hex(normalizedWord + "|" + (us ? "us" : "uk"));
            return hash.Substring(0, 16) + ".mp3";
        }

        private static string AbsolutePath(string path)
        {
            try { return Path.GetFullPath(path); }
            catch (Exception) { return path; }
        }

        private static bool TryReadCache(string path, LookupResult<string> result)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= MinCachedBytes) return false;

                result.Error = ErrorCode.None;
                result.Source = "dictvoice";
                result.Value = AbsolutePath(path);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool IsMp3Audio(HttpResponseData response)
        {
            byte[] body = response.Body;
            if (body == null || body.Length == 0) return false;

            string contentType = response.ContentType ?? "";
            if (contentType.IndexOf("text/html", StringComparison.OrdinalIgnoreCase) >= 0) return false;

            if (body.Length >= 3 && body[0] == 0x49 && body[1] == 0x44 && body[2] == 0x33) // "ID3"
                return true;

            return body.Length >= 2 && body[0] == 0xFF && (body[1] & 0xE0) == 0xE0;
        }

        /// <summary>Writes through a flushed temp file so the returned path is never half-written.</summary>
        private static bool TryWriteCache(string path, byte[] body)
        {
            string temp = null;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir)) dir = ".";
                Directory.CreateDirectory(dir);

                temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(body, 0, body.Length);
                    stream.Flush(true);
                }

                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
                temp = null;
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                if (temp != null)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        private static Dictionary<string, string> BuildHeaders()
        {
            return new Dictionary<string, string>
            {
                { "User-Agent", WinHttpTransport.BrowserUserAgent },
                { "Referer", "https://dict.youdao.com/" },
                { "Accept", "*/*" }
            };
        }
    }
}