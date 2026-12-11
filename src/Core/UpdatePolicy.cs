using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace ScreenDict.Core
{
    public sealed class ReleaseInfo
    {
        public string TagName { get; set; } = "";
        public Version Version { get; set; }
        public string ReleaseUrl { get; set; } = "";
        public string AssetName { get; set; } = "";
        public string DownloadUrl { get; set; } = "";
        public long AssetSize { get; set; }
        public string ExpectedSha256 { get; set; } = "";

        public bool CanAutoUpdate
        {
            get { return !string.IsNullOrEmpty(DownloadUrl) && !string.IsNullOrEmpty(ExpectedSha256); }
        }
    }

    /// <summary>
    /// Pure update policy: semantic version parsing, GitHub Release JSON parsing, URL allowlists,
    /// SHA-256 verification and staged self-update path invariants. Kept UI- and network-free so
    /// every rule can be exercised offline.
    /// </summary>
    public static class UpdatePolicy
    {
        public const string DefaultOwner = "Zenty-Me";
        public const string DefaultRepo = "screendict";
        public const string ExpectedAssetName = "ScreenDict.exe";
        public const long MaxDownloadBytes = 25L * 1024 * 1024;

        public static string LatestReleaseApiUrl
        {
            get { return "https://api.github.com/repos/" + DefaultOwner + "/" + DefaultRepo + "/releases/latest"; }
        }

        public static string ReleasesPageUrl
        {
            get { return "https://github.com/" + DefaultOwner + "/" + DefaultRepo + "/releases/latest"; }
        }

        public static string GetReleaseTagPageUrl(string tagName)
        {
            string tag = (tagName ?? "").Trim();
            return "https://github.com/" + DefaultOwner + "/" + DefaultRepo +
                   "/releases/tag/" + Uri.EscapeDataString(tag);
        }

        public static string GetExpandedAssetsUrl(string tagName)
        {
            string tag = (tagName ?? "").Trim();
            return "https://github.com/" + DefaultOwner + "/" + DefaultRepo +
                   "/releases/expanded_assets/" + Uri.EscapeDataString(tag);
        }

        private static readonly Regex WebAssetHrefPattern = new Regex(
            @"(?i)href\s*=\s*""([^""]*/releases/download/[^""]*/ScreenDict\.exe)""",
            RegexOptions.Compiled);

        private static readonly Regex WebAssetSha256Pattern = new Regex(
            @"(?i)\bsha256:([0-9a-f]{64})\b",
            RegexOptions.Compiled);

        private static readonly Regex Sha256LabeledPattern = new Regex(
            @"(?i)sha-?256[^\r\n0-9a-f]{0,24}([0-9a-f]{64})\b",
            RegexOptions.Compiled);

        private static readonly Regex Sha256AssetLinePattern = new Regex(
            @"(?i)\b([0-9a-f]{64})\b[ \t]+\*?ScreenDict\.exe\b",
            RegexOptions.Compiled);

        private static readonly Regex Hex64Pattern = new Regex(
            @"^[0-9a-fA-F]{64}$",
            RegexOptions.Compiled);

        public static Version ReadAssemblyVersion(Assembly assembly)
        {
            if (assembly != null)
            {
                try
                {
                    object[] attrs = assembly.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false);
                    if (attrs != null && attrs.Length > 0)
                    {
                        var info = attrs[0] as AssemblyInformationalVersionAttribute;
                        Version parsed;
                        if (info != null && TryParseVersion(info.InformationalVersion, out parsed))
                            return parsed;
                    }
                }
                catch (Exception) { }

                try
                {
                    Version asmVer = assembly.GetName().Version;
                    if (asmVer != null) return NormalizeVersion(asmVer);
                }
                catch (Exception) { }
            }
            return new Version(0, 0, 0, 0);
        }

        public static bool TryParseVersion(string raw, out Version version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string text = raw.Trim();
            if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                text = text.Substring(1);

            // Drop optional "+build" metadata; reject prerelease suffixes like "-beta.1".
            int plus = text.IndexOf('+');
            if (plus >= 0) text = text.Substring(0, plus);
            if (text.IndexOf('-') >= 0) return false;

            string[] parts = text.Split('.');
            if (parts.Length < 2 || parts.Length > 4) return false;

            int[] nums = new int[4];
            for (int i = 0; i < parts.Length; i++)
            {
                int value;
                if (parts[i].Length == 0 ||
                    !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out value))
                    return false;
                nums[i] = value;
            }

            version = new Version(nums[0], nums[1], nums[2], nums[3]);
            return true;
        }

        public static bool IsNewer(Version current, Version candidate)
        {
            if (current == null || candidate == null) return false;
            return NormalizeVersion(candidate) > NormalizeVersion(current);
        }

        public static string FormatVersion(Version version)
        {
            Version norm = NormalizeVersion(version ?? new Version(0, 0, 0, 0));
            if (norm.Revision > 0)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}.{3}",
                    norm.Major, norm.Minor, norm.Build, norm.Revision);
            }
            return string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}",
                norm.Major, norm.Minor, norm.Build);
        }

        private static Version NormalizeVersion(Version v)
        {
            return new Version(
                Math.Max(0, v.Major),
                Math.Max(0, v.Minor),
                Math.Max(0, v.Build),
                Math.Max(0, v.Revision));
        }

        public static bool IsAllowedDownloadUrl(string url, bool allowLoopbackForTest = false)
        {
            Uri uri;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out uri))
                return false;

            if (allowLoopbackForTest && uri.IsLoopback &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                return true;

            if (uri.Scheme != Uri.UriSchemeHttps) return false;

            string host = uri.Host ?? "";
            if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return true;
            if (host.Length > ".githubusercontent.com".Length &&
                host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        public static bool IsAllowedReleasePageUrl(string url)
        {
            Uri uri;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out uri))
                return false;
            return uri.Scheme == Uri.UriSchemeHttps &&
                   string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase);
        }

        public static bool TryExtractSha256(string digestField, string releaseBody, out string sha256)
        {
            sha256 = "";

            if (!string.IsNullOrWhiteSpace(digestField))
            {
                string trimmed = digestField.Trim();
                if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    trimmed = trimmed.Substring("sha256:".Length).Trim();
                if (Hex64Pattern.IsMatch(trimmed))
                {
                    sha256 = trimmed.ToLowerInvariant();
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(releaseBody))
            {
                Match assetMatch = Sha256AssetLinePattern.Match(releaseBody);
                if (assetMatch.Success)
                {
                    sha256 = assetMatch.Groups[1].Value.ToLowerInvariant();
                    return true;
                }

                Match labelMatch = Sha256LabeledPattern.Match(releaseBody);
                if (labelMatch.Success)
                {
                    sha256 = labelMatch.Groups[1].Value.ToLowerInvariant();
                    return true;
                }
            }

            return false;
        }

        public static bool TryParseLatestRelease(string json, out ReleaseInfo release, out string error,
            bool allowLoopbackForTest = false)
        {
            release = null;
            error = "";
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "发布信息为空。";
                return false;
            }

            Dictionary<string, object> root;
            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
                root = serializer.DeserializeObject(json) as Dictionary<string, object>;
            }
            catch (Exception)
            {
                error = "无法解析 GitHub 发布信息。";
                return false;
            }

            if (root == null)
            {
                error = "发布信息格式无效。";
                return false;
            }

            if (ReadBool(root, "draft") || ReadBool(root, "prerelease"))
            {
                error = "最新版本为草稿或预发布版本，已跳过。";
                return false;
            }

            string tag = ReadString(root, "tag_name");
            Version parsedVersion;
            if (!TryParseVersion(tag, out parsedVersion))
            {
                error = "发布版本号格式无效：" + (tag ?? "");
                return false;
            }

            string htmlUrl = ReadString(root, "html_url");
            if (!IsAllowedReleasePageUrl(htmlUrl)) htmlUrl = ReleasesPageUrl;

            string body = ReadString(root, "body");
            var info = new ReleaseInfo
            {
                TagName = tag.Trim(),
                Version = parsedVersion,
                ReleaseUrl = htmlUrl
            };

            object assetsObj;
            if (root.TryGetValue("assets", out assetsObj))
            {
                var assets = assetsObj as object[];
                if (assets != null)
                {
                    for (int i = 0; i < assets.Length; i++)
                    {
                        var asset = assets[i] as Dictionary<string, object>;
                        if (asset == null) continue;
                        string name = ReadString(asset, "name");
                        if (!string.Equals(name, ExpectedAssetName, StringComparison.OrdinalIgnoreCase)) continue;

                        string downloadUrl = ReadString(asset, "browser_download_url");
                        if (!IsAllowedDownloadUrl(downloadUrl, allowLoopbackForTest)) continue;

                        long size = ReadLong(asset, "size");
                        if (size < 0 || size > MaxDownloadBytes) continue;

                        string digest = ReadString(asset, "digest");
                        string sha256;
                        TryExtractSha256(digest, body, out sha256);

                        info.AssetName = name;
                        info.DownloadUrl = downloadUrl;
                        info.AssetSize = size;
                        info.ExpectedSha256 = sha256;
                        break;
                    }
                }
            }

            release = info;
            return true;
        }

        public static bool TryParseWebLatestTag(string json, out string tagName, out string error)
        {
            tagName = "";
            error = "";
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "发布信息为空。";
                return false;
            }

            Dictionary<string, object> root;
            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024 };
                root = serializer.DeserializeObject(json) as Dictionary<string, object>;
            }
            catch (Exception)
            {
                error = "无法解析 GitHub 发布页信息。";
                return false;
            }

            if (root == null)
            {
                error = "发布页信息格式无效。";
                return false;
            }

            string rawTag = ReadString(root, "tag_name");
            Version parsedVersion;
            if (!TryParseVersion(rawTag, out parsedVersion))
            {
                error = "发布版本号格式无效：" + (rawTag ?? "");
                return false;
            }

            tagName = rawTag.Trim();
            return true;
        }

        public static bool TryParseWebExpandedAssets(string tagName, string expandedHtml,
            out ReleaseInfo release, out string error, bool allowLoopbackForTest = false)
        {
            release = null;
            error = "";

            Version parsedVersion;
            if (!TryParseVersion(tagName, out parsedVersion))
            {
                error = "发布版本号格式无效：" + (tagName ?? "");
                return false;
            }

            string tag = tagName.Trim();
            var info = new ReleaseInfo
            {
                TagName = tag,
                Version = parsedVersion,
                ReleaseUrl = GetReleaseTagPageUrl(tag)
            };

            if (!string.IsNullOrWhiteSpace(expandedHtml))
            {
                Match hrefMatch = WebAssetHrefPattern.Match(expandedHtml);
                if (hrefMatch.Success)
                {
                    string rawHref = hrefMatch.Groups[1].Value.Trim();
                    string downloadUrl = rawHref.StartsWith("/", StringComparison.Ordinal)
                        ? "https://github.com" + rawHref
                        : rawHref;

                    if (IsAllowedDownloadUrl(downloadUrl, allowLoopbackForTest))
                    {
                        info.AssetName = ExpectedAssetName;
                        info.DownloadUrl = downloadUrl;

                        // Scope SHA-256 search to the same <li> row so sibling assets cannot match.
                        int rowEnd = expandedHtml.IndexOf("</li>", hrefMatch.Index, StringComparison.OrdinalIgnoreCase);
                        string rowSlice = rowEnd > hrefMatch.Index
                            ? expandedHtml.Substring(hrefMatch.Index, rowEnd - hrefMatch.Index)
                            : expandedHtml.Substring(hrefMatch.Index);

                        Match shaMatch = WebAssetSha256Pattern.Match(rowSlice);
                        if (shaMatch.Success)
                            info.ExpectedSha256 = shaMatch.Groups[1].Value.ToLowerInvariant();
                    }
                }
            }

            release = info;
            return true;
        }

        public static bool ValidateDownloadedBinary(byte[] bytes, long expectedSize, string expectedSha256,
            out string error)
        {
            error = "";
            if (bytes == null || bytes.Length == 0)
            {
                error = "下载的更新文件为空。";
                return false;
            }

            if (bytes.Length > MaxDownloadBytes)
            {
                error = "下载的更新文件体积超出安全上限。";
                return false;
            }

            if (expectedSize > 0 && bytes.Length != expectedSize)
            {
                error = "下载的文件大小与发布记录不一致。";
                return false;
            }

            if (bytes.Length < 2 || bytes[0] != (byte)'M' || bytes[1] != (byte)'Z')
            {
                error = "下载的内容不是有效的 Windows 可执行文件。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(expectedSha256) || !Hex64Pattern.IsMatch(expectedSha256.Trim()))
            {
                error = "缺少有效的 SHA-256 校验值，已中止自动更新。";
                return false;
            }

            string actual = ComputeSha256Hex(bytes);
            if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                error = "更新文件 SHA-256 校验未通过，已放弃安装。";
                return false;
            }

            return true;
        }

        public static string ComputeSha256Hex(byte[] bytes)
        {
            if (bytes == null) return "";
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        public static string GetStagedPath(string targetExePath)
        {
            string path = targetExePath ?? "";
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return path.Substring(0, path.Length - 4) + ".update.exe";
            return path + ".update.exe";
        }

        public static string GetBackupPath(string targetExePath)
        {
            return (targetExePath ?? "") + ".bak";
        }

        /// <summary>
        /// Ensures --apply-update can only overwrite targetExePath from its own adjacent ".update.exe"
        /// file, preventing misuse as a generic file overwrite primitive.
        /// </summary>
        public static bool IsValidApplyTarget(string currentExePath, string targetExePath)
        {
            if (string.IsNullOrWhiteSpace(currentExePath) || string.IsNullOrWhiteSpace(targetExePath))
                return false;

            string currentFull;
            string targetFull;
            try
            {
                if (!Path.IsPathRooted(currentExePath) || !Path.IsPathRooted(targetExePath))
                    return false;
                currentFull = Path.GetFullPath(currentExePath);
                targetFull = Path.GetFullPath(targetExePath);
            }
            catch (Exception)
            {
                return false;
            }

            if (!targetFull.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return false;

            string expectedStaged = GetStagedPath(targetFull);
            return string.Equals(currentFull, expectedStaged, StringComparison.OrdinalIgnoreCase);
        }

        private static string ReadString(Dictionary<string, object> node, string key)
        {
            object value;
            if (node.TryGetValue(key, out value) && value is string)
                return (string)value;
            return "";
        }

        private static bool ReadBool(Dictionary<string, object> node, string key)
        {
            object value;
            return node.TryGetValue(key, out value) && value is bool && (bool)value;
        }

        private static long ReadLong(Dictionary<string, object> node, string key)
        {
            object value;
            if (!node.TryGetValue(key, out value) || value == null) return 0;
            if (value is int) return (int)value;
            if (value is long) return (long)value;
            if (value is decimal) return (long)(decimal)value;
            if (value is double) return (long)(double)value;
            return 0;
        }
    }
}
