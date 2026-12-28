use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use aes::cipher::{block_padding::Pkcs7, BlockDecryptMut, KeyIvInit};
use async_trait::async_trait;
use base64::engine::general_purpose::STANDARD;
use base64::Engine;
use serde_json::Value;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

use crate::core::contracts::{
    ErrorCode, LookupResult, SentenceProvider, TextPair,
};

use super::http::{
    decode_utf8, encode_component, md5_hex, md5_raw, HttpTransport, BROWSER_USER_AGENT,
    DEFAULT_CONNECT_TIMEOUT_MS, DEFAULT_TOTAL_TIMEOUT_MS,
};
use super::youdao_word::{get, items, text_of};

const DEFAULT_BASE_URL: &str = "https://dict.youdao.com";
const CLIENT_NAME: &str = "fanyideskweb";
const PRODUCT_NAME: &str = "webfanyi";
const KEY_ID: &str = "webfanyi";
const STATIC_KEY: &str = "asdjnjfenknafdfsdfsd";
const KEY_TTL: Duration = Duration::from_secs(60 * 60);

pub type GetUserId = Box<dyn Fn() -> String + Send + Sync>;
pub type SetUserId = Box<dyn Fn(String) + Send + Sync>;

#[derive(Debug, Clone)]
struct KeyData {
    aes_key: String,
    aes_iv: String,
    secret_key: String,
    fetched_at: Instant,
}

impl KeyData {
    fn is_fresh(&self) -> bool {
        self.fetched_at.elapsed() < KEY_TTL
    }
}

#[derive(Default)]
struct KeyFetch {
    key: Option<KeyData>,
    error: ErrorCode,
    net_ms: f64,
    decode_ms: f64,
}

#[derive(Default)]
struct DecodeOutcome {
    success: bool,
    rate_limited: bool,
    text: String,
    pairs: Vec<TextPair>,
}

struct PostOutcome {
    error: ErrorCode,
    success: bool,
    rate_limited: bool,
    text: String,
    pairs: Vec<TextPair>,
    net_ms: f64,
    decode_ms: f64,
}

impl Default for PostOutcome {
    fn default() -> Self {
        Self {
            error: ErrorCode::None,
            success: false,
            rate_limited: false,
            text: String::new(),
            pairs: Vec::new(),
            net_ms: 0.0,
            decode_ms: 0.0,
        }
    }
}

pub struct YoudaoSentenceProvider {
    http: Arc<HttpTransport>,
    get_user_id: Option<GetUserId>,
    set_user_id: Option<SetUserId>,
    base_url: String,
    connect_timeout_ms: u64,
    total_timeout_ms: u64,
    key_cache: Mutex<Option<KeyData>>,
    key_gate: tokio::sync::Mutex<()>,
    user_id: Mutex<String>,
    ncoo: Mutex<String>,
}

impl YoudaoSentenceProvider {
    pub fn new(
        http: Arc<HttpTransport>,
        get_user_id: Option<GetUserId>,
        set_user_id: Option<SetUserId>,
    ) -> Self {
        Self::with_config(
            http,
            get_user_id,
            set_user_id,
            DEFAULT_BASE_URL,
            DEFAULT_CONNECT_TIMEOUT_MS,
            DEFAULT_TOTAL_TIMEOUT_MS,
        )
    }

    pub fn with_config(
        http: Arc<HttpTransport>,
        get_user_id: Option<GetUserId>,
        set_user_id: Option<SetUserId>,
        base_url: &str,
        connect_timeout_ms: u64,
        total_timeout_ms: u64,
    ) -> Self {
        Self {
            http,
            get_user_id,
            set_user_id,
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
            key_cache: Mutex::new(None),
            key_gate: tokio::sync::Mutex::new(()),
            user_id: Mutex::new(String::new()),
            ncoo: Mutex::new(String::new()),
        }
    }

    fn invalidate_key_cache(&self) {
        *self.key_cache.lock().unwrap() = None;
    }

