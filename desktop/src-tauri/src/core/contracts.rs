use async_trait::async_trait;
use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;
use tokio_util::sync::CancellationToken;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub enum ErrorCode {
    #[default]
    None,
    Network,
    Timeout,
    Parse,
    NotFound,
    RateLimited,
    OcrEmpty,
    OcrUnavailable,
    AudioUnavailable,
    KeyPoisoned,
    HttpRejected,
    AuthFailed,
    ConfigInvalid,
}

impl ErrorCode {
    pub fn is_ok(self) -> bool {
        matches!(self, Self::None)
    }

    pub fn is_transport_failure(self) -> bool {
        matches!(
            self,
            Self::Network
                | Self::Timeout
                | Self::RateLimited
                | Self::KeyPoisoned
                | Self::HttpRejected
                | Self::AuthFailed
                | Self::ConfigInvalid
        )
    }

    pub fn user_message_zh(self) -> &'static str {
        match self {
            Self::None => "",
            Self::Network => "网络连接失败，请检查网络或代理设置",
            Self::Timeout => "请求超时，请稍后重试",
            Self::Parse => "响应解析失败，请稍后重试",
            Self::NotFound => "未查到相关释义",
            Self::RateLimited => "请求过于频繁，已被限流，请稍后再试",
            Self::OcrEmpty => "未识别到文字，请重新框选更清晰的区域",
            Self::OcrUnavailable => "系统 OCR 不可用，请检查已安装的语言包",
            Self::AudioUnavailable => "暂无发音音频或加载失败",
            Self::KeyPoisoned => "翻译密钥已失效，请稍后重试",
            Self::HttpRejected => "翻译服务拒绝了请求，请检查配置或稍后重试",
            Self::AuthFailed => "API 鉴权失败，请检查 API Key",
            Self::ConfigInvalid => "翻译配置无效，请在设置中检查接口地址与模型名",
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LookupResult<T> {
    pub error: ErrorCode,
    pub value: Option<T>,
    pub source: String,
    pub net_ms: f64,
    pub decode_ms: f64,
}

impl<T> LookupResult<T> {
    pub fn ok(value: T, source: impl Into<String>, net_ms: f64, decode_ms: f64) -> Self {
        Self {
            error: ErrorCode::None,
            value: Some(value),
            source: source.into(),
            net_ms,
            decode_ms,
        }
    }

    pub fn err(error: ErrorCode, net_ms: f64, decode_ms: f64) -> Self {
        Self {
            error,
            value: None,
            source: String::new(),
            net_ms,
            decode_ms,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct TextPair {
    pub text: String,
    pub meaning: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct Rect {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
}

impl Rect {
    pub fn new(x: i32, y: i32, width: i32, height: i32) -> Self {
        Self {
            x,
            y,
            width,
            height,
        }
    }

    pub fn right(self) -> i32 {
        self.x + self.width
    }

    pub fn bottom(self) -> i32 {
        self.y + self.height
    }

    pub fn is_empty(self) -> bool {
        self.width <= 0 || self.height <= 0
    }

    pub fn union(self, other: Self) -> Self {
        if self.is_empty() {
            return other;
        }
        if other.is_empty() {
            return self;
        }
        let left = self.x.min(other.x);
        let top = self.y.min(other.y);
        let right = self.right().max(other.right());
        let bottom = self.bottom().max(other.bottom());
        Self::new(left, top, right - left, bottom - top)
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OcrTextRegion {
    pub text: String,
    pub bounds: Rect,
    pub line_height: i32,
}

impl OcrTextRegion {
    pub fn new(text: impl Into<String>, bounds: Rect, line_height: i32) -> Self {
        let lh = if line_height > 0 {
            line_height
        } else {
            bounds.height
        };
        Self {
            text: text.into(),
            bounds,
            line_height: lh,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct OcrLayout {
    pub text: String,
    pub lines: Vec<OcrTextRegion>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParagraphBlock {
    pub text: String,
    pub bounds: Rect,
    pub line_height: i32,
    pub background_rgba: [u8; 4],
    pub foreground_rgba: [u8; 4],
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct WordEntry {
    pub word: String,
    pub us_phone: String,
    pub uk_phone: String,
    pub definitions: Vec<String>,
    pub forms: Vec<TextPair>,
    pub examples: Vec<TextPair>,
    pub synonyms: Vec<String>,
    pub phrases: Vec<TextPair>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct VocabItem {
    pub word: String,
    pub phone: String,
    pub definitions: Vec<String>,
    pub context: String,
    pub added_at: DateTime<Utc>,
    pub ease: f64,
    pub interval: i32,
    pub due: DateTime<Utc>,
    pub reps: i32,
    pub lapses: i32,
    pub has_been_graded: bool,
}

impl VocabItem {
    pub fn new(word: impl Into<String>, now: DateTime<Utc>) -> Self {
        Self {
            word: word.into(),
            phone: String::new(),
            definitions: Vec::new(),
            context: String::new(),
            added_at: now,
            ease: 2.5,
            interval: 0,
            due: now,
            reps: 0,
            lapses: 0,
            has_been_graded: false,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct DailyUsage {
    pub day: String,
    pub new_used: i32,
    pub review_used: i32,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GradeSnapshot {
    pub item: VocabItem,
    pub usage: DailyUsage,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GradeReceipt {
    pub before: GradeSnapshot,
    pub after: VocabItem,
    pub usage: DailyUsage,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppSettings {
    pub hotkey_modifiers: i32,
    pub hotkey_vk: i32,
    pub quick_hotkey_modifiers: i32,
    pub quick_hotkey_vk: i32,
    pub review_auto_audio: bool,
    pub daily_new_limit: i32,
    pub daily_review_limit: i32,
    pub us_audio: bool,
    pub outfox_search_user_id: String,
    pub allow_stale_cache: bool,
    pub run_at_startup: bool,
    pub quick_launcher_x: Option<i32>,
    pub quick_launcher_y: Option<i32>,
    pub translation_provider: String,
    pub open_ai_base_url: String,
    pub open_ai_api_key: String,
    pub open_ai_model: String,
    pub open_ai_timeout_ms: i32,
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            hotkey_modifiers: 1, // Alt
            hotkey_vk: 90,       // Z
            quick_hotkey_modifiers: 1,
            quick_hotkey_vk: 81, // Q
            review_auto_audio: true,
            daily_new_limit: 100,
            daily_review_limit: 100,
            us_audio: true,
            outfox_search_user_id: String::new(),
            allow_stale_cache: true,
            run_at_startup: false,
            quick_launcher_x: None,
            quick_launcher_y: None,
            translation_provider: "google".to_string(),
            open_ai_base_url: String::new(),
            open_ai_api_key: String::new(),
            open_ai_model: String::new(),
            open_ai_timeout_ms: 15000,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum LookupIntent {
    Empty,
    Word,
    Sentence,
}

#[derive(Debug, Clone)]
pub struct CapturedFrame {
    pub id: String,
    pub width: u32,
    pub height: u32,
    pub origin_x: i32,
    pub origin_y: i32,
    pub dpi_scale: f64,
    /// BGRA8 top-down pixels (width * height * 4 bytes).
    pub bgra: Vec<u8>,
    /// Cached PNG bytes for zero-base64 `screendict://frame/{id}` serving.
    pub png: Vec<u8>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateCheckResult {
    pub current_version: String,
    pub latest_version: String,
    pub has_update: bool,
    pub can_auto_update: bool,
    pub release_url: String,
    pub release_notes: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SelectionPayload {
    pub frame_id: String,
    pub frame_url: String,
    pub width: u32,
    pub height: u32,
    pub origin_x: i32,
    pub origin_y: i32,
    pub dpi_scale: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LookupPayload {
    pub request_id: u64,
    pub query: String,
    pub intent: LookupIntent,
    pub loading: bool,
    pub word: Option<WordEntry>,
    pub translation: Option<String>,
    pub saved_in_vocab: bool,
    pub error: ErrorCode,
    pub error_message: String,
    pub source: String,
    pub us_audio: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InPlaceBlockView {
    pub src: String,
    pub translation: String,
    pub bounds: Rect,
    pub line_height: i32,
    pub background_rgba: [u8; 4],
    pub foreground_rgba: [u8; 4],
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InPlacePayload {
    pub request_id: u64,
    pub crop_id: String,
    pub crop_url: String,
    pub crop_width: u32,
    pub crop_height: u32,
    pub dpi_scale: f64,
    pub loading: bool,
    pub blocks: Vec<InPlaceBlockView>,
    pub source_text: String,
    pub translated_text: String,
    pub error: ErrorCode,
    pub error_message: String,
    pub source: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AudioUrlResult {
    pub url: Option<String>,
    pub error: ErrorCode,
    pub error_message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppInfo {
    pub version: String,
    pub ocr_language: String,
    pub ocr_languages: Vec<String>,
    pub data_dir: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OpenAiTestResult {
    pub ok: bool,
    pub translation: String,
    pub error_message: String,
    pub elapsed_ms: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReviewSessionPayload {
    pub due_items: Vec<VocabItem>,
    pub total_due: usize,
    pub total_vocab: usize,
    pub usage: DailyUsage,
    pub daily_new_limit: i32,
    pub daily_review_limit: i32,
    pub review_auto_audio: bool,
    pub us_audio: bool,
    #[serde(default)]
    pub read_only: bool,
    #[serde(default)]
    pub load_error: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GradePreviewResult {
    pub hard_days: i32,
    pub good_days: i32,
    pub easy_days: i32,
}

#[async_trait]
pub trait WordLookupProvider: Send + Sync {
    async fn lookup(&self, word: &str, cancel: CancellationToken) -> LookupResult<WordEntry>;
}

#[async_trait]
pub trait SentenceProvider: Send + Sync {
    fn cache_id(&self) -> &str;
    fn total_budget_ms(&self) -> u64 {
        4000
    }
    async fn translate(&self, text: &str, cancel: CancellationToken) -> LookupResult<String>;
    async fn translate_to_chinese_paragraphs(
        &self,
        text: &str,
        cancel: CancellationToken,
    ) -> LookupResult<Vec<TextPair>>;
}

#[async_trait]
pub trait AudioProvider: Send + Sync {
    async fn fetch(&self, word: &str, us: bool, cancel: CancellationToken) -> LookupResult<PathBuf>;
}

#[async_trait]
pub trait LayoutOcrService: Send + Sync {
    fn current_language(&self) -> &str;
    fn available_languages(&self) -> Vec<String>;
    async fn recognize_layout(
        &self,
        bgra: &[u8],
        width: u32,
        height: u32,
        cancel: CancellationToken,
    ) -> LookupResult<OcrLayout>;
}
