using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;
using ScreenDict.Net;

namespace ScreenDict.Bench
{
    /// <summary>Local, controllable provider fixtures. Never sends fault traffic to a real service.</summary>
    public static class FixtureSuite
    {
        private const string AesKeyText = "0123456789abcdef0123456789abcdef";
        private const string AesIvText = "fedcba9876543210fedcba9876543210";
        private const string BadKeyText = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        public static void Run(BenchResult result, string prefix)
        {
            using (var server = new FixtureServer())
            using (var temp = new TempWorkspace())
            {
                var dir = temp.Create("fixtures");
                var transport = new WinHttpTransport();
                Case(result, prefix + "/jsonapi_object", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        FixtureServer.RespondJson(ctx, FixturePayloads.WordJsonObjects);
                    };
                    var provider = new YoudaoWordProvider(transport, server.BaseUrl);
                    var r = Sync(provider.LookupAsync("apple", CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error " + r.Error;
                    if (!string.Equals(r.Value.Word, "apple", StringComparison.OrdinalIgnoreCase))
                        return "word=" + r.Value.Word;
                    if (r.Value.Definitions.Length == 0) return "no definitions";
                    if (Array.IndexOf(r.Value.Definitions, "苹果") < 0)
                        return "definitions=" + string.Join("|", r.Value.Definitions);
                    if (r.Source != "jsonapi") return "source=" + r.Source;
                    return null;
                });

                Case(result, prefix + "/jsonapi_strings", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        FixtureServer.RespondJson(ctx, FixturePayloads.WordJsonStrings);
                    };
                    var provider = new YoudaoWordProvider(transport, server.BaseUrl);
                    var r = Sync(provider.LookupAsync("apple", CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error " + r.Error;
                    if (!string.Equals(r.Value.Word, "apple", StringComparison.OrdinalIgnoreCase))
                        return "word=" + r.Value.Word;
                    if (Array.IndexOf(r.Value.Definitions, "n. 苹果") < 0)
                        return "definitions=" + string.Join("|", r.Value.Definitions);
                    if (r.Value.Forms.Length == 0 || r.Value.Forms[0].Meaning != "apples")
                        return "forms missing";
                    return null;
                });

                Case(result, prefix + "/jsonapi_mixed", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        FixtureServer.RespondJson(ctx, FixturePayloads.WordJsonMixed);
                    };
                    var provider = new YoudaoWordProvider(transport, server.BaseUrl);
                    var r = Sync(provider.LookupAsync("apple", CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error " + r.Error;
                    if (Array.IndexOf(r.Value.Definitions, "n. 苹果") < 0 ||
                        Array.IndexOf(r.Value.Definitions, "苹果树") < 0)
                        return "definitions=" + string.Join("|", r.Value.Definitions);
                    return null;
                });

                Case(result, prefix + "/suggest_same_headword", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath == "/suggest")
                            FixtureServer.RespondJson(ctx, FixturePayloads.SuggestSame);
                        else
                            FixtureServer.RespondJson(ctx, FixturePayloads.EmptyJsonApi);
                    };
                    var provider = new YoudaoWordProvider(transport, server.BaseUrl);
                    var r = Sync(provider.LookupAsync("hello", CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error " + r.Error;
                    if (r.Source != "suggest") return "source=" + r.Source;
                    if (!string.Equals(r.Value.Word, "hello", StringComparison.OrdinalIgnoreCase))
                        return "word=" + r.Value.Word;
                    if (r.Value.Definitions.Length == 0) return "no definitions";
                    return null;
                });

                Case(result, prefix + "/suggest_reject_other_headword", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath == "/suggest")
                            FixtureServer.RespondJson(ctx, FixturePayloads.SuggestOther);
                        else
                            FixtureServer.RespondJson(ctx, FixturePayloads.EmptyJsonApi);
                    };
                    var provider = new YoudaoWordProvider(transport, server.BaseUrl);
                    var r = Sync(provider.LookupAsync("hello", CancellationToken.None));
                    if (r.Error != ErrorCode.NotFound) return "error=" + r.Error;
                    if (r.Value != null) return "value leaked for mismatched headword";
                    if (!string.IsNullOrEmpty(r.Source) && r.Source != "suggest") return "source=" + r.Source;
                    return null;
                });

                Case(result, prefix + "/webtranslate_aes", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath == "/webtranslate/key")
                            FixtureServer.RespondJson(ctx, FixturePayloads.KeyPayload(AesKeyText, AesIvText));
                        else
                        {
                            FixtureServer.ReadBody(ctx);
                            var json = FixturePayloads.TranslationJson("敏捷的棕色狐狸跳过了懒狗。");
                            FixtureServer.Respond(ctx, 200, "text/html",
                                FixturePayloads.EncryptTranslation(json, AesKeyText, AesIvText));
                        }
                    };
                    var provider = new YoudaoSentenceProvider(transport, null, null, server.BaseUrl);
                    var r = Sync(provider.TranslateAsync("The quick brown fox jumps over the lazy dog.", CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error " + r.Error;
                    if (!HasChinese(r.Value)) return "value=" + r.Value;
                    if (r.Source != "webtranslate") return "source=" + r.Source;
                    return null;
                });

                Case(result, prefix + "/webtranslate_paragraphs_lf", delegate
                {
                    string body = null;
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath == "/webtranslate/key")
                        {
                            FixtureServer.RespondJson(ctx, FixturePayloads.KeyPayload(AesKeyText, AesIvText));
                            return;
                        }
                        body = FixtureServer.ReadBody(ctx);
                        var json = FixturePayloads.TranslationSlotsJson(
                            new[] { Pair("First line", "\u7b2c\u4e00\u884c") },
                            new[] { Pair("Second line", "\u7b2c\u4e8c\u884c") });
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(json, AesKeyText, AesIvText));
                    };
                    var provider = new YoudaoSentenceProvider(transport, null, null, server.BaseUrl);
                    var r = Sync(provider.TranslateToChineseParagraphsAsync(
                        "First line\nSecond line", CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error " + r.Error;
                    if (r.Source != "webtranslate") return "source=" + r.Source;
                    if (r.Value == null || r.Value.Length != 2)
                        return "paragraphs=" + (r.Value == null ? "null" : r.Value.Length.ToString());
                    if (r.Value[0].Meaning != "\u7b2c\u4e00\u884c" || r.Value[1].Meaning != "\u7b2c\u4e8c\u884c")
                        return "paragraph values or order wrong";
                    if (body == null) return "no request body captured";
                    if (body.IndexOf("to=zh-CHS", StringComparison.Ordinal) < 0)
                        return "to=zh-CHS missing: " + body;
                    if (body.IndexOf("i=First%20line%0ASecond%20line", StringComparison.Ordinal) < 0)
                        return "LF is not %0A-encoded: " + body;
                    return null;
                });

                Case(result, prefix + "/webtranslate_paragraphs_slots", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath == "/webtranslate/key")
                        {
                            FixtureServer.RespondJson(ctx, FixturePayloads.KeyPayload(AesKeyText, AesIvText));
                            return;
                        }
                        FixtureServer.ReadBody(ctx);
                        // Slot 0 has two segments, slot 1 is empty, slot 2 is a single segment.
                        // Each segment is trimmed by the decoder, so the space sits inside the second one.
                        var json = FixturePayloads.TranslationSlotsJson(
                            new[] { Pair("Hello", "\u4f60\u597d"), Pair(", world", "\uff0c\u4e16\u754c") },
                            new TextPair[0],
                            new[] { Pair("C", "\u4e19") });
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(json, AesKeyText, AesIvText));
                    };
                    var provider = new YoudaoSentenceProvider(transport, null, null, server.BaseUrl);
                    var r = Sync(provider.TranslateToChineseParagraphsAsync("A B\n\nC", CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error " + r.Error;
                    if (r.Value == null || r.Value.Length != 3)
                        return "slots=" + (r.Value == null ? "null" : r.Value.Length.ToString());
                    if (r.Value[0].Text != "Hello, world") return "segment concat src=" + r.Value[0].Text;
                    if (r.Value[0].Meaning != "\u4f60\u597d\uff0c\u4e16\u754c") return "segment concat tgt=" + r.Value[0].Meaning;
                    if (r.Value[1].Text != "" || r.Value[1].Meaning != "")
                        return "the empty outer slot was dropped or filled";
                    if (r.Value[2].Meaning != "\u4e19") return "slot order changed: last=" + r.Value[2].Meaning;
                    return null;
                });

                Case(result, prefix + "/webtranslate_empty_target", delegate
                {
                    // TranslateAsync keeps to= empty; only the paragraph path asks for zh-CHS.
                    string body = null;
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath == "/webtranslate/key")
                        {
                            FixtureServer.RespondJson(ctx, FixturePayloads.KeyPayload(AesKeyText, AesIvText));
                            return;
                        }
                        body = FixtureServer.ReadBody(ctx);
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(
                                FixturePayloads.TranslationJson("\u666e\u901a\u8bd1\u6587\u3002"),
                                AesKeyText, AesIvText));
                    };
                    var provider = new YoudaoSentenceProvider(transport, null, null, server.BaseUrl);
                    var r = Sync(provider.TranslateAsync("hello there", CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error " + r.Error;
                    if (body == null) return "no request body captured";
                    if (body.IndexOf("&from=auto&to=&useTerm=false", StringComparison.Ordinal) < 0)
                        return "TranslateAsync must keep the empty target: " + body;
                    if (body.IndexOf("zh-CHS", StringComparison.Ordinal) >= 0)
                        return "TranslateAsync leaked zh-CHS";
                    return null;
                });

                Case(result, prefix + "/webtranslate_poison_refresh", delegate
                {
                    var posts = 0;
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath == "/webtranslate/key")
                        {
                            FixtureServer.RespondJson(ctx, FixturePayloads.KeyPayload(AesKeyText, AesIvText));
                            return;
                        }
                        FixtureServer.ReadBody(ctx);
                        posts++;
                        var json = FixturePayloads.TranslationJson("第一行译文。");
                        var key = posts == 1 ? BadKeyText : AesKeyText;
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(json, key, AesIvText));
                    };
                    var provider = new YoudaoSentenceProvider(transport, null, null, server.BaseUrl);
                    var r = Sync(provider.TranslateAsync("The quick brown fox jumps over the lazy dog.", CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error " + r.Error + " after " + posts + " posts";
                    if (!HasChinese(r.Value)) return "value=" + r.Value;
                    if (posts != 2) return "posts=" + posts + " (expected exactly one refresh)";
                    return null;
                });

                Case(result, prefix + "/webtranslate_poison_twice", delegate
                {
                    var posts = 0;
                    var keyFetches = 0;
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath == "/webtranslate/key")
                        {
                            keyFetches++;
                            FixtureServer.RespondJson(ctx, FixturePayloads.KeyPayload(AesKeyText, AesIvText));
                            return;
                        }
                        FixtureServer.ReadBody(ctx);
                        posts++;
                        var json = FixturePayloads.TranslationJson("永远不会被正确解密的译文。");
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(json, BadKeyText, AesIvText));
                    };
                    var provider = new YoudaoSentenceProvider(transport, null, null, server.BaseUrl);
                    var r = Sync(provider.TranslateAsync("The quick brown fox jumps over the lazy dog.", CancellationToken.None));
                    if (r.Error != ErrorCode.KeyPoisoned) return "error=" + r.Error;
                    if (posts != 2) return "posts=" + posts + " (expected the single refresh, then KeyPoisoned)";
                    if (keyFetches != 2) return "keyFetches=" + keyFetches;
                    return null;
                });

                Case(result, prefix + "/webtranslate_empty_slots_ok", delegate
                {
                    // code=0 with no segments in every slot is a valid empty translation, not a
                    // bad key: the paragraph path keeps both slots instead of burning a refresh.
                    var posts = 0;
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath == "/webtranslate/key")
                        {
                            FixtureServer.RespondJson(ctx, FixturePayloads.KeyPayload(AesKeyText, AesIvText));
                            return;
                        }
                        FixtureServer.ReadBody(ctx);
                        posts++;
                        var json = FixturePayloads.TranslationSlotsJson(new TextPair[0], new TextPair[0]);
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(json, AesKeyText, AesIvText));
                    };
                    var provider = new YoudaoSentenceProvider(transport, null, null, server.BaseUrl);
                    var paragraphs = Sync(provider.TranslateToChineseParagraphsAsync("A\nB", CancellationToken.None));
                    if (paragraphs.Error != ErrorCode.None) return "paragraph error=" + paragraphs.Error;
                    if (paragraphs.Source != "webtranslate") return "paragraph source=" + paragraphs.Source;
                    if (paragraphs.Value == null || paragraphs.Value.Length != 2)
                        return "paragraphs=" + (paragraphs.Value == null ? "null" : paragraphs.Value.Length.ToString());
                    if (!string.IsNullOrEmpty(paragraphs.Value[0].Meaning) ||
                        !string.IsNullOrEmpty(paragraphs.Value[1].Meaning))
                        return "empty slots gained meaning";
                    if (posts != 1) return "paragraph posts=" + posts;

                    var r = Sync(provider.TranslateAsync("hello there", CancellationToken.None));
                    if (r.Error != ErrorCode.KeyPoisoned) return "error=" + r.Error;
                    if (posts != 3) return "posts=" + posts + " (expected one refresh, then KeyPoisoned)";
                    return null;
                });

                Case(result, prefix + "/webtranslate_zero_slots_ok", delegate
                {
                    // code=0 with a zero-length translateResult is a valid empty batch, not a
                    // poisoned key: the paragraph path keeps it without burning a refresh, the
                    // block coordinator falls back to serial per-block calls, and the plain
                    // single-string path still treats the same payload as a poisoned key.
                    var posts = 0;
                    var plainEmpty = false;
                    var inputs = new List<string>();
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath == "/webtranslate/key")
                        {
                            FixtureServer.RespondJson(ctx, FixturePayloads.KeyPayload(AesKeyText, AesIvText));
                            return;
                        }
                        posts++;
                        var input = FormInput(FixtureServer.ReadBody(ctx));
                        inputs.Add(input);
                        string json;
                        if (plainEmpty || input.IndexOf('\n') >= 0)
                        {
                            json = "{\"code\":0,\"translateResult\":[]}";
                        }
                        else
                        {
                            // Serial fallback call: one slot for this single block.
                            json = FixturePayloads.TranslationSlotsJson(new[] { Pair(input, "\u8bd1:" + input) });
                        }
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(json, AesKeyText, AesIvText));
                    };
                    var provider = new YoudaoSentenceProvider(transport, null, null, server.BaseUrl);

                    var paragraphs = Sync(provider.TranslateToChineseParagraphsAsync("A\nB", CancellationToken.None));
                    if (paragraphs.Error != ErrorCode.None) return "paragraph error=" + paragraphs.Error;
                    if (paragraphs.Source != "webtranslate") return "paragraph source=" + paragraphs.Source;
                    if (paragraphs.Value == null) return "paragraph value=null (expected an empty array)";
                    if (paragraphs.Value.Length != 0) return "paragraph slots=" + paragraphs.Value.Length;
                    if (posts != 1) return "paragraph posts=" + posts + " (expected no key refresh)";

                    // An empty batch cannot align, so the coordinator must serialise per block.
                    var coordinator = new LookupCoordinator(
                        new YoudaoWordProvider(transport, server.BaseUrl), provider, 8);
                    var blocks = Sync(coordinator.TranslateBlocksAsync(
                        new[] { "A one", "B two" }, CancellationToken.None));
                    if (blocks.Error != ErrorCode.None) return "blocks error=" + blocks.Error;
                    if (blocks.Value == null || blocks.Value.Length != 2)
                        return "blocks=" + (blocks.Value == null ? "null" : blocks.Value.Length.ToString());
                    if (blocks.Value[0] != "\u8bd1:A one" || blocks.Value[1] != "\u8bd1:B two")
                        return "blocks value=" + string.Join("|", blocks.Value);
                    if (inputs.Count != 4 || inputs[0] != "A\nB" || inputs[1] != "A one\nB two" ||
                        inputs[2] != "A one" || inputs[3] != "B two")
                        return "posts=" + string.Join("|", inputs.ToArray());

                    // The plain path has no slots to keep: the same payload poisons the key.
                    plainEmpty = true;
                    var plain = Sync(provider.TranslateAsync("hello there", CancellationToken.None));
                    if (plain.Error != ErrorCode.KeyPoisoned)
                        return "plain error=" + plain.Error + " after " + posts + " posts";
                    if (posts != 6) return "plain posts=" + posts + " (expected one refresh, then KeyPoisoned)";
                    return null;
                });

                Case(result, prefix + "/audio_cache_hit", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        FixtureServer.Respond(ctx, 200, "audio/mpeg", FixturePayloads.Mp3Stub());
                    };
                    var cacheDir = Path.Combine(dir, "audio");
                    var provider = new YoudaoAudioProvider(transport, cacheDir, server.BaseUrl);
                    server.ResetHits();
                    var first = Sync(provider.FetchAsync("hello", true, CancellationToken.None));
                    if (first.Error != ErrorCode.None) return "first error " + first.Error;
                    var firstHits = server.Hits;
                    if (firstHits != 1) return "first hits=" + firstHits;
                    if (!File.Exists(first.Value)) return "file missing " + first.Value;
                    var second = Sync(provider.FetchAsync("hello", true, CancellationToken.None));
                    if (second.Error != ErrorCode.None) return "second error " + second.Error;
                    if (server.Hits != firstHits) return "second fetch hit network (" + server.Hits + ")";
                    if (second.NetMs != 0) return "cache hit net=" + second.NetMs;
                    return null;
                });

                Case(result, prefix + "/audio_non_audio", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        FixtureServer.Respond(ctx, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes("<html>not audio</html>"));
                    };
                    var cacheDir = Path.Combine(dir, "audio-html");
                    var provider = new YoudaoAudioProvider(transport, cacheDir, server.BaseUrl);
                    var r = Sync(provider.FetchAsync("hello", true, CancellationToken.None));
                    if (r.Error != ErrorCode.AudioUnavailable) return "error=" + r.Error;
                    return null;
                });

                Case(result, prefix + "/audio_corrupt", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        FixtureServer.Respond(ctx, 200, "audio/mpeg", Encoding.UTF8.GetBytes("ID2-corrupt-not-really-an-mp3"));
                    };
                    var cacheDir = Path.Combine(dir, "audio-bad");
                    var provider = new YoudaoAudioProvider(transport, cacheDir, server.BaseUrl);
                    var r = Sync(provider.FetchAsync("hello", true, CancellationToken.None));
                    if (r.Error != ErrorCode.AudioUnavailable) return "error=" + r.Error;
                    return null;
                });

                Case(result, prefix + "/timeout_total", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        FixtureServer.RespondAfter(ctx, 6000, 200, "application/json", Encoding.UTF8.GetBytes("{}"));
                    };
                    var provider = new YoudaoWordProvider(transport, server.BaseUrl);
                    var watch = Stopwatch.StartNew();
                    var r = Sync(provider.LookupAsync("apple", CancellationToken.None));
                    watch.Stop();
                    if (r.Error != ErrorCode.Timeout && r.Error != ErrorCode.Network)
                        return "error=" + r.Error;
                    if (watch.ElapsedMilliseconds < 3800) return "returned too early: " + watch.ElapsedMilliseconds + "ms";
                    if (watch.ElapsedMilliseconds > 7000) return "returned too late: " + watch.ElapsedMilliseconds + "ms";
                    return null;
                });

                Case(result, prefix + "/http_429", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        FixtureServer.Respond(ctx, 429, "text/plain", Encoding.UTF8.GetBytes("too many requests"));
                    };
                    var provider = new YoudaoWordProvider(transport, server.BaseUrl);
                    var r = Sync(provider.LookupAsync("apple", CancellationToken.None));
                    if (r.Error != ErrorCode.RateLimited) return "error=" + r.Error;
                    return null;
                });

                Case(result, prefix + "/cancel_user_token", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        FixtureServer.RespondAfter(ctx, 5000, 200, "application/json", Encoding.UTF8.GetBytes("{}"));
                    };
                    var provider = new YoudaoWordProvider(transport, server.BaseUrl);
                    using (var cts = new CancellationTokenSource(400))
                    {
                        var watch = Stopwatch.StartNew();
                        try
                        {
                            Sync(provider.LookupAsync("apple", cts.Token));
                            return "completed instead of throwing OperationCanceledException";
                        }
                        catch (OperationCanceledException)
                        {
                            watch.Stop();
                            if (watch.ElapsedMilliseconds > 3000) return "cancel honoured too late: " + watch.ElapsedMilliseconds + "ms";
                            return null;
                        }
                    }
                });

                Case(result, prefix + "/timeout_connect", delegate
                {
                    // Pure loopback black hole: accept the TCP connection, read the request, never answer.
                    // No non-loopback traffic; the transport's own 2s budget must surface Timeout.
                    var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var acceptor = new Thread(delegate()
                    {
                        try
                        {
                            using (var client = listener.AcceptTcpClient())
                            {
                                var stream = client.GetStream();
                                var buffer = new byte[4096];
                                try { stream.ReadTimeout = 1000; stream.Read(buffer, 0, buffer.Length); }
                                catch (Exception) { }
                                Thread.Sleep(3000);
                            }
                        }
                        catch (Exception) { }
                    });
                    acceptor.IsBackground = true;
                    acceptor.Start();

                    var probe = new WinHttpTransport();
                    try
                    {
                        var watch = Stopwatch.StartNew();
                        var response = Sync(probe.SendAsync("GET", "http://127.0.0.1:" + port + "/slow", null, null, null,
                            2000, 2000, CancellationToken.None));
                        watch.Stop();
                        if (response.StatusCode != 0) return "unexpected HTTP " + response.StatusCode;
                        if (response.Error != ErrorCode.Timeout)
                            return "error=" + response.Error + " (expected Timeout; Network is not accepted)";
                        if (watch.ElapsedMilliseconds < 1500)
                            return "timed out too early: " + watch.ElapsedMilliseconds + "ms (expected ~2000ms)";
                        if (watch.ElapsedMilliseconds > 2800)
                            return "timed out too late: " + watch.ElapsedMilliseconds + "ms (expected ~2000ms)";
                        return null;
                    }
                    finally
                    {
                        probe.Dispose();
                        listener.Stop();
                    }
                });

                Case(result, prefix + "/google_gtx_paragraphs", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        string payload = "[[[\"\\u4f60\\u597d\\n\",\"Hello\\n\",null,null,10],[\"\\u4e16\\u754c\",\"World\",null,null,10]],null,\"en\"]";
                        FixtureServer.RespondJson(ctx, payload);
                    };
                    var provider = new GoogleTranslateProvider(transport, server.BaseUrl);
                    var r = Sync(provider.TranslateToChineseParagraphsAsync("Hello\nWorld", CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error=" + r.Error;
                    if (r.Source != "google") return "source=" + r.Source;
                    if (r.Value == null || r.Value.Length != 2) return "len=" + (r.Value == null ? "null" : r.Value.Length.ToString());
                    if (r.Value[0].Text != "Hello" || r.Value[0].Meaning != "\u4f60\u597d") return "p0 wrong";
                    if (r.Value[1].Text != "World" || r.Value[1].Meaning != "\u4e16\u754c") return "p1 wrong";
                    return null;
                });

                Case(result, prefix + "/fallback_google_to_youdao", delegate
                {
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath.StartsWith("/translate_a/", StringComparison.Ordinal))
                        {
                            FixtureServer.Respond(ctx, 429, "text/plain", Encoding.UTF8.GetBytes("rate limited"));
                            return;
                        }
                        if (ctx.Request.Url.AbsolutePath == "/webtranslate/key")
                        {
                            FixtureServer.RespondJson(ctx, FixturePayloads.KeyPayload(AesKeyText, AesIvText));
                            return;
                        }
                        var input = FormInput(FixtureServer.ReadBody(ctx));
                        var json = FixturePayloads.TranslationSlotsJson(new[] { Pair(input, "\u515c\u5e95:" + input) });
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(json, AesKeyText, AesIvText));
                    };
                    var google = new GoogleTranslateProvider(transport, server.BaseUrl);
                    var youdao = new YoudaoSentenceProvider(transport, null, null, server.BaseUrl);
                    var fallback = new FallbackSentenceProvider(google, youdao);
                    var r = Sync(fallback.TranslateAsync("Hello", CancellationToken.None));
                    if (r.Error != ErrorCode.None) return "error=" + r.Error;
                    if (r.Source != "webtranslate") return "source=" + r.Source;
                    if (r.Value != "\u515c\u5e95:Hello") return "value=" + r.Value;
                    return null;
                });

                Case(result, prefix + "/proxy_string_normalize", delegate
                {
                    if (WinHttpTransport.NormalizeProxyString("127.0.0.1:7890") != "127.0.0.1:7890") return "plain";
                    if (WinHttpTransport.NormalizeProxyString("http://127.0.0.1:7890/") != "127.0.0.1:7890") return "url";
                    if (WinHttpTransport.NormalizeProxyString("http=127.0.0.1:7890;https=127.0.0.1:7890;socks=127.0.0.1:7891") != "http=127.0.0.1:7890;https=127.0.0.1:7890") return "mixed";
                    if (WinHttpTransport.NormalizeProxyString("socks5://127.0.0.1:7891") != "") return "socks";
                    return null;
                });

                Case(result, prefix + "/openai_batch_and_auth", delegate
                {
                    string seenAuth = null;
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        seenAuth = ctx.Request.Headers["Authorization"];
                        if (seenAuth == "Bearer bad-key")
                        {
                            FixtureServer.Respond(ctx, 401, "application/json", Encoding.UTF8.GetBytes("{\"error\":\"unauthorized\"}"));
                            return;
                        }
                        string resp = "{\"choices\":[{\"message\":{\"content\":\"```json\\n[\\\"\\u7b2c\\u4e00\\u6761\\\", \\\"\\u7b2c\\u4e8c\\u6761\\\"]\\n```\"}}]}";
                        FixtureServer.RespondJson(ctx, resp);
                    };

                    var unconfigured = new OpenAiSentenceProvider(transport, "", "", "");
                    var cfgErr = Sync(unconfigured.TranslateAsync("Hi", CancellationToken.None));
                    if (cfgErr.Error != ErrorCode.ConfigInvalid) return "unconfigured=" + cfgErr.Error;

                    var badAuth = new OpenAiSentenceProvider(transport, server.BaseUrl + "/v1", "bad-key", "gpt-test");
                    var authErr = Sync(badAuth.TranslateAsync("Hi", CancellationToken.None));
                    if (authErr.Error != ErrorCode.AuthFailed) return "authErr=" + authErr.Error;

                    var ok = new OpenAiSentenceProvider(transport, server.BaseUrl + "/v1", "sk-secret", "gpt-test", 12000);
                    var batch = Sync(ok.TranslateToChineseParagraphsAsync("First\nSecond", CancellationToken.None));
                    if (batch.Error != ErrorCode.None) return "batch=" + batch.Error;
                    if (seenAuth != "Bearer sk-secret") return "auth header missing";
                    if (batch.Value == null || batch.Value.Length != 2) return "batch len wrong";
                    if (batch.Value[0].Text != "First" || batch.Value[0].Meaning != "\u7b2c\u4e00\u6761") return "b0 wrong";
                    if (batch.Value[1].Text != "Second" || batch.Value[1].Meaning != "\u7b2c\u4e8c\u6761") return "b1 wrong";
                    return null;
                });

                Case(result, prefix + "/direct_first_hosts", delegate
                {
                    if (!WinHttpTransport.IsDirectFirstHost(new Uri("https://dict.youdao.com/jsonapi?q=hi"))) return "dict.youdao.com";
                    if (!WinHttpTransport.IsDirectFirstHost(new Uri("https://fanyi.youdao.com/webtranslate"))) return "fanyi.youdao.com";
                    if (WinHttpTransport.IsDirectFirstHost(new Uri("https://translate.googleapis.com/translate_a/single"))) return "google should not be direct-first";
                    if (WinHttpTransport.IsDirectFirstHost(new Uri("https://evil-youdao.com/jsonapi"))) return "suffix spoof";
                    return null;
                });

                Case(result, prefix + "/fallback_primary_cap_and_cooldown", delegate
                {
                    int primaryCalls = 0;
                    int fallbackCalls = 0;
                    bool primaryHung = true;
                    server.Handler = delegate(System.Net.HttpListenerContext ctx)
                    {
                        if (ctx.Request.Url.AbsolutePath.StartsWith("/translate_a/", StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref primaryCalls);
                            if (primaryHung) Thread.Sleep(1500);
                            FixtureServer.RespondJson(ctx, "[[[\"\\u8c37\\u6b4c\",\"Hi\",null,null,10]],null,\"en\"]");
                            return;
                        }
                        Interlocked.Increment(ref fallbackCalls);
                        if (ctx.Request.Url.AbsolutePath == "/webtranslate/key")
                        {
                            FixtureServer.RespondJson(ctx, FixturePayloads.KeyPayload(AesKeyText, AesIvText));
                            return;
                        }
                        var input = FormInput(FixtureServer.ReadBody(ctx));
                        var json = FixturePayloads.TranslationSlotsJson(new[] { Pair(input, "\u515c\u5e95:" + input) });
                        FixtureServer.Respond(ctx, 200, "text/html",
                            FixturePayloads.EncryptTranslation(json, AesKeyText, AesIvText));
                    };

                    var google = new GoogleTranslateProvider(transport, server.BaseUrl);
                    var youdao = new YoudaoSentenceProvider(transport, null, null, server.BaseUrl);
                    var fallback = new FallbackSentenceProvider(google, youdao, "google",
                        totalBudgetMs: 3000, primaryTimeoutMs: 350, cooldownThreshold: 2, cooldownMs: 800);

                    // 1st and 2nd calls: primary hits 350ms cap, falls back cleanly within budget.
                    var r1 = Sync(fallback.TranslateAsync("One", CancellationToken.None));
                    if (r1.Error != ErrorCode.None || r1.Source != "webtranslate") return "r1=" + r1.Error + "/" + r1.Source;
                    var r2 = Sync(fallback.TranslateAsync("Two", CancellationToken.None));
                    if (r2.Error != ErrorCode.None || r2.Source != "webtranslate") return "r2=" + r2.Error + "/" + r2.Source;
                    if (Volatile.Read(ref primaryCalls) != 2) return "expected 2 primary calls, got " + primaryCalls;

                    // 3rd call during cooldown: skips primary completely and answers fast via fallback.
                    var watch = Stopwatch.StartNew();
                    var r3 = Sync(fallback.TranslateAsync("Three", CancellationToken.None));
                    watch.Stop();
                    if (r3.Error != ErrorCode.None || r3.Source != "webtranslate") return "r3=" + r3.Error + "/" + r3.Source;
                    if (Volatile.Read(ref primaryCalls) != 2) return "cooldown did not skip primary: " + primaryCalls;
                    if (watch.ElapsedMilliseconds > 300) return "cooldown call too slow: " + watch.ElapsedMilliseconds + "ms";

                    // After cooldown expires and primary recovers: switches back to primary.
                    primaryHung = false;
                    Thread.Sleep(850);
                    var r4 = Sync(fallback.TranslateAsync("Four", CancellationToken.None));
                    if (r4.Error != ErrorCode.None || r4.Source != "google") return "r4=" + r4.Error + "/" + r4.Source;
                    if (Volatile.Read(ref primaryCalls) != 3) return "expected recovery probe, got " + primaryCalls;
                    return null;
                });
            }
        }

        public static bool HasChinese(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (var ch in text)
                if (ch >= '\u4e00' && ch <= '\u9fff') return true;
            return false;
        }

        private static TextPair Pair(string text, string meaning)
        {
            return new TextPair { Text = text, Meaning = meaning };
        }

        /// <summary>Unescaped i= value of a webtranslate POST body: the text being translated.</summary>
        private static string FormInput(string body)
        {
            var start = body.IndexOf("i=", StringComparison.Ordinal);
            if (start < 0) return "";
            start += 2;
            var end = body.IndexOf('&', start);
            if (end < 0) end = body.Length;
            return Uri.UnescapeDataString(body.Substring(start, end - start));
        }

        private static void Case(BenchResult result, string id, Func<string> body)
        {
            var watch = Stopwatch.StartNew();
            string failure;
            try
            {
                failure = body();
            }
            catch (Exception ex)
            {
                watch.Stop();
                result.Fail(id, ex.GetType().Name + ": " + ex.Message);
                return;
            }
            watch.Stop();
            if (failure == null) result.Pass(id, "ok", watch.Elapsed.TotalMilliseconds);
            else result.Fail(id, failure);
        }

        public static T Sync<T>(Task<T> task)
        {
            return task.GetAwaiter().GetResult();
        }

        public static void Sync(Task task)
        {
            task.GetAwaiter().GetResult();
        }
    }
}