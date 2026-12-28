use std::sync::{Arc, OnceLock};
use std::time::Instant;

use async_trait::async_trait;
use regex::Regex;
use serde_json::{json, Value};
use tokio_util::sync::CancellationToken;
use url::Url;

use crate::core::contracts::{
    ErrorCode, LookupResult, OpenAiTestResult, SentenceProvider, TextPair,
};

use super::google_translate::contains_cjk;
use super::http::{decode_utf8, is_loopback_url, sha256_hex, HttpTransport};

pub const DEFAULT_TIMEOUT_MS: u64 = 15_000;
pub const MIN_TIMEOUT_MS: u64 = 4_000;
pub const MAX_TIMEOUT_MS: u64 = 60_000;
const CONNECT_TIMEOUT_MS: u64 = 4_000;

const TRANSLATE_TO_EN_PROMPT: &str =
    "You are a concise translator. Translate the user text into natural English. Output only the translation.";
const TRANSLATE_TO_ZH_PROMPT: &str =
    "You are a concise translator. Translate the user text into natural Simplified Chinese. Output only the translation.";
const SINGLE_BLOCK_PROMPT: &str =
    "You are a concise translator. Translate the user text into natural Simplified Chinese. Output only the translation with no explanation.";
const BATCH_BLOCKS_PROMPT: &str =
    "You are a concise translator. The user sends a JSON array of text blocks. Translate each block into natural Simplified Chinese. Return ONLY a valid JSON array of strings with the exact same length and order. Do not merge or split items. Do not add markdown fences or commentary.";

pub struct OpenAiSentenceProvider {
    http: Arc<HttpTransport>,
    endpoint: String,
    api_key: String,
    model: String,
    connect_timeout_ms: u64,
    total_timeout_ms: u64,
    cache_id: String,
}

struct ChatOutcome {
    error: ErrorCode,
    content: String,
    net_ms: f64,
    decode_ms: f64,
}

impl OpenAiSentenceProvider {
    pub fn new(
        http: Arc<HttpTransport>,
        base_url: &str,
        api_key: &str,
        model: &str,
        total_timeout_ms: i64,
    ) -> Self {
        let endpoint = normalize_endpoint(base_url);
        let api_key = api_key.trim().to_string();
        let model = model.trim().to_string();
        let total_timeout_ms = clamp_timeout(total_timeout_ms);
        let cache_id = format!(
            "openai:{}",
            &sha256_hex(&format!("{endpoint}|{model}"))[..12]
        );
        Self {
            http,
            endpoint,
            api_key,
            model,
            connect_timeout_ms: CONNECT_TIMEOUT_MS.min(total_timeout_ms),
            total_timeout_ms,
            cache_id,
        }
    }

    fn is_configured(&self) -> bool {
        validate_config(&self.endpoint, &self.api_key, &self.model).is_ok()
    }

    async fn call_chat(
        &self,
        system_prompt: &str,
        user_prompt: &str,
        cancel: &CancellationToken,
    ) -> ChatOutcome {
        let mut outcome = ChatOutcome {
            error: ErrorCode::None,
            content: String::new(),
            net_ms: 0.0,
            decode_ms: 0.0,
        };

        let body = json!({
            "model": self.model,
            "temperature": 0.1,
            "messages": [
                { "role": "system", "content": system_prompt },
                { "role": "user", "content": user_prompt }
            ]
        })
        .to_string();

        let auth = if self.api_key.is_empty() {
            String::new()
        } else {
            format!("Bearer {}", self.api_key)
        };
        let mut headers: Vec<(&str, &str)> = Vec::new();
        if !auth.is_empty() {
            headers.push(("Authorization", auth.as_str()));
        }

        let response = self
            .http
            .post(
                &self.endpoint,
                &headers,
                body.as_bytes(),
                "application/json; charset=utf-8",
                self.connect_timeout_ms.min(self.total_timeout_ms),
                self.total_timeout_ms,
                cancel,
            )
            .await;

        outcome.net_ms = response.net_ms;
        if response.error != ErrorCode::None {
            outcome.error = classify_chat_error(response.status, response.error);
            return outcome;
        }
        if response.body.is_empty() {
            outcome.error = ErrorCode::Parse;
            return outcome;
        }

        let decode_started = Instant::now();
        outcome.error = decode_chat_content(&response.body, &mut outcome.content);
        outcome.decode_ms = decode_started.elapsed().as_secs_f64() * 1000.0;
        outcome
    }
}

