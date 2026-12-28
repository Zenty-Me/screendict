use std::sync::Arc;
use std::time::Instant;

use async_trait::async_trait;
use serde_json::{Map, Value};
use tokio_util::sync::CancellationToken;

use crate::core::contracts::{
    ErrorCode, LookupResult, TextPair, WordEntry, WordLookupProvider,
};

use super::http::{
    decode_utf8, encode_component, HttpTransport, BROWSER_USER_AGENT, DEFAULT_CONNECT_TIMEOUT_MS,
    DEFAULT_TOTAL_TIMEOUT_MS,
};

const DEFAULT_BASE_URL: &str = "https://dict.youdao.com";
const SUGGEST_BUDGET_FLOOR_MS: u64 = 200;

const TEXT_KEYS: [&str; 8] = ["i", "l", "s", "tran", "text", "value", "tr", "exp"];
const LEAF_KEYS: [&str; 7] = ["word", "return-phrase", "text", "value", "i", "tran", "s"];

/// Tolerant JSON accessors mirroring `YoudaoJson` in `src/Net/YoudaoUtil.cs`.
pub(crate) fn dict(node: Option<&Value>) -> Option<&Map<String, Value>> {
    node?.as_object()
}

pub(crate) fn get<'a>(node: Option<&'a Value>, key: &str) -> Option<&'a Value> {
    node?.as_object()?.get(key)
}

/// Normalizes null / single-object / array into a list of nodes.
pub(crate) fn items(node: Option<&Value>) -> Vec<&Value> {
    match node {
        None | Some(Value::Null) => Vec::new(),
        Some(Value::Array(array)) => array.iter().collect(),
        Some(value) => vec![value],
    }
}

/// Reads a leaf that may be a string, a wrapper object, or a nested array.
pub(crate) fn text_of(node: Option<&Value>) -> String {
    let Some(node) = node else {
        return String::new();
    };
    match node {
        Value::Null => String::new(),
        Value::String(text) => text.trim().to_string(),
        Value::Array(array) => {
            for item in array {
                let text = text_of(Some(item));
                if !text.is_empty() {
                    return text;
                }
            }
            String::new()
        }
        Value::Object(_) => {
            for key in LEAF_KEYS {
                let text = text_of(get(Some(node), key));
                if !text.is_empty() {
                    return text;
                }
            }
            String::new()
        }
        _ => String::new(),
    }
}

/// Flattens every non-empty leaf string below node (definitions, explains, ...).
pub(crate) fn collect_text(node: Option<&Value>, sink: &mut Vec<String>) {
    let Some(node) = node else {
        return;
    };
    match node {
        Value::Null => {}
        Value::String(text) => {
            let trimmed = text.trim();
            if !trimmed.is_empty() {
                sink.push(trimmed.to_string());
            }
        }
        Value::Array(array) => {
            for item in array {
                collect_text(Some(item), sink);
            }
        }
        Value::Object(map) => {
            let mut matched = false;
            for key in TEXT_KEYS {
                if let Some(value) = map.get(key) {
                    matched = true;
                    collect_text(Some(value), sink);
                }
            }
            if matched {
                return;
            }
            for value in map.values() {
                collect_text(Some(value), sink);
            }
        }
        _ => {}
    }
}

pub(crate) fn split_lines(text: &str) -> Vec<String> {
    text.replace("\r\n", "\n")
        .replace('\r', "\n")
        .split('\n')
        .map(|line| line.trim().to_string())
        .filter(|line| !line.is_empty())
        .collect()
}

pub struct YoudaoWordProvider {
    http: Arc<HttpTransport>,
    base_url: String,
    connect_timeout_ms: u64,
    total_timeout_ms: u64,
}

impl YoudaoWordProvider {
    pub fn new(http: Arc<HttpTransport>) -> Self {
        Self::with_config(
            http,
            DEFAULT_BASE_URL,
            DEFAULT_CONNECT_TIMEOUT_MS,
            DEFAULT_TOTAL_TIMEOUT_MS,
        )
    }

