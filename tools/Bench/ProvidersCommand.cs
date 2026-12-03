using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ScreenDict.Core;
using ScreenDict.Net;

namespace ScreenDict.Bench
{
    /// <summary>providers: local fault fixtures plus optional live endpoint integration.</summary>
    public static class ProvidersCommand
    {
        private const string Base = "https://dict.youdao.com";
        private const string Pangram = "The quick brown fox jumps over the lazy dog.";

        private static readonly string[] AllEndpoints = { "jsonapi", "suggest", "dictvoice", "webtranslate" };

        public static int Run(string[] argv)
        {
            var args = Args.Parse(argv, 1, new[] { "network", "endpoints", "out" }, new string[0]);
            if (args.Error.Length > 0) return Program.Fail("providers", args.Error);

            var network = args.GetNetwork();
            if (args.Error.Length > 0) return Program.Fail("providers", args.Error);

            var endpoints = args.GetList("endpoints", AllEndpoints);
            foreach (var endpoint in endpoints)
            {
                if (Array.IndexOf(AllEndpoints, endpoint) < 0)
                    return Program.Fail("providers", "unknown endpoint: " + endpoint);
            }

            var outDir = Program.OutDir(args);
            var result = new BenchResult("providers");
            result.AddData(new Dictionary<string, object>
            {
                { "network", network },
                { "endpoints", string.Join(",", endpoints) },
                { "host", MachineInfo.Collect() }
            });

            FixtureSuite.Run(result, "providers/local");
            LiveChecks(result, network, endpoints);

            return Program.Finish(result, outDir, "providers");
        }

        private static void LiveChecks(BenchResult result, string network, string[] endpoints)
        {
            if (network == "off")
            {
                foreach (var endpoint in endpoints) result.Skip("providers/live/" + endpoint, "network=off");
                return;
            }

            var online = network == "on";
            string probeDetail;
            if (!online)
            {
                var probe = Probe(Base);
                online = probe.Item1;
                probeDetail = probe.Item2;
            }
            else
            {
                probeDetail = "network=on (probe skipped)";
            }

            if (!online)
            {
                foreach (var endpoint in endpoints)
                    result.Skip("providers/live/" + endpoint, "offline: " + probeDetail);
                return;
            }

            result.Pass("providers/live/connectivity", probeDetail);

            using (var temp = new TempWorkspace())
            {
                var dir = temp.Create("providers-live");
                var transport = new WinHttpTransport();
                if (Array.IndexOf(endpoints, "jsonapi") >= 0) LiveJsonApi(result, transport);
                if (Array.IndexOf(endpoints, "suggest") >= 0) LiveSuggest(result, transport);
                if (Array.IndexOf(endpoints, "dictvoice") >= 0) LiveDictVoice(result, transport, dir);
                if (Array.IndexOf(endpoints, "webtranslate") >= 0) LiveWebTranslate(result, transport);
            }
        }

        /// <summary>Light reachability probe; any HTTP answer counts as online.</summary>
        public static Tuple<bool, string> Probe(string baseUrl)
        {
            var transport = new WinHttpTransport();
            try
            {
                var watch = Stopwatch.StartNew();
                var response = FixtureSuite.Sync(transport.SendAsync("GET", baseUrl + "/jsonapi?q=hello", null, null,
                    new Dictionary<string, string> { { "Accept", "application/json" } }, 1500, 3000, System.Threading.CancellationToken.None));
                watch.Stop();
                // Any HTTP status (403/404/429/5xx) still proves the network path is up; only a
                // transport failure (Network/Timeout) means offline.
                var online = response.StatusCode > 0 || response.Error == ErrorCode.None;
                var detail = online
                    ? "reachable, HTTP " + response.StatusCode + ", " + watch.ElapsedMilliseconds + "ms" +
                      (response.Error == ErrorCode.None ? "" : " (" + response.Error + ")")
                    : "probe error " + response.Error + " after " + watch.ElapsedMilliseconds + "ms";
                return Tuple.Create(online, detail);
            }
            catch (Exception ex)
            {
                return Tuple.Create(false, "probe exception: " + ex.GetType().Name + " " + ex.Message);
            }
            finally
            {
                transport.Dispose();
            }
        }

