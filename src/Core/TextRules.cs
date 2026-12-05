using System;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenDict.Core
{
    public static class TextRules
    {
        private static readonly Regex HyphenBreak =
            new Regex(@"([A-Za-z])-\s*\n\s*([A-Za-z])", RegexOptions.Compiled);

        private static readonly Regex WhiteSpaceRun = new Regex(@"\s+", RegexOptions.Compiled);

        // Whole-token dictionary word: ASCII letters joined by apostrophes or hyphens.
        private static readonly Regex CaptureWord =
            new Regex(@"^[a-z]+(?:['-][a-z]+)*$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly char[] WordSeparators = { ' ', '\t', '\n', '\r', '\f', '\v' };

        public static string CleanOcrText(string raw)
        {
            if (raw == null) return "";

            var text = raw.Normalize(NormalizationForm.FormC)
                .Replace("\r\n", "\n")
                .Replace('\r', '\n');

            while (HyphenBreak.IsMatch(text))
            {
                text = HyphenBreak.Replace(text, "$1$2");
            }

            var builder = new StringBuilder(text.Length);
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                if (builder.Length > 0) builder.Append(' ');
                builder.Append(trimmed);
            }
            return builder.ToString();
        }

        public static int CountEffectiveWords(string raw)
        {
            var cleaned = CleanOcrText(raw);
            if (cleaned.Length == 0) return 0;

            var count = 0;
            foreach (var token in cleaned.Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                if (CoreOf(token).Length > 0) count++;
            }
            return count;
        }

        public static bool IsSentence(string raw, bool forceSentence)
        {
            return forceSentence || CountEffectiveWords(raw) > 3;
        }

        /// <summary>
        /// True only for a single plain dictionary word captured from OCR, so a forced
        /// sentence mode can never route it through word lookup.
        /// </summary>
        public static bool IsCaptureDictionaryWord(string raw, bool forceSentence)
        {
            if (forceSentence) return false;

            var text = NormalizeWordKey(raw);
            if (text.Length == 0) return false;
            return CaptureWord.IsMatch(text);
        }

        public static string NormalizeWordKey(string raw)
        {
            var text = WhiteSpaceRun.Replace(CleanOcrText(raw), " ").Trim();
            if (text.Length == 0) return "";

            text = text.Replace('\u2018', '\'').Replace('\u2019', '\'').Replace('\u02BC', '\'');

            var start = 0;
            var end = text.Length;
            while (start < end && IsMark(text[start])) start++;
            while (end > start && IsMark(text[end - 1])) end--;
            return text.Substring(start, end - start).ToLowerInvariant();
        }

        public static string NormalizeSentenceKey(string raw)
        {
            return CleanOcrText(raw);
        }

        public static string MakeCacheKey(bool isSentence, string normalizedKey)
        {
            return (isSentence ? "S:" : "W:") + (normalizedKey ?? "");
        }

        private static string CoreOf(string token)
        {
            var start = 0;
            var end = token.Length;
            while (start < end && IsMark(token[start])) start++;
            while (end > start && IsMark(token[end - 1])) end--;
            return start == 0 && end == token.Length ? token : token.Substring(start, end - start);
        }

        private static bool IsMark(char c)
        {
            return char.IsPunctuation(c) || char.IsSymbol(c);
        }
    }
}