    pub fn with_config(
        http: Arc<HttpTransport>,
        base_url: impl Into<String>,
        connect_timeout_ms: u64,
        total_timeout_ms: u64,
    ) -> Self {
        let base = base_url.into();
        Self {
            http,
            base_url: if base.is_empty() {
                DEFAULT_BASE_URL.to_string()
            } else {
                base.trim_end_matches('/').to_string()
            },
            connect_timeout_ms: if connect_timeout_ms > 0 {
                connect_timeout_ms
            } else {
                DEFAULT_CONNECT_TIMEOUT_MS
            },
            total_timeout_ms: if total_timeout_ms > 0 {
                total_timeout_ms
            } else {
                DEFAULT_TOTAL_TIMEOUT_MS
            },
        }
    }

    fn remaining_ms(&self, started: Instant) -> u64 {
        let elapsed = started.elapsed().as_millis() as u64;
        self.total_timeout_ms.saturating_sub(elapsed)
    }
}

fn headers() -> [(&'static str, &'static str); 3] {
    [
        ("User-Agent", BROWSER_USER_AGENT),
        ("Referer", "https://dict.youdao.com/"),
        ("Accept", "application/json, text/plain, */*"),
    ]
}

#[async_trait]
impl WordLookupProvider for YoudaoWordProvider {
    async fn lookup(&self, word: &str, cancel: CancellationToken) -> LookupResult<WordEntry> {
        let query = word.trim();
        if query.is_empty() {
            return LookupResult::err(ErrorCode::NotFound, 0.0, 0.0);
        }

        let started = Instant::now();
        let mut net_ms = 0.0;
        let mut decode_ms = 0.0;

        let remaining = self.remaining_ms(started);
        if remaining == 0 {
            return LookupResult::err(ErrorCode::Timeout, 0.0, 0.0);
        }

        let url = format!(
            "{}/jsonapi?q={}",
            self.base_url,
            encode_component(query)
        );
        let response = self
            .http
            .get(
                &url,
                &headers(),
                self.connect_timeout_ms.min(remaining),
                remaining,
                &cancel,
            )
            .await;
        net_ms += response.net_ms;

        let mut error = response.error;
        let mut entry = None;
        if error == ErrorCode::None {
            let decode_watch = Instant::now();
            match parse_jsonapi(&response.body, query) {
                Ok(parsed) => entry = Some(parsed),
                Err(code) => error = code,
            }
            decode_ms += decode_watch.elapsed().as_secs_f64() * 1000.0;
        }

        if error == ErrorCode::None {
            return LookupResult::ok(entry.expect("entry set on ok"), "jsonapi", net_ms, decode_ms);
        }

        // Only a healthy but empty/invalid jsonapi answer is worth a suggest retry.
        if matches!(error, ErrorCode::NotFound | ErrorCode::Parse) {
            let suggest_remaining = self.remaining_ms(started);
            if suggest_remaining > SUGGEST_BUDGET_FLOOR_MS {
                let url = format!(
                    "{}/suggest?num=5&ver=3.0&doctype=json&q={}",
                    self.base_url,
                    encode_component(query)
                );
                let response = self
                    .http
                    .get(
                        &url,
                        &headers(),
                        self.connect_timeout_ms.min(suggest_remaining),
                        suggest_remaining,
                        &cancel,
                    )
                    .await;
                net_ms += response.net_ms;

                let mut suggest_error = response.error;
                let mut suggest_entry = None;
                if suggest_error == ErrorCode::None {
                    let decode_watch = Instant::now();
                    match parse_suggest(&response.body, query) {
                        Ok(parsed) => suggest_entry = Some(parsed),
                        Err(code) => suggest_error = code,
                    }
                    decode_ms += decode_watch.elapsed().as_secs_f64() * 1000.0;
                }

                // The downgrade ran and failed on its own merits: report that, not the jsonapi miss.
                return LookupResult {
                    error: suggest_error,
                    value: if suggest_error == ErrorCode::None {
                        suggest_entry
                    } else {
                        None
                    },
                    source: "suggest".to_string(),
                    net_ms,
                    decode_ms,
                };
            }
        }

        LookupResult {
            error,
            value: None,
            source: "jsonapi".to_string(),
            net_ms,
            decode_ms,
        }
    }
}

