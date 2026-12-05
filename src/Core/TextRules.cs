using System;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenDict.Core
{
    /// <summary>What a capture or paste should be looked up as.</summary>
    public enum LookupIntent { Empty, Word, Sentence }

    public static class TextRules
    {
        private static readonly Regex HyphenBreak =
            new Regex(@"([A-Za-z])-\s*\n\s*([A-Za-z])", RegexOptions.Compiled);

        private static readonly Regex WhiteSpaceRun = new Regex(@"\s+", RegexOptions.Compiled);

        // Strict bare dictionary word: ASCII letters joined by straight apostrophes or hyphens.
        // \z keeps a trailing newline from ever matching as the end of a word.
        private static readonly Regex CaptureWord =
            new Regex(@"\A[A-Za-z]+(?:['-][A-Za-z]+)*\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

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

        /// <summary>
        /// Single routing decision for capture, paste and retry. Runs on the cleaned text
        /// before word-key normalization, so punctuation never turns a word into a word.
        /// </summary>
        public static LookupIntent Classify(string raw, bool forceSentence)
        {
            var text = CleanOcrText(raw).Trim();
            if (text.Length == 0) return LookupIntent.Empty;
            if (forceSentence) return LookupIntent.Sentence;
            return CaptureWord.IsMatch(text) ? LookupIntent.Word : LookupIntent.Sentence;
        }

        public static bool IsSentence(string raw, bool forceSentence)
        {
            return Classify(raw, forceSentence) == LookupIntent.Sentence;
        }

        /// <summary>
        /// True only for a single plain dictionary word captured from OCR, so a forced
        /// sentence mode can never route it through word lookup.
        /// </summary>
        public static bool IsCaptureDictionaryWord(string raw, bool forceSentence)
        {
            return Classify(raw, forceSentence) == LookupIntent.Word;
        }

        /// <summary>
        /// True when a capture has enough text to look up without the user pressing Enter:
        /// two visible ASCII characters, or one CJK character of any supported script.
        /// </summary>
        public static bool CanAutoLookup(string raw)
        {
            var text = (raw ?? "").Trim();
            var ascii = 0;

            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        if (IsCjkScalar(char.ConvertToUtf32(c, text[i + 1]))) return true;
                        i++;
                    }
                    // A lone surrogate is invisible: never count it and never crash.
                    continue;
                }
                if (char.IsLowSurrogate(c)) continue;

                if (c > ' ' && c <= '~')
                {
                    if (++ascii >= 2) return true;
                    continue;
                }
                if (IsCjkScalar(c)) return true;
            }
            return false;
        }

        /// <summary>Han, Kana and Hangul, including supplementary-plane Han.</summary>
        private static bool IsCjkScalar(int cp)
        {
            if (cp >= 0x4E00 && cp <= 0x9FFF) return true;   // CJK Unified Ideographs
            if (cp >= 0x3400 && cp <= 0x4DBF) return true;   // Extension A
            if (cp >= 0xF900 && cp <= 0xFAFF) return true;   // Compatibility Ideographs
            if (cp >= 0x20000 && cp <= 0x3FFFF) return true; // Extensions B-H and supplement planes
            if (cp >= 0x3040 && cp <= 0x30FF) return true;   // Hiragana and Katakana
            if (cp >= 0x31F0 && cp <= 0x31FF) return true;   // Katakana Phonetic Extensions
            if (cp >= 0xAC00 && cp <= 0xD7AF) return true;   // Hangul Syllables
            if (cp >= 0x1100 && cp <= 0x11FF) return true;   // Hangul Jamo
            if (cp >= 0x3130 && cp <= 0x318F) return true;   // Hangul Compatibility Jamo
            if (cp >= 0xA960 && cp <= 0xA97F) return true;   // Hangul Jamo Extended-A
            if (cp >= 0xD7B0 && cp <= 0xD7FF) return true;   // Hangul Jamo Extended-B
            return false;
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