    fn remaining_ms(&self, started: Instant) -> u64 {
        self.total_timeout_ms
            .saturating_sub(started.elapsed().as_millis() as u64)
    }

    async fn ensure_key(&self, started: Instant, cancel: &CancellationToken) -> KeyFetch {
        if let Some(key) = self.key_cache.lock().unwrap().clone() {
            if key.is_fresh() {
                return KeyFetch {
                    key: Some(key),
                    error: ErrorCode::None,
                    net_ms: 0.0,
                    decode_ms: 0.0,
                };
            }
        }

        let wait_left = self.remaining_ms(started);
        if wait_left == 0 {
            return KeyFetch {
                error: ErrorCode::Timeout,
                ..Default::default()
            };
        }

        let _gate = tokio::select! {
            _ = cancel.cancelled() => {
                return KeyFetch { error: ErrorCode::Timeout, ..Default::default() };
            }
            _ = tokio::time::sleep(Duration::from_millis(wait_left)) => {
                return KeyFetch { error: ErrorCode::Timeout, ..Default::default() };
            }
            guard = self.key_gate.lock() => guard,
        };

        if let Some(key) = self.key_cache.lock().unwrap().clone() {
            if key.is_fresh() {
                return KeyFetch {
                    key: Some(key),
                    error: ErrorCode::None,
                    net_ms: 0.0,
                    decode_ms: 0.0,
                };
            }
        }

        let left = self.remaining_ms(started);
        if left == 0 {
            return KeyFetch {
                error: ErrorCode::Timeout,
                ..Default::default()
            };
        }
        self.fetch_key(left, cancel).await
    }

    async fn fetch_key(&self, remaining_ms: u64, cancel: &CancellationToken) -> KeyFetch {
        let mut fetch = KeyFetch::default();
        let mystic_time = chrono::Utc::now().timestamp_millis().to_string();
        let sign = md5_hex(&format!(
            "client={CLIENT_NAME}&mysticTime={mystic_time}&product={PRODUCT_NAME}&key={STATIC_KEY}"
        ));
        let url = format!(
            "{}/webtranslate/key?keyid={KEY_ID}-key-getter&sign={sign}&client={CLIENT_NAME}\
&product={PRODUCT_NAME}&appVersion=1.0.0&vendor=web&pointParam=client,mysticTime,product\
&mysticTime={mystic_time}&keyfrom=fanyi.web&mid=1&screen=1&model=1&network=wifi&abtest=0&yduuid=abcdefg",
            self.base_url
        );
        let headers = build_headers();
        let response = self
            .http
            .get(
                &url,
                &headers,
                self.connect_timeout_ms.min(remaining_ms),
                remaining_ms,
                cancel,
            )
            .await;

        fetch.net_ms = response.net_ms;
        fetch.error = response.error;
        if fetch.error != ErrorCode::None {
            return fetch;
        }

        let decode_started = Instant::now();
        let key = parse_key_payload(&response.body);
        fetch.decode_ms = decode_started.elapsed().as_secs_f64() * 1000.0;

        let Some(key) = key else {
            fetch.error = ErrorCode::KeyPoisoned;
            return fetch;
        };

        *self.key_cache.lock().unwrap() = Some(key.clone());
        fetch.key = Some(key);
        fetch.error = ErrorCode::None;
        fetch
    }

    fn ensure_user_id(&self) -> String {
        let cached = self.user_id.lock().unwrap().clone();
        if !cached.is_empty() {
            return cached;
        }

        let from_callback = self
            .get_user_id
            .as_ref()
            .map(|cb| cb())
            .unwrap_or_default();
        let user_id = if from_callback.trim().is_empty() {
            generate_user_id()
        } else {
            from_callback.trim().to_string()
        };

        if let Some(set) = &self.set_user_id {
            set(user_id.clone());
        }
        *self.user_id.lock().unwrap() = user_id.clone();
        user_id
    }

    fn ncoo(&self) -> String {
        let cached = self.ncoo.lock().unwrap().clone();
        if !cached.is_empty() {
            return cached;
        }
        let value = generate_ncoo();
        *self.ncoo.lock().unwrap() = value.clone();
        value
    }

