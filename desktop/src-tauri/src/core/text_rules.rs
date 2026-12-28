use regex::Regex;
use std::sync::LazyLock;
use unicode_normalization::UnicodeNormalization;

use super::contracts::LookupIntent;

static HYPHEN_BREAK: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"([A-Za-z])-\s*\n\s*([A-Za-z])").expect("valid regex"));
static WHITESPACE_RUN: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\s+").expect("valid regex"));
static TRIM_MARKS: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^[\p{P}\p{S}]+|[\p{P}\p{S}]+$").expect("valid regex"));
static CAPTURE_WORD: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\A[A-Za-z]+(?:['-][A-Za-z]+)*\z").expect("valid regex"));

pub fn clean_ocr_text(raw: &str) -> String {
    let mut text: String = raw
        .nfc()
        .collect::<String>()
        .replace("\r\n", "\n")
        .replace('\r', "\n");

    loop {
        let replaced = HYPHEN_BREAK.replace_all(&text, "$1$2");
        if replaced == text {
            break;
        }
        text = replaced.into_owned();
    }

    let mut builder = String::with_capacity(text.len());
    for line in text.split('\n') {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        if !builder.is_empty() {
            builder.push(' ');
        }
        builder.push_str(trimmed);
    }
    builder
}

pub fn count_effective_words(raw: &str) -> usize {
    let cleaned = clean_ocr_text(raw);
    if cleaned.is_empty() {
        return 0;
    }
    cleaned
        .split(|c: char| matches!(c, ' ' | '\t' | '\n' | '\r' | '\x0c' | '\x0b'))
        .filter(|token| !token.is_empty() && !TRIM_MARKS.replace_all(token, "").is_empty())
        .count()
}

pub fn classify(raw: &str, force_sentence: bool) -> LookupIntent {
    let text = raw.trim();
    if text.is_empty() {
        return LookupIntent::Empty;
    }
    if force_sentence {
        return LookupIntent::Sentence;
    }
    if CAPTURE_WORD.is_match(text) {
        LookupIntent::Word
    } else {
        LookupIntent::Sentence
    }
}

pub fn is_sentence(raw: &str, force_sentence: bool) -> bool {
    classify(raw, force_sentence) == LookupIntent::Sentence
}

pub fn is_capture_dictionary_word(raw: &str, force_sentence: bool) -> bool {
    classify(raw, force_sentence) == LookupIntent::Word
}

pub fn can_auto_lookup(raw: &str) -> bool {
    let text = raw.trim();
    let mut ascii = 0;
    for c in text.chars() {
        if c > ' ' && c <= '~' {
            ascii += 1;
            if ascii >= 2 {
                return true;
            }
            continue;
        }
        if is_cjk_scalar(c as u32) {
            return true;
        }
    }
    false
}

fn is_cjk_scalar(cp: u32) -> bool {
    matches!(
        cp,
        0x4E00..=0x9FFF
            | 0x3400..=0x4DBF
            | 0xF900..=0xFAFF
            | 0x20000..=0x2A6DF
            | 0x2A700..=0x2B73F
            | 0x2B740..=0x2B81F
            | 0x2B820..=0x2CEAF
            | 0x2CEB0..=0x2EBEF
            | 0x2EBF0..=0x2EE5F
            | 0x2F800..=0x2FA1F
            | 0x30000..=0x3134F
            | 0x31350..=0x323AF
            | 0x3041..=0x3096
            | 0x309D..=0x309F
            | 0x30A1..=0x30FA
            | 0x30FC..=0x30FF
            | 0x31F0..=0x31FF
            | 0xFF66..=0xFF9F
            | 0x1B000..=0x1B0FF
            | 0x1B100..=0x1B12F
            | 0x1B130..=0x1B16F
            | 0xAC00..=0xD7AF
            | 0x1100..=0x11FF
            | 0x3130..=0x318F
            | 0xA960..=0xA97F
            | 0xD7B0..=0xD7FF
            | 0xFFA0..=0xFFDC
    )
}

pub fn normalize_word_key(raw: &str) -> String {
    let cleaned = clean_ocr_text(raw);
    let collapsed = WHITESPACE_RUN.replace_all(&cleaned, " ");
    let text = collapsed
        .trim()
        .replace(['\u{2018}', '\u{2019}', '\u{02BC}'], "'");
    if text.is_empty() {
        return String::new();
    }
    TRIM_MARKS.replace_all(&text, "").to_lowercase()
}

pub fn normalize_sentence_key(raw: &str) -> String {
    clean_ocr_text(raw)
}

pub fn make_cache_key(is_sentence: bool, normalized_key: &str) -> String {
    format!("{}{}", if is_sentence { "S:" } else { "W:" }, normalized_key)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn clean_joins_hyphenated_line_breaks() {
        assert_eq!(clean_ocr_text("exam-\n  ple"), "example");
        assert_eq!(clean_ocr_text("well-\nknown word"), "wellknown word");
        assert_eq!(clean_ocr_text("a-\r\nb-\r\nc"), "abc");
        assert_eq!(clean_ocr_text("  hello \r\n\r\n world  "), "hello world");
    }

    #[test]
    fn clean_nfc_normalizes() {
        assert_eq!(clean_ocr_text("e\u{0301}"), "\u{00e9}");
    }

    #[test]
    fn classify_word_vs_sentence() {
        assert_eq!(classify("  hello  ", false), LookupIntent::Word);
        assert_eq!(classify("don't", false), LookupIntent::Word);
        assert_eq!(classify("well-known", false), LookupIntent::Word);
        assert_eq!(classify("hello!", false), LookupIntent::Sentence);
        assert_eq!(classify("two words", false), LookupIntent::Sentence);
        assert_eq!(classify("hello", true), LookupIntent::Sentence);
        assert_eq!(classify("   ", false), LookupIntent::Empty);
        assert_eq!(classify("caf\u{00e9}", false), LookupIntent::Sentence);
    }

    #[test]
    fn auto_lookup_requires_two_ascii_or_cjk() {
        assert!(can_auto_lookup("hi"));
        assert!(can_auto_lookup("a b"));
        assert!(!can_auto_lookup("a"));
        assert!(!can_auto_lookup("!"));
        assert!(can_auto_lookup("中"));
        assert!(can_auto_lookup("あ"));
        assert!(can_auto_lookup("한"));
        assert!(can_auto_lookup("\u{20000}"));
        assert!(!can_auto_lookup("\u{3ffff}"));
        assert!(!can_auto_lookup(" \t "));
    }

    #[test]
    fn word_key_normalizes_quotes_marks_and_case() {
        assert_eq!(normalize_word_key("  Hello,  World! "), "hello, world");
        assert_eq!(normalize_word_key("\"don\u{2019}t\""), "don't");
        assert_eq!(normalize_word_key("\u{2018}Can\u{2019}t"), "can't");
        assert_eq!(normalize_word_key("(test)"), "test");
        assert_eq!(normalize_word_key("exam-\nple"), "example");
        assert_eq!(normalize_word_key("!!!"), "");
        assert_eq!(normalize_sentence_key("  Hello\r\nWorld "), "Hello World");
    }

    #[test]
    fn cache_keys_are_prefixed() {
        assert_eq!(make_cache_key(false, "cat"), "W:cat");
        assert_eq!(make_cache_key(true, "A cat."), "S:A cat.");
    }

    #[test]
    fn effective_word_count_ignores_mark_only_tokens() {
        assert_eq!(count_effective_words("hello --- world"), 2);
        assert_eq!(count_effective_words("!!!"), 0);
    }
}
