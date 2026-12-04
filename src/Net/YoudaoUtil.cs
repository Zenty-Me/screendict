using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using ScreenDict.Core;

namespace ScreenDict.Net
{
    /// <summary>Tolerant accessors over JavaScriptSerializer's object graph.</summary>
    internal static class YoudaoJson
    {
        private static readonly string[] TextKeys = { "i", "l", "s", "tran", "text", "value", "tr", "exp" };

        public static object Parse(string text)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 200 };
            return serializer.DeserializeObject(text);
        }

        public static IDictionary<string, object> Dict(object node)
        {
            return node as IDictionary<string, object>;
        }

        public static object Get(IDictionary<string, object> dict, string key)
        {
            object value;
            if (dict != null && key != null && dict.TryGetValue(key, out value))
                return value;
            return null;
        }

        public static object[] Array(object node)
        {
            var array = node as object[];
            return array ?? new object[0];
        }

        /// <summary>Normalizes null / single-object / array into an enumerable of nodes.</summary>
        public static IEnumerable<object> Items(object node)
        {
            if (node == null) yield break;
            var array = node as object[];
            if (array != null)
            {
                for (int i = 0; i < array.Length; i++) yield return array[i];
                yield break;
            }
            yield return node;
        }

        /// <summary>Reads a leaf that may be a string, a wrapper object, or a nested array.</summary>
        public static string TextOf(object node)
        {
            if (node == null) return "";
            var text = node as string;
            if (text != null) return text.Trim();
            var array = node as object[];
            if (array != null)
            {
                for (int i = 0; i < array.Length; i++)
                {
                    string item = TextOf(array[i]);
                    if (item.Length > 0) return item;
                }
                return "";
            }
            var dict = Dict(node);
            if (dict != null)
            {
                foreach (string key in new[] { "word", "return-phrase", "text", "value", "i", "tran", "s" })
                {
                    string item = TextOf(Get(dict, key));
                    if (item.Length > 0) return item;
                }
            }
            return "";
        }

        /// <summary>Flattens every non-empty leaf string below node (definitions, explains, ...).</summary>
        public static void CollectText(object node, List<string> sink)
        {
            if (node == null || sink == null) return;

            var text = node as string;
            if (text != null)
            {
                text = text.Trim();
                if (text.Length > 0) sink.Add(text);
                return;
            }

            var array = node as object[];
            if (array != null)
            {
                for (int i = 0; i < array.Length; i++) CollectText(array[i], sink);
                return;
            }

            var dict = Dict(node);
            if (dict == null) return;

            bool matched = false;
            foreach (string key in TextKeys)
            {
                object value;
                if (!dict.TryGetValue(key, out value)) continue;
                matched = true;
                CollectText(value, sink);
            }
            if (matched) return;

            foreach (object value in dict.Values) CollectText(value, sink);
        }

        public static string[] SplitLines(string text)
        {
            if (string.IsNullOrEmpty(text)) return new string[0];
            var parts = new List<string>();
            foreach (string line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.Length > 0) parts.Add(trimmed);
            }
            return parts.ToArray();
        }

        public static string DecodeUtf8(byte[] body)
        {
            if (body == null || body.Length == 0) return "";
            int offset = 0;
            if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF) offset = 3;
            return Encoding.UTF8.GetString(body, offset, body.Length - offset);
        }
    }

    /// <summary>
    /// Single mapping from a raw transport outcome to the frozen error contract:
    /// a spent budget stays Timeout, a failure that never reached a status line is Network,
    /// 429 is RateLimited, 5xx is a transient Network, and every other non-2xx status
    /// (400, 403, 404, 3xx, ...) is a definitive HttpRejected.
    /// </summary>
    internal static class HttpOutcome
    {
        public static ErrorCode Classify(HttpResponseData response)
        {
            if (response == null) return ErrorCode.Network;
            if (response.Error == ErrorCode.Timeout) return ErrorCode.Timeout;

            int status = response.StatusCode;
            if (status == 429) return ErrorCode.RateLimited;
            if (status >= 500 && status <= 599) return ErrorCode.Network;
            if (status >= 300) return ErrorCode.HttpRejected;

            return response.Error;
        }
    }

    internal static class HashUtil
    {
        public static string Md5Hex(string text)
        {
            using (MD5 md5 = MD5.Create())
            {
                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                return ToHex(hash);
            }
        }

        public static byte[] Md5Raw(string text)
        {
            using (MD5 md5 = MD5.Create())
                return md5.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
        }

        public static string Sha256Hex(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                return ToHex(hash);
            }
        }

        private static string ToHex(byte[] hash)
        {
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }
    }

    /// <summary>Monotonic milliseconds; wall-clock changes must not extend cache lifetimes.</summary>
    internal static class MonoClock
    {
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        public static long NowMs
        {
            get { return Clock.ElapsedMilliseconds; }
        }
    }
}