pub(crate) fn parse_jsonapi(body: &[u8], requested_word: &str) -> Result<WordEntry, ErrorCode> {
    let text = decode_utf8(body);
    if text.trim().is_empty() {
        return Err(ErrorCode::Parse);
    }
    let node: Value = serde_json::from_str(&text).map_err(|_| ErrorCode::Parse)?;
    if !node.is_object() {
        return Err(ErrorCode::Parse);
    }

    let entry = extract_word(&node, requested_word);
    if entry.definitions.is_empty() {
        return Err(ErrorCode::NotFound);
    }
    Ok(entry)
}

fn extract_word(root: &Value, requested_word: &str) -> WordEntry {
    let root_map = root.as_object().expect("root object checked by caller");

    let phrase = text_of(get(Some(root), "return-phrase"));
    let word = if phrase.is_empty() {
        requested_word.to_string()
    } else {
        phrase
    };

    // Modern payloads nest under ec.word[0]; older ones under ce.word[0].
    let mut word_node = first_word(get(get(Some(root), "ec"), "word"));
    if word_node.is_none() {
        word_node = first_word(get(get(Some(root), "ce"), "word"));
    }
    let word_dict = word_node.and_then(|node| node.as_object());

    let us_phone = text_of(take(word_dict, root_map, "usphone"));
    let uk_phone = text_of(take(word_dict, root_map, "ukphone"));

    let mut definitions = Vec::new();
    collect_definitions(take(word_dict, root_map, "trs"), &mut definitions);

    let forms = extract_forms(take(word_dict, root_map, "wfs"));
    let examples = extract_examples(take(word_dict, root_map, "blng_sents_part"));
    let synonyms = extract_synonyms(take(word_dict, root_map, "syno"));
    let phrases = extract_phrases(take(word_dict, root_map, "phrs"));

    WordEntry {
        word,
        us_phone,
        uk_phone,
        definitions,
        forms,
        examples,
        synonyms,
        phrases,
    }
}

fn first_word(words_node: Option<&Value>) -> Option<&Value> {
    items(words_node).into_iter().next()
}

/// Word-scoped value, falling back to the document root.
fn take<'a>(
    word_dict: Option<&'a Map<String, Value>>,
    root: &'a Map<String, Value>,
    key: &str,
) -> Option<&'a Value> {
    let from_word = word_dict
        .and_then(|dict| dict.get(key))
        .filter(|value| !value.is_null());
    if from_word.is_some() {
        return from_word;
    }
    if word_dict.is_none_or(|dict| !std::ptr::eq(dict, root)) {
        root.get(key).filter(|value| !value.is_null())
    } else {
        None
    }
}

fn collect_definitions(trs_node: Option<&Value>, sink: &mut Vec<String>) {
    for trs_item in items(trs_node) {
        let tr_node = match trs_item.as_object() {
            Some(dict) => dict.get("tr"),
            None => Some(trs_item),
        };
        for tr_item in items(tr_node) {
            let l_node = match tr_item.as_object() {
                Some(dict) => dict.get("l"),
                None => Some(tr_item),
            };
            for l_item in items(l_node) {
                let i_node = match l_item.as_object() {
                    Some(dict) => dict.get("i"),
                    None => Some(l_item),
                };
                collect_text(i_node, sink);
            }
        }
    }
}