fn decode_chat_content(body: &[u8], content: &mut String) -> ErrorCode {
    let Ok(root) = serde_json::from_str::<Value>(&decode_utf8(body)) else {
        return ErrorCode::Parse;
    };
    let Some(choices) = root.get("choices").and_then(|v| v.as_array()) else {
        return ErrorCode::Parse;
    };
    let Some(first) = choices.first() else {
        return ErrorCode::Parse;
    };
    let Some(raw) = first
        .get("message")
        .and_then(|v| v.get("content"))
        .and_then(|v| v.as_str())
    else {
        return ErrorCode::Parse;
    };
    if raw.trim().is_empty() {
        return ErrorCode::Parse;
    }
    let cleaned = strip_think(raw).trim().to_string();
    if cleaned.is_empty() {
        return ErrorCode::Parse;
    }
    *content = cleaned;
    ErrorCode::None
}

fn think_regex() -> &'static Regex {
    static THINK: OnceLock<Regex> = OnceLock::new();
    THINK.get_or_init(|| Regex::new(r"(?is)<think>.*?</think>").expect("valid think regex"))
}

pub(crate) fn strip_think(text: &str) -> String {
    think_regex().replace_all(text, "").into_owned()
}

pub(crate) fn clamp_timeout(timeout_ms: i64) -> u64 {
    if timeout_ms <= 0 {
        DEFAULT_TIMEOUT_MS
    } else if (timeout_ms as u64) < MIN_TIMEOUT_MS {
        MIN_TIMEOUT_MS
    } else if (timeout_ms as u64) > MAX_TIMEOUT_MS {
        MAX_TIMEOUT_MS
    } else {
        timeout_ms as u64
    }
}

pub(crate) fn normalize_endpoint(base_url: &str) -> String {
    let trimmed = base_url.trim().trim_end_matches('/');
    if trimmed.is_empty() {
        return String::new();
    }
    if trimmed.to_ascii_lowercase().ends_with("/chat/completions") {
        trimmed.to_string()
    } else {
        format!("{trimmed}/chat/completions")
    }
}

fn classify_chat_error(status: u16, error: ErrorCode) -> ErrorCode {
    if matches!(status, 401 | 403) {
        ErrorCode::AuthFailed
    } else {
        error
    }
}

pub(crate) fn validate_config(base_url: &str, api_key: &str, model: &str) -> Result<(), String> {
    let endpoint = normalize_endpoint(base_url);
    if endpoint.is_empty() || model.trim().is_empty() {
        return Err("翻译配置无效，请在设置中检查接口地址与模型名".to_string());
    }
    let parsed = Url::parse(&endpoint)
        .map_err(|_| "翻译接口地址格式无效，请检查设置中的接口地址".to_string())?;
    if !matches!(parsed.scheme(), "http" | "https") || parsed.host_str().is_none() {
        return Err("翻译接口地址格式无效，请检查设置中的接口地址".to_string());
    }
    let loopback = is_loopback_url(&endpoint);
    if parsed.scheme() == "http" && !loopback {
        return Err("远程 OpenAI 接口必须使用 HTTPS，仅本机回环地址允许 HTTP".to_string());
    }
    if api_key.trim().is_empty() && !loopback {
        return Err(ErrorCode::ConfigInvalid.user_message_zh().to_string());
    }
    Ok(())
}

fn split_non_empty_lines(text: &str) -> Vec<String> {
    text.replace("\r\n", "\n")
        .replace('\r', "\n")
        .split('\n')
        .map(|line| line.trim().to_string())
        .filter(|line| !line.is_empty())
        .collect()
}

pub(crate) fn try_parse_json_string_array(
    raw: &str,
    expected_count: usize,
) -> Option<Vec<String>> {
    if raw.trim().is_empty() {
        return None;
    }
    let mut text = raw.trim().to_string();
    if text.starts_with("```") {
        let first_nl = text.find('\n');
        let last_fence = text.rfind("```");
        if let (Some(first_nl), Some(last_fence)) = (first_nl, last_fence) {
            if first_nl > 0 && last_fence > first_nl {
                text = text[first_nl + 1..last_fence].trim().to_string();
            }
        }
    }

    let start = text.find('[')?;
    let end = text.rfind(']')?;
    if end <= start {
        return None;
    }
    let slice = &text[start..=end];
    let parsed: Value = serde_json::from_str(slice).ok()?;
    let array = parsed.as_array()?;
    if array.len() != expected_count {
        return None;
    }
    let mut result = Vec::with_capacity(expected_count);
    for item in array {
        let text = match item {
            Value::Null => String::new(),
            Value::String(value) => value.trim().to_string(),
            other => other.to_string().trim().to_string(),
        };
        if text.is_empty() {
            return None;
        }
        result.push(text);
    }
    Some(result)
}

