using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;

namespace ScreenDict.Net
{
    public sealed class UpdateCheckResult
    {
        public bool Ok { get; set; }
        public ReleaseInfo Release { get; set; }
        public string ErrorMessage { get; set; } = "";
        public bool RateLimited { get; set; }
    }

    public sealed class UpdateDownloadResult
    {
        public bool Ok { get; set; }
        public byte[] Bytes { get; set; }
        public string ErrorMessage { get; set; } = "";
    }

    /// <summary>
    /// GitHub Releases client over WinHttpTransport. Fetches the latest release metadata and
    /// downloads the ScreenDict.exe asset with mandatory SHA-256 verification.
    /// </summary>
    public sealed class GitHubReleaseClient
    {
        private const int CheckConnectTimeoutMs = 5000;
        private const int CheckTotalTimeoutMs = 12000;
        private const int DownloadConnectTimeoutMs = 8000;
        private const int DownloadTotalTimeoutMs = 90000;

        private readonly IHttpTransport _transport;
        private readonly string _latestUrl;
        private readonly string _webLatestUrl;
        private readonly Func<string, string> _expandedAssetsUrlFactory;
        private readonly bool _allowLoopbackForTest;

        public GitHubReleaseClient(IHttpTransport transport, string latestUrl = null,
            bool allowLoopbackForTest = false, string webLatestUrl = null,
            Func<string, string> expandedAssetsUrlFactory = null)
        {
            if (transport == null) throw new ArgumentNullException("transport");
            _transport = transport;
            bool useDefaults = string.IsNullOrWhiteSpace(latestUrl);
            _latestUrl = useDefaults ? UpdatePolicy.LatestReleaseApiUrl : latestUrl;
            _webLatestUrl = !string.IsNullOrWhiteSpace(webLatestUrl)
                ? webLatestUrl
                : (useDefaults ? UpdatePolicy.ReleasesPageUrl : null);
            _expandedAssetsUrlFactory = expandedAssetsUrlFactory
                ?? (useDefaults ? (Func<string, string>)UpdatePolicy.GetExpandedAssetsUrl : null);
            _allowLoopbackForTest = allowLoopbackForTest;
        }

        public async Task<UpdateCheckResult> FetchLatestAsync(CancellationToken ct)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Accept", "application/vnd.github+json" },
                { "X-GitHub-Api-Version", "2022-11-28" }
            };

            HttpResponseData response = await _transport.SendAsync(
                "GET", _latestUrl, null, null, headers,
                CheckConnectTimeoutMs, CheckTotalTimeoutMs, ct).ConfigureAwait(false);

            if (IsRateLimited(response))
            {
                if (!string.IsNullOrEmpty(_webLatestUrl) && _expandedAssetsUrlFactory != null)
                {
                    UpdateCheckResult webResult = await FetchLatestFromWebAsync(ct).ConfigureAwait(false);
                    if (webResult.Ok) return webResult;
                }

                return new UpdateCheckResult
                {
                    Ok = false,
                    RateLimited = true,
                    ErrorMessage = "GitHub 接口请求受限，请稍后再试或前往发布页手动下载。"
                };
            }

            if (response.Error == ErrorCode.Timeout)
            {
                return new UpdateCheckResult
                {
                    Ok = false,
                    ErrorMessage = "检查更新超时，请确认可以访问 GitHub 后重试。"
                };
            }

            if (response.StatusCode == 404)
            {
                return new UpdateCheckResult
                {
                    Ok = false,
                    ErrorMessage = "未找到已发布的版本信息。"
                };
            }

            if (response.Error != ErrorCode.None || response.StatusCode < 200 || response.StatusCode >= 300)
            {
                return new UpdateCheckResult
                {
                    Ok = false,
                    ErrorMessage = "连接 GitHub 失败，请检查网络或代理设置后重试。"
                };
            }

            string json = response.Body == null || response.Body.Length == 0
                ? ""
                : Encoding.UTF8.GetString(response.Body);

            ReleaseInfo release;
            string parseError;
            if (!UpdatePolicy.TryParseLatestRelease(json, out release, out parseError, _allowLoopbackForTest))
            {
                return new UpdateCheckResult
                {
                    Ok = false,
                    ErrorMessage = string.IsNullOrEmpty(parseError) ? "无法解析最新版本信息。" : parseError
                };
            }

