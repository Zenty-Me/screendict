use std::sync::Arc;
use std::time::Instant;

use async_trait::async_trait;
use serde_json::Value;
use tokio_util::sync::CancellationToken;

use crate::core::contracts::{ErrorCode, LookupResult, SentenceProvider, TextPair};

use super::http::{
    decode_utf8, encode_component, HttpTransport, DEFAULT_CONNECT_TIMEOUT_MS,
    DEFAULT_TOTAL_TIMEOUT_MS,
};

const DEFAULT_BASE_URL: &str = "https://translate.googleapis.com";
const MAX_GET_ENCODED_LEN: usize = 1600;

pub struct GoogleTranslateProvider {
    http: Arc<HttpTransport>,
    base_url: String,
    connect_timeout_ms: u64,
    total_timeout_ms: u64,
}

struct FetchOutcome {
    error: ErrorCode,
    segments: Vec<TextPair>,
    net_ms: f64,
    decode_ms: f64,
}

impl GoogleTranslateProvider {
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
        base_url: &str,
        connect_timeout_ms: u64,
        total_timeout_ms: u64,
    ) -> Self {
        Self {
            http,
            base_url: if base_url.trim().is_empty() {
                DEFAULT_BASE_URL.to_string()
            } else {
                base_url.trim().trim_end_matches('/').to_string()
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

    async fn fetch_segments(
        &self,
        input: &str,
        target_lang: &str,
        cancel: &CancellationToken,
    ) -> FetchOutcome {
        let mut outcome = FetchOutcome {
            error: ErrorCode::None,
            segments: Vec::new(),
            net_ms: 0.0,
            decode_ms: 0.0,
        };

        // The legacy gtx client is currently throttled with HTTP 429; dict-chrome-ex returns the
        // same gtx response shape.
        let url = format!(
            "{}/translate_a/single?client=dict-chrome-ex&sl=auto&tl={}&dt=t",
            self.base_url,
            encode_component(target_lang)
        );
        let encoded_q = encode_component(input);
        let response = if encoded_q.len() <= MAX_GET_ENCODED_LEN {
            let full_url = format!("{url}&q={encoded_q}");
            self.http
                .get(
                    &full_url,
                    &[],
                    self.connect_timeout_ms.min(self.total_timeout_ms),
                    self.total_timeout_ms,
                    cancel,
                )
                .await
        } else {
            let body = format!("q={encoded_q}");
            self.http
                .post(
                    &url,
                    &[],
                    body.as_bytes(),
                    "application/x-www-form-urlencoded; charset=utf-8",
                    self.connect_timeout_ms.min(self.total_timeout_ms),
                    self.total_timeout_ms,
                    cancel,
                )
                .await
        };

        outcome.net_ms = response.net_ms;
        if response.error != ErrorCode::None {
            outcome.error = response.error;
            return outcome;
        }
        if response.body.is_empty() {
            outcome.error = ErrorCode::Parse;
            return outcome;
        }

        let decode_started = Instant::now();
        outcome.error = match parse_segments(&decode_utf8(&response.body)) {
            Ok(segments) => {
                outcome.segments = segments;
                ErrorCode::None
            }
            Err(error) => error,
        };
        outcome.decode_ms = decode_started.elapsed().as_secs_f64() * 1000.0;
        outcome
    }
}

pub(crate) fn parse_segments(json_text: &str) -> Result<Vec<TextPair>, ErrorCode> {
    let root: Value = serde_json::from_str(json_text).map_err(|_| ErrorCode::Parse)?;
    let root = root.as_array().ok_or(ErrorCode::Parse)?;
    if root.is_empty() {
        return Err(ErrorCode::Parse);
    }
    let raw_segments = root[0].as_array().ok_or(ErrorCode::Parse)?;
    if raw_segments.is_empty() {
        return Err(ErrorCode::Parse);
    }

    let mut segments = Vec::with_capacity(raw_segments.len());
    for item in raw_segments {
        let Some(seg) = item.as_array() else {
            continue;
        };
        if seg.len() < 2 {
            continue;
        }
        let tgt = seg[0].as_str();
        let src = seg[1].as_str();
        if tgt.unwrap_or("").is_empty() && src.unwrap_or("").is_empty() {
            continue;
        }
        segments.push(TextPair {
            text: src.unwrap_or("").to_string(),
            meaning: tgt.unwrap_or("").to_string(),
        });
    }
    if segments.is_empty() {
        return Err(ErrorCode::Parse);
    }
    Ok(segments)
}

fn flush_paragraph(pairs: &mut Vec<TextPair>, cur_src: &mut String, cur_tgt: &mut String) {
    let src = cur_src.trim().to_string();
    let tgt = cur_tgt.trim().to_string();
    cur_src.clear();
    cur_tgt.clear();
    if src.is_empty() && tgt.is_empty() {
        return;
    }
    pairs.push(TextPair {
        text: src,
        meaning: tgt,
    });
}

pub(crate) fn build_paragraph_pairs(input: &str, segments: &[TextPair]) -> Vec<TextPair> {
    if !input.contains('\n') {
        let mut src_all = String::new();
        let mut tgt_all = String::new();
        for segment in segments {
            src_all.push_str(&segment.text);
            tgt_all.push_str(&segment.meaning);
        }
        return vec![TextPair {
            text: src_all.trim().to_string(),
            meaning: tgt_all.trim().to_string(),
        }];
    }

    let mut pairs: Vec<TextPair> = Vec::new();
    let mut cur_src = String::new();
    let mut cur_tgt = String::new();

    for segment in segments {
        let s = segment.text.replace("\r\n", "\n").replace('\r', "\n");
        let t = segment.meaning.replace("\r\n", "\n").replace('\r', "\n");
        let s_parts: Vec<&str> = s.split('\n').collect();
        let t_parts: Vec<&str> = t.split('\n').collect();

        if s_parts.len() == 1 && t_parts.len() == 1 {
            cur_src.push_str(&s);
            cur_tgt.push_str(&t);
            continue;
        }

        if s_parts.len() == t_parts.len() {
            for p in 0..s_parts.len() {
                cur_src.push_str(s_parts[p]);
                cur_tgt.push_str(t_parts[p]);
                if p + 1 < s_parts.len() {
                    flush_paragraph(&mut pairs, &mut cur_src, &mut cur_tgt);
                }
            }
        } else {
            cur_src.push_str(&s.replace('\n', " "));
            cur_tgt.push_str(&t.replace('\n', " "));
            if s.ends_with('\n') {
                flush_paragraph(&mut pairs, &mut cur_src, &mut cur_tgt);
            }
        }
    }

    flush_paragraph(&mut pairs, &mut cur_src, &mut cur_tgt);
    pairs
}

pub(crate) fn contains_cjk(text: &str) -> bool {
    text.chars()
        .any(|c| matches!(c, '\u{4E00}'..='\u{9FFF}' | '\u{3400}'..='\u{4DBF}'))
}

#[async_trait]
impl SentenceProvider for GoogleTranslateProvider {
    fn cache_id(&self) -> &str {
        "google"
    }

    fn total_budget_ms(&self) -> u64 {
        self.total_timeout_ms
    }

    async fn translate(&self, text: &str, cancel: CancellationToken) -> LookupResult<String> {
        let input = text.trim();
        if input.is_empty() {
            return LookupResult::err(ErrorCode::Parse, 0.0, 0.0);
        }
        let target_lang = if contains_cjk(input) { "en" } else { "zh-CN" };
        let fetch = self.fetch_segments(input, target_lang, &cancel).await;
        if fetch.error != ErrorCode::None {
            return LookupResult::err(fetch.error, fetch.net_ms, fetch.decode_ms);
        }

        let mut joined = String::new();
        for segment in &fetch.segments {
            joined.push_str(&segment.meaning);
        }
        let joined = joined.trim().to_string();
        if joined.is_empty() {
            return LookupResult::err(ErrorCode::Parse, fetch.net_ms, fetch.decode_ms);
        }
        LookupResult::ok(joined, "google", fetch.net_ms, fetch.decode_ms)
    }

    async fn translate_to_chinese_paragraphs(
        &self,
        text: &str,
        cancel: CancellationToken,
    ) -> LookupResult<Vec<TextPair>> {
        let input = text.trim();
        if input.is_empty() {
            return LookupResult::err(ErrorCode::Parse, 0.0, 0.0);
        }
        let fetch = self.fetch_segments(input, "zh-CN", &cancel).await;
        if fetch.error != ErrorCode::None {
            return LookupResult::err(fetch.error, fetch.net_ms, fetch.decode_ms);
        }

        let pairs = build_paragraph_pairs(input, &fetch.segments);
        if pairs.is_empty() {
            return LookupResult::err(ErrorCode::Parse, fetch.net_ms, fetch.decode_ms);
        }
        LookupResult::ok(pairs, "google", fetch.net_ms, fetch.decode_ms)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn pair(text: &str, meaning: &str) -> TextPair {
        TextPair {
            text: text.to_string(),
            meaning: meaning.to_string(),
        }
    }

    #[test]
    fn parses_gtx_samples() {
        let json = r#"[[["你好","Hello",null,null,10],["世界","world",null,null,10]],null,"en"]"#;
        let segments = parse_segments(json).unwrap();
        assert_eq!(segments.len(), 2);
        assert_eq!(segments[0], pair("Hello", "你好"));
        assert_eq!(segments[1], pair("world", "世界"));
    }

    #[test]
    fn rejects_invalid_or_empty_json() {
        assert_eq!(parse_segments("not json").unwrap_err(), ErrorCode::Parse);
        assert_eq!(parse_segments("[]").unwrap_err(), ErrorCode::Parse);
        assert_eq!(parse_segments(r#"[[]]"#).unwrap_err(), ErrorCode::Parse);
        assert_eq!(parse_segments(r#"[[["",""]]]"#).unwrap_err(), ErrorCode::Parse);
        assert_eq!(
            parse_segments(r#"[[[null,null]]]"#).unwrap_err(),
            ErrorCode::Parse
        );
    }

    #[test]
    fn single_line_input_recombines_all_segments() {
        let segments = vec![pair("Hello", "你好"), pair("world", "世界")];
        let pairs = build_paragraph_pairs("Hello world", &segments);
        assert_eq!(pairs, vec![pair("Helloworld", "你好世界")]);
    }

    #[test]
    fn matched_newlines_split_paragraphs() {
        let segments = vec![pair("Line one\nLine two", "第一行\n第二行")];
        let pairs = build_paragraph_pairs("Line one\nLine two", &segments);
        assert_eq!(
            pairs,
            vec![pair("Line one", "第一行"), pair("Line two", "第二行")]
        );
    }

    #[test]
    fn mismatched_newlines_join_segment_and_flush_on_trailing_newline() {
        let segments = vec![
            pair("One\ntwo\n", "一 二 "),
            pair("three", "三"),
        ];
        let pairs = build_paragraph_pairs("One\ntwo\nthree", &segments);
        assert_eq!(pairs, vec![pair("One two", "一 二"), pair("three", "三")]);
    }

    #[test]
    fn cjk_detection() {
        assert!(contains_cjk("你好"));
        assert!(!contains_cjk("hello"));
    }
}