fn extract_forms(wfs_node: Option<&Value>) -> Vec<TextPair> {
    let mut forms = Vec::new();
    for item in items(wfs_node) {
        let wf_node = match item.as_object() {
            Some(dict) => dict.get("wf"),
            None => Some(item),
        };
        let Some(wf) = wf_node.and_then(|node| node.as_object()) else {
            continue;
        };
        let name = text_of(wf.get("name"));
        let value = text_of(wf.get("value"));
        if name.is_empty() && value.is_empty() {
            continue;
        }
        forms.push(TextPair {
            text: name,
            meaning: value,
        });
    }
    forms
}

fn extract_examples(sentence_part_node: Option<&Value>) -> Vec<TextPair> {
    let pairs = match sentence_part_node.and_then(|node| node.as_object()) {
        Some(holder) => holder.get("sentence-pair"),
        None => sentence_part_node,
    };

    let mut examples = Vec::new();
    for item in items(pairs) {
        let Some(dict) = item.as_object() else {
            continue;
        };
        let sentence = text_of(dict.get("sentence"));
        let translation = text_of(dict.get("sentence-translation"));
        if sentence.is_empty() {
            continue;
        }
        examples.push(TextPair {
            text: sentence,
            meaning: translation,
        });
    }
    examples
}

fn extract_synonyms(syno_node: Option<&Value>) -> Vec<String> {
    let synos = match syno_node.and_then(|node| node.as_object()) {
        Some(holder) => holder.get("synos"),
        None => syno_node,
    };

    let mut synonyms = Vec::new();
    for item in items(synos) {
        let Some(dict) = item.as_object() else {
            let plain = text_of(Some(item));
            if !plain.is_empty() {
                synonyms.push(plain);
            }
            continue;
        };

        let tran = text_of(dict.get("tran"));
        if !tran.is_empty() {
            synonyms.push(tran);
            continue;
        }

        let mut words = Vec::new();
        for hwd in items(dict.get("hwds")) {
            let word = text_of(hwd.as_object().and_then(|node| node.get("w")));
            if !word.is_empty() {
                words.push(word);
            }
        }
        if !words.is_empty() {
            synonyms.push(words.join(", "));
        }
    }
    synonyms
}

fn extract_phrases(phrs_node: Option<&Value>) -> Vec<TextPair> {
    let mut phrases = Vec::new();
    for item in items(phrs_node) {
        let phr_node = match item.as_object() {
            Some(dict) => dict.get("phr"),
            None => Some(item),
        };
        let Some(phr) = phr_node.and_then(|node| node.as_object()) else {
            continue;
        };

        let mut headword = text_of(phr.get("headword"));
        if headword.is_empty() {
            headword = text_of(phr.get("text"));
        }

        let mut meanings = Vec::new();
        collect_definitions(phr.get("trs"), &mut meanings);
        if headword.is_empty() && meanings.is_empty() {
            continue;
        }

        phrases.push(TextPair {
            text: headword,
            meaning: meanings.into_iter().next().unwrap_or_default(),
        });
    }
    phrases
}