#[async_trait]
impl SentenceProvider for OpenAiSentenceProvider {
    fn cache_id(&self) -> &str {
        &self.cache_id
    }

    fn total_budget_ms(&self) -> u64 {
        self.total_timeout_ms
    }

    async fn translate(&self, text: &str, cancel: CancellationToken) -> LookupResult<String> {
        let input = text.trim();
        if input.is_empty() {
            return LookupResult::err(ErrorCode::Parse, 0.0, 0.0);
        }
        if !self.is_configured() {
            return LookupResult::err(ErrorCode::ConfigInvalid, 0.0, 0.0);
        }

        let system_prompt = if contains_cjk(input) {
            TRANSLATE_TO_EN_PROMPT
        } else {
            TRANSLATE_TO_ZH_PROMPT
        };
        let chat = self.call_chat(system_prompt, input, &cancel).await;
        if chat.error != ErrorCode::None {
            return LookupResult::err(chat.error, chat.net_ms, chat.decode_ms);
        }
        let translated = chat.content.trim().to_string();
        if translated.is_empty() {
            return LookupResult::err(ErrorCode::Parse, chat.net_ms, chat.decode_ms);
        }
        LookupResult::ok(translated, "openai", chat.net_ms, chat.decode_ms)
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
        if !self.is_configured() {
            return LookupResult::err(ErrorCode::ConfigInvalid, 0.0, 0.0);
        }

        let blocks = split_non_empty_lines(input);
        if blocks.is_empty() {
            return LookupResult::err(ErrorCode::Parse, 0.0, 0.0);
        }

        if blocks.len() == 1 {
            let single = self
                .call_chat(SINGLE_BLOCK_PROMPT, &blocks[0], &cancel)
                .await;
            if single.error != ErrorCode::None {
                return LookupResult::err(single.error, single.net_ms, single.decode_ms);
            }
            let meaning = single.content.trim().to_string();
            if meaning.is_empty() {
                return LookupResult::err(ErrorCode::Parse, single.net_ms, single.decode_ms);
            }
            return LookupResult::ok(
                vec![TextPair {
                    text: blocks[0].clone(),
                    meaning,
                }],
                "openai",
                single.net_ms,
                single.decode_ms,
            );
        }

        let payload = serde_json::to_string(&blocks).expect("string array serializes");
        let batch = self
            .call_chat(BATCH_BLOCKS_PROMPT, &payload, &cancel)
            .await;
        if batch.error != ErrorCode::None {
            return LookupResult::err(batch.error, batch.net_ms, batch.decode_ms);
        }
        let Some(translated) = try_parse_json_string_array(&batch.content, blocks.len()) else {
            return LookupResult::err(ErrorCode::Parse, batch.net_ms, batch.decode_ms);
        };
        let pairs = blocks
            .into_iter()
            .zip(translated)
            .map(|(text, meaning)| TextPair { text, meaning })
            .collect();
        LookupResult::ok(pairs, "openai", batch.net_ms, batch.decode_ms)
    }
}