        private static void LiveJsonApi(BenchResult result, WinHttpTransport transport)
        {
            const string id = "providers/live/jsonapi";
            var watch = Stopwatch.StartNew();
            try
            {
                var provider = new YoudaoWordProvider(transport, Base);
                var r = FixtureSuite.Sync(provider.LookupAsync("ubiquitous", System.Threading.CancellationToken.None));
                watch.Stop();
                if (r.Error != ErrorCode.None || r.Source != "jsonapi")
                {
                    result.Fail(id, "error=" + r.Error + " source=" + (r.Source ?? "") +
                        " (expected None/jsonapi; a suggest downgrade is not a jsonapi pass)");
                    return;
                }
                if (!string.Equals(r.Value.Word, "ubiquitous", StringComparison.OrdinalIgnoreCase))
                {
                    result.Fail(id, "headword mismatch: " + r.Value.Word);
                    return;
                }
                if (r.Value.Definitions.Length == 0)
                {
                    result.Fail(id, "no definitions");
                    return;
                }
                var joined = string.Join(" ", r.Value.Definitions);
                if (!FixtureSuite.HasChinese(joined))
                {
                    result.Fail(id, "definitions have no Chinese: " + joined);
                    return;
                }
                result.Pass(id, "word=" + r.Value.Word + " defs=" + r.Value.Definitions.Length + " source=" + r.Source,
                    watch.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex)
            {
                watch.Stop();
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void LiveSuggest(BenchResult result, WinHttpTransport transport)
        {
            const string id = "providers/live/suggest";
            var watch = Stopwatch.StartNew();
            try
            {
                var response = FixtureSuite.Sync(transport.SendAsync("GET",
                    Base + "/suggest?num=5&ver=3.0&doctype=json&q=hello", null, null,
                    new Dictionary<string, string> { { "Accept", "application/json" } }, 2000, 4000,
                    System.Threading.CancellationToken.None));
                watch.Stop();
                if (response.Error != ErrorCode.None)
                {
                    result.Fail(id, "error " + response.Error);
                    return;
                }
                var root = YoudaoJson.Dict(YoudaoJson.Parse(YoudaoJson.DecodeUtf8(response.Body)));
                var entries = YoudaoJson.Array(YoudaoJson.Get(YoudaoJson.Dict(YoudaoJson.Get(root, "data")), "entries"));
                if (entries == null || entries.Length == 0)
                {
                    result.Fail(id, "no entries");
                    return;
                }
                var first = entries[0] as IDictionary<string, object>;
                var entry = YoudaoJson.TextOf(YoudaoJson.Get(first, "entry"));
                var explain = YoudaoJson.TextOf(YoudaoJson.Get(first, "explain"));
                if (!string.Equals(entry, "hello", StringComparison.OrdinalIgnoreCase))
                {
                    result.Fail(id, "headword mismatch: " + entry);
                    return;
                }
                if (string.IsNullOrEmpty(explain))
                {
                    result.Fail(id, "empty explain");
                    return;
                }
                result.Pass(id, "entry=" + entry + " explain=" + Shorten(explain, 40), watch.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex)
            {
                watch.Stop();
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void LiveDictVoice(BenchResult result, WinHttpTransport transport, string tempDir)
        {
            const string id = "providers/live/dictvoice";
            var watch = Stopwatch.StartNew();
            try
            {
                var provider = new YoudaoAudioProvider(transport, Path.Combine(tempDir, "audio"), Base);
                var r = FixtureSuite.Sync(provider.FetchAsync("hello", true, System.Threading.CancellationToken.None));
                if (r.Error != ErrorCode.None)
                {
                    result.Fail(id, "error " + r.Error);
                    return;
                }
                if (!File.Exists(r.Value))
                {
                    result.Fail(id, "file missing: " + r.Value);
                    return;
                }
                var info = new FileInfo(r.Value);
                if (info.Length < 100)
                {
                    result.Fail(id, "file too small: " + info.Length + "B");
                    return;
                }
                var head = new byte[3];
                using (var stream = File.OpenRead(r.Value))
                {
                    var read = stream.Read(head, 0, 3);
                    if (read < 3)
                    {
                        result.Fail(id, "file shorter than 3 bytes");
                        return;
                    }
                }
                var mp3Header = (head[0] == 0x49 && head[1] == 0x44 && head[2] == 0x33) ||
                                (head[0] == 0xFF && (head[1] & 0xE0) == 0xE0);
                if (!mp3Header)
                {
                    result.Fail(id, "not an MP3 header: " + BitConverter.ToString(head));
                    return;
                }
                int lengthMs;
                var mciError = MciLength(r.Value, out lengthMs);
                watch.Stop();
                if (mciError != 0)
                {
                    result.Fail(id, "MCI could not decode (" + mciError + "), " + info.Length + "B");
                    return;
                }
                if (lengthMs <= 0)
                {
                    result.Fail(id, "MCI length=" + lengthMs);
                    return;
                }
                result.Pass(id, info.Length + "B, decodable length " + lengthMs + "ms", watch.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex)
            {
                watch.Stop();
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void LiveWebTranslate(BenchResult result, WinHttpTransport transport)
        {
            const string id = "providers/live/webtranslate";
            var watch = Stopwatch.StartNew();
            try
            {
                var provider = new YoudaoSentenceProvider(transport, null, null, Base);
                var r = FixtureSuite.Sync(provider.TranslateAsync(Pangram, System.Threading.CancellationToken.None));
                watch.Stop();
                if (r.Error != ErrorCode.None)
                {
                    result.Fail(id, "error " + r.Error);
                    return;
                }
                var value = (r.Value ?? "").Trim();
                if (value.Length == 0)
                {
                    result.Fail(id, "empty translation");
                    return;
                }
                if (!FixtureSuite.HasChinese(value))
                {
                    result.Fail(id, "translation has no Chinese: " + Shorten(value, 60));
                    return;
                }
                if (string.Equals(value, Pangram, StringComparison.OrdinalIgnoreCase))
                {
                    result.Fail(id, "translation echoed the source");
                    return;
                }
                result.Pass(id, Shorten(value, 60), watch.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex)
            {
                watch.Stop();
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
            }
        }

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern int mciSendString(string command, StringBuilder returnValue, int returnLength, IntPtr hwnd);

        /// <summary>0 when the file decodes to a positive length; otherwise the MCI error code.</summary>
        public static int MciLength(string path, out int lengthMs)
        {
            lengthMs = 0;
            var alias = "bench" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var openError = mciSendString("open \"" + path + "\" type mpegvideo alias " + alias, null, 0, IntPtr.Zero);
            if (openError != 0) return openError;

            var buffer = new StringBuilder(64);
            var statusError = mciSendString("status " + alias + " length", buffer, buffer.Capacity, IntPtr.Zero);
            mciSendString("close " + alias, null, 0, IntPtr.Zero);
            if (statusError != 0) return statusError;

            int.TryParse(buffer.ToString().Trim(), out lengthMs);
            return 0;
        }

        public static string Shorten(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            text = text.Replace("\r", " ").Replace("\n", " ");
            return text.Length <= max ? text : text.Substring(0, max) + "...";
        }
    }
}