pub(crate) fn parse_suggest(body: &[u8], requested_word: &str) -> Result<WordEntry, ErrorCode> {
    let text = decode_utf8(body);
    if text.trim().is_empty() {
        return Err(ErrorCode::Parse);
    }
    let node: Value = serde_json::from_str(&text).map_err(|_| ErrorCode::Parse)?;
    if !node.is_object() {
        return Err(ErrorCode::Parse);
    }

    let data = get(Some(&node), "data").and_then(|value| value.as_object());
    let normalized = requested_word.trim().to_lowercase();

    for item in items(data.and_then(|dict| dict.get("entries"))) {
        let Some(dict) = item.as_object() else {
            continue;
        };
        let headword = text_of(dict.get("entry"));
        if headword.trim().to_lowercase() != normalized {
            continue;
        }
        let explain = text_of(dict.get("explain"));
        if explain.is_empty() {
            continue;
        }
        return Ok(WordEntry {
            word: headword.trim().to_string(),
            definitions: split_lines(&explain),
            ..WordEntry::default()
        });
    }

    Err(ErrorCode::NotFound)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_modern_jsonapi_word_entry() {
        let body = r#"{
            "return-phrase": "hello",
            "ec": {
                "word": [{
                    "usphone": "həˈloʊ",
                    "ukphone": "həˈləʊ",
                    "trs": [{
                        "tr": [{
                            "l": [{ "i": ["int. 你好；喂", "n. 招呼"] }]
                        }]
                    }],
                    "wfs": [{ "wf": { "name": "复数", "value": "hellos" } }],
                    "blng_sents_part": {
                        "sentence-pair": [
                            { "sentence": "Hello, world!", "sentence-translation": "你好，世界！" }
                        ]
                    },
                    "syno": {
                        "synos": [
                            { "tran": "打招呼" },
                            { "hwds": [{ "w": "hi" }, { "w": "hey" }] }
                        ]
                    },
                    "phrs": [
                        { "phr": { "headword": "say hello", "text": "say hello", "trs": [{ "tr": [{"l": [{"i": "打招呼"}]}] }] } }
                    ]
                }]
            }
        }"#;
        let entry = parse_jsonapi(body.as_bytes(), "hello").unwrap();
        assert_eq!(entry.word, "hello");
        assert_eq!(entry.us_phone, "həˈloʊ");
        assert_eq!(entry.uk_phone, "həˈləʊ");
        assert_eq!(entry.definitions, vec!["int. 你好；喂", "n. 招呼"]);
        assert_eq!(
            entry.forms,
            vec![TextPair {
                text: "复数".into(),
                meaning: "hellos".into()
            }]
        );
        assert_eq!(entry.examples[0].text, "Hello, world!");
        assert_eq!(entry.examples[0].meaning, "你好，世界！");
        assert_eq!(entry.synonyms, vec!["打招呼", "hi, hey"]);
        assert_eq!(entry.phrases[0].text, "say hello");
        assert_eq!(entry.phrases[0].meaning, "打招呼");
    }

    #[test]
    fn parses_legacy_ce_fallback_and_root_fields() {
        let body = r#"{
            "return-phrase": {"word": "run"},
            "ce": { "word": { "trs": { "tr": { "l": { "i": "v. 跑" } } } } }
        }"#;
        let entry = parse_jsonapi(body.as_bytes(), "run").unwrap();
        assert_eq!(entry.word, "run");
        assert_eq!(entry.definitions, vec!["v. 跑"]);
    }

    #[test]
    fn jsonapi_without_definitions_is_not_found() {
        assert_eq!(
            parse_jsonapi(br#"{"return-phrase":"x"}"#, "x"),
            Err(ErrorCode::NotFound)
        );
        assert_eq!(parse_jsonapi(b"", "x"), Err(ErrorCode::Parse));
        assert_eq!(parse_jsonapi(b"[1,2]", "x"), Err(ErrorCode::Parse));
        assert_eq!(parse_jsonapi(b"{bad", "x"), Err(ErrorCode::Parse));
    }

    #[test]
    fn parses_suggest_entry_matching_word_case_insensitively() {
        let body = r#"{
            "data": {
                "entries": [
                    { "entry": "other", "explain": "别的" },
                    { "entry": "Hello", "explain": "int. 你好\r\nn. 招呼\n\n" }
                ]
            }
        }"#;
        let entry = parse_suggest(body.as_bytes(), " hello ").unwrap();
        assert_eq!(entry.word, "Hello");
        assert_eq!(entry.definitions, vec!["int. 你好", "n. 招呼"]);
        assert_eq!(
            parse_suggest(body.as_bytes(), "missing"),
            Err(ErrorCode::NotFound)
        );
        assert_eq!(parse_suggest(b"", "hello"), Err(ErrorCode::Parse));
    }
}