    async fn translate_core(
        &self,
        text: &str,
        to: &str,
        keep_empty_slots: bool,
        cancel: &CancellationToken,
    ) -> PostOutcome {
        let mut outcome = PostOutcome::default();
        let input = text.trim();
        if input.is_empty() {
            outcome.error = ErrorCode::Parse;
            return outcome;
        }

        let started = Instant::now();
        let mut net_ms = 0.0;
        let mut decode_ms = 0.0;
        let user_id = self.ensure_user_id();
        let mut refreshed = false;

        loop {
            if self.remaining_ms(started) == 0 {
                outcome.error = ErrorCode::Timeout;
                break;
            }

            let key_fetch = self.ensure_key(started, cancel).await;
            net_ms += key_fetch.net_ms;
            decode_ms += key_fetch.decode_ms;
            let Some(key) = key_fetch.key else {
                outcome.error = key_fetch.error;
                break;
            };

            let remaining = self.remaining_ms(started);
            if remaining == 0 {
                outcome.error = ErrorCode::Timeout;
                break;
            }

            let post = self
                .post(input, to, &key, &user_id, remaining, keep_empty_slots, cancel)
                .await;
            net_ms += post.net_ms;
            decode_ms += post.decode_ms;

            if post.error != ErrorCode::None {
                outcome.error = post.error;
                break;
            }
            if post.success {
                outcome.success = true;
                outcome.text = post.text;
                outcome.pairs = post.pairs;
                break;
            }
            if post.rate_limited {
                outcome.error = ErrorCode::RateLimited;
                break;
            }

            // Poisoned key: drop it and refresh once inside the same budget.
            self.invalidate_key_cache();
            if refreshed {
                outcome.error = ErrorCode::KeyPoisoned;
                break;
            }
            refreshed = true;
        }

        outcome.net_ms = net_ms;
        outcome.decode_ms = decode_ms;
        outcome
    }

    #[allow(clippy::too_many_arguments)]
    async fn post(
        &self,
        input: &str,
        to: &str,
        key: &KeyData,
        user_id: &str,
        remaining_ms: u64,
        keep_empty_slots: bool,
        cancel: &CancellationToken,
    ) -> PostOutcome {
        let mut outcome = PostOutcome::default();
        let mystic_time = chrono::Utc::now().timestamp_millis().to_string();
        let sign = md5_hex(&format!(
            "client={CLIENT_NAME}&mysticTime={mystic_time}&product={PRODUCT_NAME}&key={}",
            key.secret_key
        ));
        let form = format!(
            "i={}&from=auto&to={to}&useTerm=false&dictResult=true&keyid={KEY_ID}&sign={sign}\
&client={CLIENT_NAME}&product={PRODUCT_NAME}&appVersion=1.0.0&vendor=web\
&pointParam=client,mysticTime,product&mysticTime={mystic_time}\
&keyfrom=fanyi.web&mid=1&screen=1&model=1&network=wifi&abtest=0&yduuid=abcdefg",
            encode_component(input)
        );
        let cookie = format!(
            "OUTFOX_SEARCH_USER_ID={user_id}; OUTFOX_SEARCH_USER_ID_NCOO={}",
            self.ncoo()
        );
        let mut headers = build_headers();
        headers.push(("Cookie", cookie.as_str()));

        let url = format!("{}/webtranslate", self.base_url);
        let response = self
            .http
            .post(
                &url,
                &headers,
                form.as_bytes(),
                "application/x-www-form-urlencoded",
                self.connect_timeout_ms.min(remaining_ms),
                remaining_ms,
                cancel,
            )
            .await;

        outcome.net_ms = response.net_ms;
        outcome.error = response.error;
        if outcome.error != ErrorCode::None {
            return outcome;
        }

        let decode_started = Instant::now();
        let decoded = decode_payload(&response.body, key, keep_empty_slots);
        outcome.decode_ms = decode_started.elapsed().as_secs_f64() * 1000.0;
        outcome.success = decoded.success;
        outcome.rate_limited = decoded.rate_limited;
        outcome.text = decoded.text;
        outcome.pairs = decoded.pairs;
        outcome
    }
}

