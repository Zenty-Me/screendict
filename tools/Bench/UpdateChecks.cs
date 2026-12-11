using System;
using System.Net;
using System.Text;
using System.Threading;
using ScreenDict.Core;
using ScreenDict.Net;

namespace ScreenDict.Bench
{
    /// <summary>
    /// Offline checks for UpdatePolicy and GitHubReleaseClient (loopback only, no external traffic).
    /// </summary>
    internal static class UpdateChecks
    {
        internal static void Run(BenchResult result)
        {
            Versions(result);
            UrlsAndPaths(result);
            ParseAndValidate(result);
            ClientLoopback(result);
        }

        private static void Versions(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/update_policy/version", delegate
            {
                Version v1, v2, v3, v4;
                if (!UpdatePolicy.TryParseVersion("v1.2.2", out v1)) return "v1.2.2 failed";
                if (!UpdatePolicy.TryParseVersion("1.2.2.0", out v2)) return "1.2.2.0 failed";
                if (!UpdatePolicy.TryParseVersion("v1.2.3+abc", out v3)) return "v1.2.3+abc failed";
                if (!UpdatePolicy.TryParseVersion("1.10.0", out v4)) return "1.10.0 failed";

                if (UpdatePolicy.IsNewer(v1, v2)) return "1.2.2.0 reported newer than 1.2.2";
                if (!UpdatePolicy.IsNewer(v1, v3)) return "1.2.3 not newer than 1.2.2";
                if (UpdatePolicy.IsNewer(v3, v1)) return "1.2.2 reported newer than 1.2.3";
                if (!UpdatePolicy.IsNewer(v1, v4)) return "1.10.0 not newer than 1.2.2";
                if (UpdatePolicy.FormatVersion(v2) != "1.2.2") return "format=" + UpdatePolicy.FormatVersion(v2);

                Version bad;
                foreach (string raw in new[] { null, "", "  ", "v1.2.3-beta.1", "1", "1.2.3.4.5", "v1.x.0" })
                {
                    if (UpdatePolicy.TryParseVersion(raw, out bad))
                        return "accepted invalid version: " + (raw ?? "(null)");
                }

                Version asmVer = UpdatePolicy.ReadAssemblyVersion(typeof(UpdateChecks).Assembly);
                if (asmVer == null || (asmVer.Major == 0 && asmVer.Minor == 0 && asmVer.Build == 0))
                    return "embedded assembly version missing: " + (asmVer == null ? "(null)" : asmVer.ToString());
                return null;
            });
        }