            return new UpdateCheckResult
            {
                Ok = true,
                Release = release
            };
        }

        public async Task<UpdateDownloadResult> DownloadAssetAsync(ReleaseInfo release, CancellationToken ct)
        {
            if (release == null || !release.CanAutoUpdate ||
                !UpdatePolicy.IsAllowedDownloadUrl(release.DownloadUrl, _allowLoopbackForTest))
            {
                return new UpdateDownloadResult
                {
                    Ok = false,
                    ErrorMessage = "该版本缺少安全下载链接或校验信息，请前往发布页手动下载。"
                };
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Accept", "application/octet-stream" }
            };

            HttpResponseData response = await _transport.SendAsync(
                "GET", release.DownloadUrl, null, null, headers,
                DownloadConnectTimeoutMs, DownloadTotalTimeoutMs, ct).ConfigureAwait(false);

            if (IsRateLimited(response))
            {
                return new UpdateDownloadResult
                {
                    Ok = false,
                    ErrorMessage = "GitHub 下载受限，请稍后再试或前往发布页手动下载。"
                };
            }

            if (response.Error == ErrorCode.Timeout)
            {
                return new UpdateDownloadResult
                {
                    Ok = false,
                    ErrorMessage = "下载更新超时，请检查网络后重试。"
                };
            }

            if (response.Error != ErrorCode.None || response.StatusCode < 200 || response.StatusCode >= 300)
            {
                return new UpdateDownloadResult
                {
                    Ok = false,
                    ErrorMessage = "下载更新文件失败，请检查网络或前往发布页手动下载。"
                };
            }

            string validationError;
            if (!UpdatePolicy.ValidateDownloadedBinary(
                response.Body, release.AssetSize, release.ExpectedSha256, out validationError))
            {
                return new UpdateDownloadResult
                {
                    Ok = false,
                    ErrorMessage = validationError
                };
            }

            return new UpdateDownloadResult
            {
                Ok = true,
                Bytes = response.Body
            };
        }

        private async Task<UpdateCheckResult> FetchLatestFromWebAsync(CancellationToken ct)
        {
            var jsonHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Accept", "application/json" }
            };

            HttpResponseData tagResponse = await _transport.SendAsync(
                "GET", _webLatestUrl, null, null, jsonHeaders,
                CheckConnectTimeoutMs, CheckTotalTimeoutMs, ct).ConfigureAwait(false);

            if (tagResponse.Error != ErrorCode.None ||
                tagResponse.StatusCode < 200 || tagResponse.StatusCode >= 300)
            {
                return new UpdateCheckResult { Ok = false };
            }

            string tagJson = tagResponse.Body == null || tagResponse.Body.Length == 0
                ? ""
                : Encoding.UTF8.GetString(tagResponse.Body);

            string tagName;
            string tagError;
            if (!UpdatePolicy.TryParseWebLatestTag(tagJson, out tagName, out tagError))
                return new UpdateCheckResult { Ok = false, ErrorMessage = tagError };

            string assetsUrl = _expandedAssetsUrlFactory(tagName);
            if (string.IsNullOrWhiteSpace(assetsUrl))
                return new UpdateCheckResult { Ok = false };

            var htmlHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Accept", "text/html" }
            };

            HttpResponseData assetsResponse = await _transport.SendAsync(
                "GET", assetsUrl, null, null, htmlHeaders,
                CheckConnectTimeoutMs, CheckTotalTimeoutMs, ct).ConfigureAwait(false);

            if (assetsResponse.Error != ErrorCode.None ||
                assetsResponse.StatusCode < 200 || assetsResponse.StatusCode >= 300)
            {
                return new UpdateCheckResult { Ok = false };
            }

            string assetsHtml = assetsResponse.Body == null || assetsResponse.Body.Length == 0
                ? ""
                : Encoding.UTF8.GetString(assetsResponse.Body);

            ReleaseInfo release;
            string parseError;
            if (!UpdatePolicy.TryParseWebExpandedAssets(tagName, assetsHtml, out release, out parseError, _allowLoopbackForTest))
                return new UpdateCheckResult { Ok = false, ErrorMessage = parseError };

            return new UpdateCheckResult
            {
                Ok = true,
                Release = release
            };
        }

        private static bool IsRateLimited(HttpResponseData response)
        {
            if (response == null) return false;
            if (response.Error == ErrorCode.RateLimited || response.StatusCode == 429) return true;
            if (response.StatusCode != 403) return false;
            if (response.Body == null || response.Body.Length == 0) return true;
            string body = Encoding.UTF8.GetString(response.Body);
            return body.IndexOf("rate limit", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