#[async_trait]
impl SentenceProvider for YoudaoSentenceProvider {
    fn cache_id(&self) -> &str {
        "youdao"
    }

    fn total_budget_ms(&self) -> u64 {
        self.total_timeout_ms
    }

    async fn translate(&self, text: &str, cancel: CancellationToken) -> LookupResult<String> {
        let post = self.translate_core(text, "", false, &cancel).await;
        if post.error == ErrorCode::None {
            LookupResult::ok(post.text, "webtranslate", post.net_ms, post.decode_ms)
        } else {
            LookupResult::err(post.error, post.net_ms, post.decode_ms)
        }
    }

    async fn translate_to_chinese_paragraphs(
        &self,
        text: &str,
        cancel: CancellationToken,
    ) -> LookupResult<Vec<TextPair>> {
        let post = self.translate_core(text, "zh-CHS", true, &cancel).await;
        if post.error == ErrorCode::None {
            LookupResult::ok(post.pairs, "webtranslate", post.net_ms, post.decode_ms)
        } else {
            LookupResult::err(post.error, post.net_ms, post.decode_ms)
        }
    }
}

fn build_headers() -> Vec<(&'static str, &'static str)> {
    vec![
        ("User-Agent", BROWSER_USER_AGENT),
        ("Referer", "https://fanyi.youdao.com/"),
        ("Accept", "application/json, text/plain, */*"),
    ]
}

fn parse_key_payload(body: &[u8]) -> Option<KeyData> {
    let text = decode_utf8(body);
    if text.trim().is_empty() {
        return None;
    }
    let root: Value = serde_json::from_str(&text).ok()?;
    let root = root.as_object()?;
    let root_value = Value::Object(root.clone());
    let data_value = get(Some(&root_value), "data")?;
    if !data_value.is_object() {
        return None;
    }
    let aes_key = text_of(get(Some(&data_value), "aesKey"));
    let aes_iv = text_of(get(Some(&data_value), "aesIv"));
    let secret_key = text_of(get(Some(&data_value), "secretKey"));
    if aes_key.is_empty() || aes_iv.is_empty() || secret_key.is_empty() {
        return None;
    }
    Some(KeyData {
        aes_key,
        aes_iv,
        secret_key,
        fetched_at: Instant::now(),
    })
}

fn decrypt_payload(key: &KeyData, body: &[u8]) -> Option<String> {
    let cipher = decode_utf8(body);
    let mut normalized = String::with_capacity(cipher.len());
    for c in cipher.chars() {
        if c.is_whitespace() {
            continue;
        }
        normalized.push(match c {
            '-' => '+',
            '_' => '/',
            other => other,
        });
    }
    if normalized.is_empty() {
        return None;
    }
    let pad = normalized.len() % 4;
    if pad != 0 {
        for _ in 0..(4 - pad) {
            normalized.push('=');
        }
    }

    let raw = STANDARD.decode(normalized.as_bytes()).ok()?;
    let aes_key = md5_raw(&key.aes_key);
    let aes_iv = md5_raw(&key.aes_iv);
    let decryptor = cbc::Decryptor::<aes::Aes128>::new_from_slices(&aes_key, &aes_iv).ok()?;
    let mut buffer = raw;
    let plain = decryptor
        .decrypt_padded_mut::<Pkcs7>(&mut buffer)
        .ok()?;
    let mut text = decode_utf8(plain);

    if let Some(start) = text.find('{') {
        if start > 0 {
            text = text[start..].to_string();
        }
    }
    if let Some(end) = text.rfind('}') {
        text.truncate(end + 1);
    }
    Some(text)
}

fn read_code(node: Option<&Value>) -> i64 {
    let Some(node) = node else {
        return -1;
    };
    match node {
        Value::Null => -1,
        Value::String(text) => text.trim().parse::<i64>().unwrap_or(-1),
        Value::Number(number) => number
            .as_i64()
            .or_else(|| number.as_f64().map(|v| v as i64))
            .unwrap_or(-1),
        Value::Bool(flag) => {
            if *flag {
                1
            } else {
                0
            }
        }
        _ => -1,
    }
}