        private static void UrlsAndPaths(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/update_policy/urls_and_paths", delegate
            {
                if (!UpdatePolicy.IsAllowedDownloadUrl("https://github.com/Zenty-Me/screendict/releases/download/v1.2.2/ScreenDict.exe"))
                    return "rejected github.com download URL";
                if (!UpdatePolicy.IsAllowedDownloadUrl("https://objects.githubusercontent.com/github-production-release-asset/foo"))
                    return "rejected objects.githubusercontent.com";
                if (!UpdatePolicy.IsAllowedDownloadUrl("https://release-assets.githubusercontent.com/bar"))
                    return "rejected release-assets.githubusercontent.com";

                foreach (string badUrl in new[]
                {
                    null, "", "http://github.com/a/b", "https://evilgithub.com/a/b",
                    "https://github.com.evil.com/a/b", "https://githubusercontent.com/a/b",
                    "file:///C:/Windows/cmd.exe"
                })
                {
                    if (UpdatePolicy.IsAllowedDownloadUrl(badUrl))
                        return "accepted disallowed download URL: " + (badUrl ?? "(null)");
                }

                if (!UpdatePolicy.IsAllowedReleasePageUrl("https://github.com/Zenty-Me/screendict/releases/tag/v1.2.2"))
                    return "rejected github.com release page";
                if (UpdatePolicy.IsAllowedReleasePageUrl("http://github.com/Zenty-Me/screendict/releases"))
                    return "accepted http release page";
                if (UpdatePolicy.IsAllowedReleasePageUrl("https://evil.example/releases"))
                    return "accepted third-party release page";

                if (!UpdatePolicy.IsValidApplyTarget(@"D:\Edge ie chorme\ScreenDict.update.exe", @"D:\Edge ie chorme\ScreenDict.exe"))
                    return "rejected valid apply target with spaces";
                if (!UpdatePolicy.IsValidApplyTarget(@"d:\app\screendict.UPDATE.EXE", @"D:\app\ScreenDict.exe"))
                    return "apply target check was case-sensitive";
                if (UpdatePolicy.IsValidApplyTarget(@"D:\app\other.update.exe", @"D:\app\ScreenDict.exe"))
                    return "accepted mismatched staged name";
                if (UpdatePolicy.IsValidApplyTarget(@"D:\app\ScreenDict.dll.update.exe", @"D:\app\ScreenDict.dll"))
                    return "accepted non-exe apply target";
                if (UpdatePolicy.IsValidApplyTarget(@"ScreenDict.update.exe", @"ScreenDict.exe"))
                    return "accepted relative apply target";
                return null;
            });
        }

        private static void ParseAndValidate(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/update_policy/parse_and_validate", delegate
            {
                byte[] fakeExe = BuildFakeMz(4096);
                string sha = UpdatePolicy.ComputeSha256Hex(fakeExe);

                string jsonDigest = "{"
                    + "\"tag_name\":\"v1.2.3\","
                    + "\"draft\":false,\"prerelease\":false,"
                    + "\"html_url\":\"https://github.com/Zenty-Me/screendict/releases/tag/v1.2.3\","
                    + "\"assets\":[{\"name\":\"ScreenDict.exe\",\"size\":" + fakeExe.Length
                    + ",\"digest\":\"sha256:" + sha
                    + "\",\"browser_download_url\":\"https://github.com/Zenty-Me/screendict/releases/download/v1.2.3/ScreenDict.exe\"}]"
                    + "}";

                ReleaseInfo rel;
                string err;
                if (!UpdatePolicy.TryParseLatestRelease(jsonDigest, out rel, out err))
                    return "parse failed: " + err;
                if (!rel.CanAutoUpdate || !string.Equals(rel.ExpectedSha256, sha, StringComparison.OrdinalIgnoreCase))
                    return "digest sha256 not extracted";

                // Fallback: SHA-256 in release body when asset digest is absent.
                string jsonBodySha = "{"
                    + "\"tag_name\":\"v1.2.4\","
                    + "\"body\":\"SHA-256: `" + sha.ToUpperInvariant() + "`\","
                    + "\"assets\":[{\"name\":\"ScreenDict.exe\",\"size\":" + fakeExe.Length
                    + ",\"browser_download_url\":\"https://github.com/Zenty-Me/screendict/releases/download/v1.2.4/ScreenDict.exe\"}]"
                    + "}";
                if (!UpdatePolicy.TryParseLatestRelease(jsonBodySha, out rel, out err) || !rel.CanAutoUpdate)
                    return "body sha256 fallback failed: " + err;

                // Missing SHA-256 parses release metadata but blocks auto-update.
                string jsonNoSha = "{"
                    + "\"tag_name\":\"v1.2.5\","
                    + "\"body\":\"release notes only\","
                    + "\"assets\":[{\"name\":\"ScreenDict.exe\",\"size\":" + fakeExe.Length
                    + ",\"browser_download_url\":\"https://github.com/Zenty-Me/screendict/releases/download/v1.2.5/ScreenDict.exe\"}]"
                    + "}";
                if (!UpdatePolicy.TryParseLatestRelease(jsonNoSha, out rel, out err) || rel.CanAutoUpdate)
                    return "missing sha256 must disable CanAutoUpdate";

                // Draft / prerelease rejected.
                if (UpdatePolicy.TryParseLatestRelease("{\"tag_name\":\"v1.2.6\",\"prerelease\":true}", out rel, out err))
                    return "accepted prerelease";
                if (UpdatePolicy.TryParseLatestRelease("{\"tag_name\":\"v1.2.6\",\"draft\":true}", out rel, out err))
                    return "accepted draft";

                // Binary validation checks.
                if (!UpdatePolicy.ValidateDownloadedBinary(fakeExe, fakeExe.Length, sha, out err))
                    return "valid binary failed: " + err;
                if (UpdatePolicy.ValidateDownloadedBinary(fakeExe, fakeExe.Length + 1, sha, out err))
                    return "size mismatch passed";
                if (UpdatePolicy.ValidateDownloadedBinary(Encoding.UTF8.GetBytes("not an exe"), 10,
                    UpdatePolicy.ComputeSha256Hex(Encoding.UTF8.GetBytes("not an exe")), out err))
                    return "non-MZ binary passed";
                if (UpdatePolicy.ValidateDownloadedBinary(fakeExe, fakeExe.Length, new string('0', 64), out err))
                    return "sha256 mismatch passed";
                return null;
            });
        }

        private static void ClientLoopback(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/update_policy/client_loopback", delegate
            {
                byte[] goodExe = BuildFakeMz(8192);
                string goodSha = UpdatePolicy.ComputeSha256Hex(goodExe);
                byte[] badExe = BuildFakeMz(8192);
                badExe[100] ^= 0xFF;

                using (var server = new FixtureServer())
                using (var transport = new WinHttpTransport())
                {
                    int mode = 0; // 0=ok+302, 1=403 ratelimit, 2=tampered binary
                    server.Handler = delegate(HttpListenerContext ctx)
                    {
                        string path = ctx.Request.Url.AbsolutePath;
                        if (path == "/latest")
                        {
                            if (mode == 1)
                            {
                                FixtureServer.Respond(ctx, 403, "application/json",
                                    Encoding.UTF8.GetBytes("{\"message\":\"API rate limit exceeded\"}"));
                                return;
                            }
                            string assetUrl = server.BaseUrl + (mode == 2 ? "/tampered" : "/download");
                            string body = "{"
                                + "\"tag_name\":\"v9.9.9\","
                                + "\"html_url\":\"https://github.com/Zenty-Me/screendict/releases/tag/v9.9.9\","
                                + "\"assets\":[{\"name\":\"ScreenDict.exe\",\"size\":" + goodExe.Length
                                + ",\"digest\":\"sha256:" + goodSha
                                + "\",\"browser_download_url\":\"" + assetUrl + "\"}]"
                                + "}";
                            FixtureServer.Respond(ctx, 200, "application/json", Encoding.UTF8.GetBytes(body));
                            return;
                        }
                        if (path == "/download")
                        {
                            ctx.Response.StatusCode = 302;
                            ctx.Response.Headers["Location"] = server.BaseUrl + "/blob";
                            ctx.Response.OutputStream.Close();
                            return;
                        }
                        if (path == "/blob")
                        {
                            FixtureServer.Respond(ctx, 200, "application/octet-stream", goodExe);
                            return;
                        }
                        if (path == "/tampered")
                        {
                            FixtureServer.Respond(ctx, 200, "application/octet-stream", badExe);
                            return;
                        }
                        if (path == "/web-latest")
                        {
                            FixtureServer.Respond(ctx, 200, "application/json",
                                Encoding.UTF8.GetBytes("{\"id\":1,\"tag_name\":\"v9.9.9\"}"));
                            return;
                        }
                        if (path == "/expanded/v9.9.9")
                        {
                            string html = "<ul><li class=\"Box-row\">"
                                + "<a href=\"" + server.BaseUrl + "/releases/download/v9.9.9/ScreenDict.exe\">ScreenDict.exe</a>"
                                + "<span>sha256:" + goodSha + "</span></li></ul>";
                            FixtureServer.Respond(ctx, 200, "text/html", Encoding.UTF8.GetBytes(html));
                            return;
                        }
                        if (path == "/releases/download/v9.9.9/ScreenDict.exe")
                        {
                            FixtureServer.Respond(ctx, 200, "application/octet-stream", goodExe);
                            return;
                        }
                        FixtureServer.Respond(ctx, 404, "text/plain", new byte[0]);
                    };

                    var client = new GitHubReleaseClient(transport, server.BaseUrl + "/latest", true);

                    // 1. Normal check + 302 redirected download + SHA-256 verification.
                    UpdateCheckResult check = client.FetchLatestAsync(CancellationToken.None).GetAwaiter().GetResult();
                    if (!check.Ok || check.Release == null || !check.Release.CanAutoUpdate)
                        return "check failed: " + check.ErrorMessage;
                    UpdateDownloadResult dl = client.DownloadAssetAsync(check.Release, CancellationToken.None).GetAwaiter().GetResult();
                    if (!dl.Ok || dl.Bytes == null || dl.Bytes.Length != goodExe.Length)
                        return "302 download failed: " + dl.ErrorMessage;

                    // 2. 403 rate limit mapped cleanly.
                    mode = 1;
                    UpdateCheckResult limited = client.FetchLatestAsync(CancellationToken.None).GetAwaiter().GetResult();
                    if (limited.Ok || !limited.RateLimited)
                        return "403 rate limit not detected";

                    // 3. Tampered binary rejected by SHA-256 check.
                    mode = 2;
                    UpdateCheckResult check2 = client.FetchLatestAsync(CancellationToken.None).GetAwaiter().GetResult();
                    if (!check2.Ok) return "check2 failed: " + check2.ErrorMessage;
                    UpdateDownloadResult tampered = client.DownloadAssetAsync(check2.Release, CancellationToken.None).GetAwaiter().GetResult();
                    if (tampered.Ok) return "tampered binary was accepted";

                    // 4. 403 rate limit falls back to github.com web endpoints and downloads cleanly.
                    mode = 1;
                    var fallbackClient = new GitHubReleaseClient(
                        transport,
                        server.BaseUrl + "/latest",
                        true,
                        server.BaseUrl + "/web-latest",
                        tag => server.BaseUrl + "/expanded/" + Uri.EscapeDataString(tag));
                    UpdateCheckResult fbCheck = fallbackClient.FetchLatestAsync(CancellationToken.None).GetAwaiter().GetResult();
                    if (!fbCheck.Ok || fbCheck.Release == null || !fbCheck.Release.CanAutoUpdate || fbCheck.Release.TagName != "v9.9.9")
                        return "web fallback check failed: " + fbCheck.ErrorMessage;
                    UpdateDownloadResult fbDl = fallbackClient.DownloadAssetAsync(fbCheck.Release, CancellationToken.None).GetAwaiter().GetResult();
                    if (!fbDl.Ok || fbDl.Bytes == null || fbDl.Bytes.Length != goodExe.Length)
                        return "web fallback download failed: " + fbDl.ErrorMessage;
                }
                return null;
            });
        }

        private static byte[] BuildFakeMz(int length)
        {
            byte[] data = new byte[length];
            data[0] = (byte)'M';
            data[1] = (byte)'Z';
            for (int i = 2; i < length; i++) data[i] = (byte)((i * 31) & 0xFF);
            return data;
        }
    }
}
