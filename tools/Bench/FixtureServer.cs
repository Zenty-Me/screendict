using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using ScreenDict.Core;

namespace ScreenDict.Bench
{
    /// <summary>Loopback-only HTTP endpoint with a swappable handler. Never used for real traffic.</summary>
    public sealed class FixtureServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly Thread _thread;
        private volatile bool _stop;
        private long _hits;

        public FixtureServer()
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var port = FreePort();
                var listener = new HttpListener();
                listener.Prefixes.Add("http://localhost:" + port + "/");
                try
                {
                    listener.Start();
                    _listener = listener;
                    BaseUrl = "http://localhost:" + port;
                    break;
                }
                catch (HttpListenerException)
                {
                    listener.Close();
                }
                catch (System.Net.Sockets.SocketException)
                {
                    listener.Close();
                }
            }
            if (_listener == null) throw new InvalidOperationException("could not start loopback HttpListener");

            _thread = new Thread(Loop) { IsBackground = true, Name = "bench-fixtures" };
            _thread.Start();
        }

        public string BaseUrl { get; private set; }

        public long Hits { get { return Interlocked.Read(ref _hits); } }

        /// <summary>Set before each scenario; runs on a worker thread and must answer the context.</summary>
        public Action<HttpListenerContext> Handler = delegate(HttpListenerContext ctx) { Respond(ctx, 404, "text/plain", new byte[0]); };

        public long ResetHits()
        {
            return Interlocked.Exchange(ref _hits, 0);
        }

        private static int FreePort()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        private void Loop()
        {
            while (!_stop)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = _listener.GetContext();
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (InvalidOperationException)
                {
                    break;
                }

                Interlocked.Increment(ref _hits);
                ThreadPool.QueueUserWorkItem(delegate(object state)
                {
                    var context = (HttpListenerContext)state;
                    try
                    {
                        Handler(context);
                    }
                    catch (Exception)
                    {
                        TryRespond(context, 500, "text/plain", Encoding.UTF8.GetBytes("fixture error"));
                    }
                }, ctx);
            }
        }

        public static void Respond(HttpListenerContext ctx, int status, string contentType, byte[] body)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = body.Length;
            if (body.Length > 0) ctx.Response.OutputStream.Write(body, 0, body.Length);
            ctx.Response.OutputStream.Close();
        }

        public static void RespondJson(HttpListenerContext ctx, string json)
        {
            Respond(ctx, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
        }

        public static void RespondText(HttpListenerContext ctx, string text, string contentType)
        {
            Respond(ctx, 200, contentType, Encoding.UTF8.GetBytes(text));
        }

        /// <summary>Sleeps before answering; used to trigger the client's total timeout.</summary>
        public static void RespondAfter(HttpListenerContext ctx, int delayMs, int status, string contentType, byte[] body)
        {
            Thread.Sleep(delayMs);
            TryRespond(ctx, status, contentType, body);
        }

        private static void TryRespond(HttpListenerContext ctx, int status, string contentType, byte[] body)
        {
            try
            {
                Respond(ctx, status, contentType, body);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>Consumes the request body so the client's send call completes.</summary>
        public static string ReadBody(HttpListenerContext ctx)
        {
            if (!ctx.Request.HasEntityBody) return "";
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        public void Dispose()
        {
            _stop = true;
            try
            {
                _listener.Stop();
            }
            catch (Exception)
            {
            }
            try
            {
                _listener.Close();
            }
            catch (Exception)
            {
            }
            if (_thread != null && !_thread.Join(2000)) { /* background thread; no handle leak beyond exit */ }
        }
    }

    /// <summary>Payload builders for the local fixtures.</summary>
    public static class FixturePayloads
    {
        public const string WordJsonObjects =
@"{""return-phrase"":{""word"":""apple""},
""ec"":{""word"":[{""usphone"":""ˈæpl"",""ukphone"":""ˈæpl"",
""trs"":[{""tr"":[{""l"":{""i"":[{""i"":""苹果""},{""i"":""苹果树""}]}}]}]}]}}";

        public const string WordJsonStrings =
@"{""return-phrase"":""apple"",""usphone"":""ˈæpl"",
""trs"":[{""tr"":[{""l"":[""n. 苹果"",""苹果树""]}]}],
""wfs"":[{""wf"":{""name"":""复数"",""value"":""apples""}}]}";

        public const string WordJsonMixed =
@"{""return-phrase"":{""return-phrase"":""apple""},
""ec"":{""word"":[{""trs"":[{""tr"":[{""l"":[{""i"":""n. 苹果""},""苹果树""]}]}]}]}}";

        /// <summary>200 with an empty word: jsonapi not-found, the suggest downgrade trigger.</summary>
        public const string EmptyJsonApi = @"{""return-phrase"":"""",""trs"":[]}";

        public const string SuggestSame =
@"{""data"":{""entries"":[{""entry"":""hello"",""explain"":""int. 喂；哈罗\nn. 表示问候""}]}}";

        public const string SuggestOther =
@"{""data"":{""entries"":[{""entry"":""hellos"",""explain"":""n. 招呼""}]}}";

        public static string KeyPayload(string aesKeyText, string aesIvText)
        {
            return "{\"data\":{\"aesKey\":\"" + aesKeyText + "\",\"aesIv\":\"" + aesIvText +
                   "\",\"secretKey\":\"fixture-secret\"}}";
        }

        public static string TranslationJson(string text)
        {
            return "{\"code\":0,\"translateResult\":[[{\"src\":\"The quick brown fox jumps over the lazy dog.\",\"tgt\":\""
                   + text + "\"}]]}";
        }

        /// <summary>
        /// Builds a translateResult with one outer slot per paragraph; each slot keeps its own
        /// segment list, so multi-segment paragraphs and empty slots can be exercised.
        /// </summary>
        public static string TranslationSlotsJson(params TextPair[][] slots)
        {
            var json = new StringBuilder("{\"code\":0,\"translateResult\":[");
            for (var i = 0; i < slots.Length; i++)
            {
                if (i > 0) json.Append(',');
                json.Append('[');
                var slot = slots[i] ?? new TextPair[0];
                for (var j = 0; j < slot.Length; j++)
                {
                    if (j > 0) json.Append(',');
                    json.Append("{\"src\":\"").Append(JsonEscape(slot[j].Text))
                        .Append("\",\"tgt\":\"").Append(JsonEscape(slot[j].Meaning)).Append("\"}");
                }
                json.Append(']');
            }
            return json.Append("]}").ToString();
        }

        private static string JsonEscape(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        public static byte[] EncryptTranslation(string json, string aesKeyText, string aesIvText)
        {
            byte[] cipher;
            using (var aes = Aes.Create())
            {
                aes.KeySize = 128;
                aes.BlockSize = 128;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = Md5Raw(aesKeyText);
                aes.IV = Md5Raw(aesIvText);
                using (var encryptor = aes.CreateEncryptor())
                {
                    var plain = Encoding.UTF8.GetBytes(json);
                    cipher = encryptor.TransformFinalBlock(plain, 0, plain.Length);
                }
            }
            return Encoding.UTF8.GetBytes(Convert.ToBase64String(cipher));
        }

        public static byte[] Md5Raw(string text)
        {
            using (var md5 = MD5.Create())
            {
                return md5.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
            }
        }

        /// <summary>A decodable-looking MP3 stub: ID3 tag followed by padding (header check only).</summary>
        public static byte[] Mp3Stub()
        {
            var body = new byte[512];
            body[0] = 0x49;
            body[1] = 0x44;
            body[2] = 0x33;
            body[3] = 0x04;
            for (var i = 10; i < body.Length; i++) body[i] = (byte)(i % 251);
            return body;
        }
    }
}