fn decode_payload(body: &[u8], key: &KeyData, keep_empty_slots: bool) -> DecodeOutcome {
    let mut outcome = DecodeOutcome::default();
    let Some(decrypted) = decrypt_payload(key, body) else {
        return outcome;
    };
    let Ok(node) = serde_json::from_str::<Value>(&decrypted) else {
        return outcome;
    };
    let Some(root) = node.as_object() else {
        return outcome;
    };

    let code = read_code(root.get("code"));
    if code != 0 {
        if code == 429 || code == 411 || code == 50 {
            outcome.rate_limited = true;
        }
        return outcome;
    }

    let translate_result = root.get("translateResult");
    let slot_array = matches!(translate_result, Some(Value::Array(_)));

    let mut segments: Vec<String> = Vec::new();
    let mut pairs: Vec<TextPair> = Vec::new();
    for paragraph in items(translate_result) {
        let mut src = String::new();
        let mut tgt = String::new();
        for segment in items(Some(paragraph)) {
            if let Some(dict) = segment.as_object() {
                let dict_value = Value::Object(dict.clone());
                src.push_str(&text_of(get(Some(&dict_value), "src")));
                tgt.push_str(&text_of(get(Some(&dict_value), "tgt")));
            } else {
                tgt.push_str(&text_of(Some(segment)));
            }
        }
        let line = tgt.trim().to_string();
        pairs.push(TextPair {
            text: src.trim().to_string(),
            meaning: line.clone(),
        });
        if !line.is_empty() {
            segments.push(line);
        }
    }

    let translated = segments.join("\n");
    if translated.is_empty() {
        // A code-0 translateResult whose slots carry no meaning is a paragraph mismatch,
        // not a poisoned key. Zero slots from an empty array are a valid answer.
        if keep_empty_slots && (!pairs.is_empty() || slot_array) {
            outcome.success = true;
            outcome.pairs = pairs;
        }
        return outcome;
    }

    outcome.success = true;
    outcome.text = translated;
    outcome.pairs = pairs;
    outcome
}

fn uuid_u32(bytes: &[u8], slot: usize) -> u32 {
    let offset = slot * 4;
    u32::from_be_bytes([
        bytes[offset],
        bytes[offset + 1],
        bytes[offset + 2],
        bytes[offset + 3],
    ])
}

fn rand_range(bytes: &[u8], slot: usize, min: u32, max: u32) -> u32 {
    if max <= min {
        return min;
    }
    min + uuid_u32(bytes, slot) % (max - min)
}

fn generate_user_id() -> String {
    let bytes = Uuid::new_v4();
    let b = bytes.as_bytes();
    let head = rand_range(b, 0, 100_000_000, 1_000_000_000);
    format!(
        "{head}0@10.{}.{}.{}",
        rand_range(b, 1, 0, 256),
        rand_range(b, 2, 0, 256),
        rand_range(b, 3, 1, 255)
    )
}