pub async fn test_connection(
    http: Arc<HttpTransport>,
    base_url: &str,
    api_key: &str,
    model: &str,
    timeout_ms: i64,
) -> OpenAiTestResult {
    let started = Instant::now();
    if let Err(message) = validate_config(base_url, api_key, model) {
        return OpenAiTestResult {
            ok: false,
            translation: String::new(),
            error_message: message,
            elapsed_ms: started.elapsed().as_secs_f64() * 1000.0,
        };
    }
    let provider = OpenAiSentenceProvider::new(http, base_url, api_key, model, timeout_ms);
    let result = provider
        .translate("Hello", CancellationToken::new())
        .await;
    let elapsed_ms = started.elapsed().as_secs_f64() * 1000.0;
    if result.error == ErrorCode::None {
        OpenAiTestResult {
            ok: true,
            translation: result.value.unwrap_or_default(),
            error_message: String::new(),
            elapsed_ms,
        }
    } else {
        OpenAiTestResult {
            ok: false,
            translation: String::new(),
            error_message: result.error.user_message_zh().to_string(),
            elapsed_ms,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn strips_think_tags_case_insensitively() {
        assert_eq!(strip_think("你好"), "你好");
        assert_eq!(
            strip_think("<think>Let me think...</think>\n你好"),
            "\n你好"
        );
        assert_eq!(
            strip_think("A<THINK>hidden\nlines</think>B"),
            "AB"
        );
        assert_eq!(
            strip_think("<think>one</think>mid<Think>two</Think>end"),
            "midend"
        );
    }

    #[test]
    fn parses_plain_and_fenced_json_arrays() {
        let parsed = try_parse_json_string_array(r#"["一","二"]"#, 2).unwrap();
        assert_eq!(parsed, vec!["一".to_string(), "二".to_string()]);

        let fenced = "```json\n[\"一\", \"二\"]\n```";
        let parsed = try_parse_json_string_array(fenced, 2).unwrap();
        assert_eq!(parsed, vec!["一".to_string(), "二".to_string()]);

        let noisy = "Here you go: [\"a\", \"b\"] done.";
        let parsed = try_parse_json_string_array(noisy, 2).unwrap();
        assert_eq!(parsed, vec!["a".to_string(), "b".to_string()]);

        let trimmed = try_parse_json_string_array(r#"[" a ", " b"]"#, 2).unwrap();
        assert_eq!(trimmed, vec!["a".to_string(), "b".to_string()]);
    }

    #[test]
    fn rejects_bad_arrays() {
        assert_eq!(try_parse_json_string_array("", 1), None);
        assert_eq!(try_parse_json_string_array("not json", 1), None);
        assert_eq!(try_parse_json_string_array(r#"["a"]"#, 2), None);
        assert_eq!(try_parse_json_string_array(r#"["a", ""]"#, 2), None);
        assert_eq!(try_parse_json_string_array(r#"["a", null]"#, 2), None);
        assert_eq!(try_parse_json_string_array("[]", 1), None);
        // `]` before `[` is not a valid array slice.
        assert_eq!(try_parse_json_string_array("]a[", 1), None);
    }

    #[test]
    fn clamps_timeout() {
        assert_eq!(clamp_timeout(0), DEFAULT_TIMEOUT_MS);
        assert_eq!(clamp_timeout(-5), DEFAULT_TIMEOUT_MS);
        assert_eq!(clamp_timeout(1000), MIN_TIMEOUT_MS);
        assert_eq!(clamp_timeout(15000), 15000);
        assert_eq!(clamp_timeout(999999), MAX_TIMEOUT_MS);
    }

    #[test]
    fn normalizes_endpoint() {
        assert_eq!(normalize_endpoint(""), "");
        assert_eq!(normalize_endpoint("   "), "");
        assert_eq!(
            normalize_endpoint("https://api.openai.com/v1"),
            "https://api.openai.com/v1/chat/completions"
        );
        assert_eq!(
            normalize_endpoint("https://api.openai.com/v1/"),
            "https://api.openai.com/v1/chat/completions"
        );
        assert_eq!(
            normalize_endpoint("https://api.openai.com/v1/chat/completions"),
            "https://api.openai.com/v1/chat/completions"
        );
        assert_eq!(
            normalize_endpoint("http://localhost:11434/v1/chat/completions/"),
            "http://localhost:11434/v1/chat/completions"
        );
    }

    #[test]
    fn config_validation_requires_key_only_for_remote_endpoints() {
        let http = Arc::new(HttpTransport::new());

        let local = OpenAiSentenceProvider::new(
            http.clone(),
            "http://localhost:11434/v1",
            "",
            "qwen",
            15000,
        );
        assert!(local.is_configured());

        let local_ip =
            OpenAiSentenceProvider::new(http.clone(), "http://127.0.0.1:8080/v1", "", "m", 15000);
        assert!(local_ip.is_configured());

        let local_v6 =
            OpenAiSentenceProvider::new(http.clone(), "http://[::1]:8080/v1", "", "m", 15000);
        assert!(local_v6.is_configured());

        let remote =
            OpenAiSentenceProvider::new(http.clone(), "https://api.example.com/v1", "", "m", 15000);
        assert!(!remote.is_configured());

        let remote_https = OpenAiSentenceProvider::new(
            http.clone(),
            "https://api.example.com/v1",
            "k",
            "m",
            15000,
        );
        assert!(remote_https.is_configured());

        let remote_http = OpenAiSentenceProvider::new(
            http,
            "http://api.example.com/v1",
            "k",
            "m",
            15000,
        );
        assert!(!remote_http.is_configured());
        let err = validate_config("http://api.example.com/v1", "k", "m").unwrap_err();
        assert!(err.contains("HTTPS"), "{err}");
        assert!(validate_config("http://localhost:11434/v1", "", "qwen").is_ok());
        assert!(validate_config("https://api.example.com/v1", "k", "m").is_ok());
    }

    #[test]
    fn maps_openai_auth_statuses_to_auth_failed() {
        assert_eq!(
            classify_chat_error(401, ErrorCode::RateLimited),
            ErrorCode::AuthFailed
        );
        assert_eq!(
            classify_chat_error(403, ErrorCode::RateLimited),
            ErrorCode::AuthFailed
        );
        assert_eq!(
            classify_chat_error(429, ErrorCode::RateLimited),
            ErrorCode::RateLimited
        );
        assert_eq!(classify_chat_error(503, ErrorCode::Network), ErrorCode::Network);
    }

    #[tokio::test]
    async fn remote_without_key_fails_config_validation_before_any_request() {
        let http = Arc::new(HttpTransport::new());
        let provider = OpenAiSentenceProvider::new(
            http.clone(),
            "https://api.example.com/v1",
            "",
            "m",
            15000,
        );
        let result = provider.translate("hello", CancellationToken::new()).await;
        assert_eq!(result.error, ErrorCode::ConfigInvalid);
        assert_eq!(result.value, None);
        assert_eq!(result.net_ms, 0.0);

        let paragraphs = provider
            .translate_to_chinese_paragraphs("a\nb", CancellationToken::new())
            .await;
        assert_eq!(paragraphs.error, ErrorCode::ConfigInvalid);
    }

    #[test]
    fn cache_id_and_budget_depend_on_settings() {
        let http = Arc::new(HttpTransport::new());
        let a = OpenAiSentenceProvider::new(
            http.clone(),
            "https://api.example.com/v1",
            "k",
            "m1",
            1000,
        );
        let b = OpenAiSentenceProvider::new(
            http.clone(),
            "https://api.example.com/v1",
            "k",
            "m2",
            1000,
        );
        let c = OpenAiSentenceProvider::new(
            http,
            "https://other.example.com/v1",
            "k",
            "m1",
            4500,
        );
        assert_eq!(a.total_budget_ms(), MIN_TIMEOUT_MS);
        assert_eq!(c.total_budget_ms(), 4500);
        assert_ne!(a.cache_id(), b.cache_id());
        assert_ne!(a.cache_id(), c.cache_id());
        assert!(a.cache_id().starts_with("openai:"));
        assert_eq!(a.cache_id().len(), "openai:".len() + 12);
    }

    #[test]
    fn decodes_chat_content_and_strips_think() {
        let body = br#"{"choices":[{"message":{"content":"<think>why</think>\n\u4f60\u597d"}}]}"#;
        let mut content = String::new();
        assert_eq!(decode_chat_content(body, &mut content), ErrorCode::None);
        assert_eq!(content, "你好");

        let mut content = String::new();
        assert_eq!(
            decode_chat_content(br#"{"choices":[{"message":{"content":"<think>only</think>"}}]}"#, &mut content),
            ErrorCode::Parse
        );
        assert_eq!(
            decode_chat_content(br#"{"choices":[]}"#, &mut content),
            ErrorCode::Parse
        );
        assert_eq!(decode_chat_content(b"not json", &mut content), ErrorCode::Parse);
    }

    #[tokio::test]
    async fn test_connection_reports_config_error_without_network() {
        let http = Arc::new(HttpTransport::new());
        let result = test_connection(
            http.clone(),
            "https://api.example.com/v1",
            "",
            "m",
            15000,
        )
        .await;
        assert!(!result.ok);
        assert_eq!(result.translation, "");
        assert!(!result.error_message.is_empty());
        assert!(result.elapsed_ms >= 0.0);

        let remote_http = test_connection(
            http,
            "http://api.example.com/v1",
            "k",
            "m",
            15000,
        )
        .await;
        assert!(!remote_http.ok);
        assert!(remote_http.error_message.contains("HTTPS"), "{}", remote_http.error_message);
    }
}