fn generate_ncoo() -> String {
    let bytes = Uuid::new_v4();
    let b = bytes.as_bytes();
    format!(
        "{}.{}",
        rand_range(b, 0, 100_000_000, 1_000_000_000),
        rand_range(b, 1, 100_000_000, 1_000_000_000)
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use aes::cipher::{block_padding::Pkcs7, BlockEncryptMut, KeyIvInit};
    use base64::engine::general_purpose::URL_SAFE_NO_PAD;

    fn test_key() -> KeyData {
        KeyData {
            aes_key: "test-aes-key-1234567890".to_string(),
            aes_iv: "test-aes-iv-0987654321".to_string(),
            secret_key: "secret".to_string(),
            fetched_at: Instant::now(),
        }
    }

    fn encrypt_payload(key: &KeyData, json: &str) -> Vec<u8> {
        encrypt_plain_payload(key, json.as_bytes())
    }

    fn encrypt_plain_payload(key: &KeyData, plain: &[u8]) -> Vec<u8> {
        let mut buffer = plain.to_vec();
        let block_len = 16;
        let msg_len = buffer.len();
        let encrypted_len = (msg_len / block_len + 1) * block_len;
        buffer.resize(encrypted_len, 0);
        let encryptor =
            cbc::Encryptor::<aes::Aes128>::new_from_slices(&md5_raw(&key.aes_key), &md5_raw(&key.aes_iv))
                .unwrap();
        let cipher = encryptor
            .encrypt_padded_mut::<Pkcs7>(&mut buffer, msg_len)
            .unwrap();
        URL_SAFE_NO_PAD.encode(cipher).into_bytes()
    }

    #[test]
    fn decrypts_urlsafe_payload_with_junk_prefix() {
        let key = test_key();
        let json = r#"{"code":0,"translateResult":[[{"src":"hello","tgt":"你好"}]]}"#;
        let prefixed = format!("junk-prefix\u{0000}{json}");
        let body = encrypt_plain_payload(&key, prefixed.as_bytes());
        let plain = decrypt_payload(&key, &body).expect("decrypt");
        let value: Value = serde_json::from_str(&plain).unwrap();
        assert_eq!(value["code"], 0);
        assert_eq!(value["translateResult"][0][0]["tgt"], "你好");
    }

    #[test]
    fn decode_payload_preserves_multiple_paragraphs_and_empty_slots() {
        let key = test_key();
        let json = r#"{
            "code": 0,
            "translateResult": [
                [{"src":"hello","tgt":"你好"}],
                [{"src":"","tgt":""}],
                [{"src":"world","tgt":"世界"}]
            ]
        }"#;
        let body = encrypt_payload(&key, json);
        let decoded = decode_payload(&body, &key, true);
        assert!(decoded.success);
        assert!(!decoded.rate_limited);
        assert_eq!(decoded.text, "你好\n世界");
        assert_eq!(decoded.pairs.len(), 3);
        assert_eq!(decoded.pairs[0], TextPair { text: "hello".into(), meaning: "你好".into() });
        assert_eq!(decoded.pairs[1], TextPair { text: String::new(), meaning: String::new() });
        assert_eq!(decoded.pairs[2], TextPair { text: "world".into(), meaning: "世界".into() });
    }

    #[test]
    fn decode_payload_marks_rate_limited_codes() {
        let key = test_key();
        let json = r#"{"code":"429","translateResult":[]}"#;
        let body = encrypt_payload(&key, json);
        let decoded = decode_payload(&body, &key, true);
        assert!(!decoded.success);
        assert!(decoded.rate_limited);
    }

    #[test]
    fn decode_payload_keeps_empty_slot_array_as_valid_answer() {
        let key = test_key();
        let json = r#"{"code":0,"translateResult":[]}"#;
        let body = encrypt_payload(&key, json);
        let decoded = decode_payload(&body, &key, true);
        assert!(decoded.success);
        assert!(decoded.pairs.is_empty());
        assert_eq!(decoded.text, "");

        let plain = decode_payload(&body, &key, false);
        assert!(!plain.success);
    }

    #[test]
    fn malformed_payload_is_not_success() {
        let key = test_key();
        let decoded = decode_payload(b"not-base64-at-all!!", &key, false);
        assert!(!decoded.success);
        assert!(!decoded.rate_limited);
        assert_eq!(decoded.text, "");
    }

    #[test]
    fn generated_user_id_and_ncoo_match_expected_shape() {
        let user_id = generate_user_id();
        let (head, tail) = user_id.split_once('@').unwrap();
        assert_eq!(head.len(), 10);
        assert!(head.ends_with('0'));
        assert!(tail.starts_with("10."));
        let ncoo = generate_ncoo();
        let parts: Vec<&str> = ncoo.split('.').collect();
        assert_eq!(parts.len(), 2);
        assert_eq!(parts[0].len(), 9);
        assert_eq!(parts[1].len(), 9);
    }
}
