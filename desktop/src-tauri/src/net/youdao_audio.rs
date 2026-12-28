use std::path::{Path, PathBuf};
use std::sync::Arc;

use async_trait::async_trait;
use tokio::io::AsyncWriteExt;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

use crate::core::contracts::{AudioProvider, ErrorCode, LookupResult};

use super::http::{
    encode_component, sha256_hex, HttpTransport, BROWSER_USER_AGENT, DEFAULT_CONNECT_TIMEOUT_MS,
    DEFAULT_TOTAL_TIMEOUT_MS,
};

const DEFAULT_BASE_URL: &str = "https://dict.youdao.com";
const MIN_CACHED_BYTES: u64 = 100;

pub struct YoudaoAudioProvider {
    http: Arc<HttpTransport>,
    cache_dir: PathBuf,
    base_url: String,
    connect_timeout_ms: u64,
    total_timeout_ms: u64,
}

impl YoudaoAudioProvider {
    pub fn new(http: Arc<HttpTransport>, cache_dir: impl Into<PathBuf>) -> Self {
        let cache_dir = cache_dir.into();
        let cache_dir = if cache_dir.as_os_str().is_empty() {
            std::env::temp_dir().join("screendict")
        } else {
            cache_dir
        };
        Self {
            http,
            cache_dir,
            base_url: DEFAULT_BASE_URL.to_string(),
            connect_timeout_ms: DEFAULT_CONNECT_TIMEOUT_MS,
            total_timeout_ms: DEFAULT_TOTAL_TIMEOUT_MS,
        }
    }

    pub fn with_config(
        http: Arc<HttpTransport>,
        cache_dir: impl Into<PathBuf>,
        base_url: &str,
        connect_timeout_ms: u64,
        total_timeout_ms: u64,
    ) -> Self {
        let mut provider = Self::new(http, cache_dir);
        if !base_url.trim().is_empty() {
            provider.base_url = base_url.trim().trim_end_matches('/').to_string();
        }
        if connect_timeout_ms > 0 {
            provider.connect_timeout_ms = connect_timeout_ms;
        }
        if total_timeout_ms > 0 {
            provider.total_timeout_ms = total_timeout_ms;
        }
        provider
    }
}

fn cache_file_name(normalized_word: &str, us: bool) -> String {
    let hash = sha256_hex(&format!(
        "{}|{}",
        normalized_word,
        if us { "us" } else { "uk" }
    ));
    format!("{}.mp3", &hash[..16])
}

fn is_mp3_audio(body: &[u8], content_type: &str) -> bool {
    if body.is_empty() {
        return false;
    }
    if content_type.to_ascii_lowercase().contains("text/html") {
        return false;
    }
    if body.len() >= 3 && &body[..3] == b"ID3" {
        return true;
    }
    body.len() >= 2 && body[0] == 0xFF && (body[1] & 0xE0) == 0xE0
}

fn absolute_path(path: &Path) -> PathBuf {
    std::path::absolute(path).unwrap_or_else(|_| path.to_path_buf())
}

fn try_read_cache(path: &Path) -> Option<PathBuf> {
    let metadata = std::fs::metadata(path).ok()?;
    if !metadata.is_file() || metadata.len() <= MIN_CACHED_BYTES {
        return None;
    }
    Some(absolute_path(path))
}

async fn try_write_cache(path: &Path, body: &[u8]) -> bool {
    let dir = path.parent().unwrap_or_else(|| Path::new("."));
    if tokio::fs::create_dir_all(dir).await.is_err() {
        return false;
    }
    let mut os = path.as_os_str().to_os_string();
    os.push(format!(".{}.tmp", Uuid::new_v4().simple()));
    let temp = PathBuf::from(os);

    let write_result: std::io::Result<()> = async {
        let mut file = tokio::fs::File::create(&temp).await?;
        file.write_all(body).await?;
        file.sync_all().await?;
        Ok(())
    }
    .await;

    if write_result.is_err() {
        let _ = tokio::fs::remove_file(&temp).await;
        return false;
    }

    if tokio::fs::try_exists(path).await.unwrap_or(false) {
        let _ = tokio::fs::remove_file(path).await;
    }
    if tokio::fs::rename(&temp, path).await.is_err() {
        let _ = tokio::fs::remove_file(&temp).await;
        return false;
    }
    true
}

#[async_trait]
impl AudioProvider for YoudaoAudioProvider {
    async fn fetch(
        &self,
        word: &str,
        us: bool,
        cancel: CancellationToken,
    ) -> LookupResult<PathBuf> {
        let spoken = word.trim();
        let normalized = spoken.to_lowercase();
        if normalized.is_empty() {
            return LookupResult::err(ErrorCode::NotFound, 0.0, 0.0);
        }

        let path = self.cache_dir.join(cache_file_name(&normalized, us));
        if let Some(hit) = try_read_cache(&path) {
            return LookupResult::ok(hit, "dictvoice", 0.0, 0.0);
        }

        let url = format!(
            "{}/dictvoice?audio={}&type={}",
            self.base_url,
            encode_component(spoken),
            if us { 2 } else { 1 }
        );
        let headers = [
            ("User-Agent", BROWSER_USER_AGENT),
            ("Referer", "https://dict.youdao.com/"),
            ("Accept", "*/*"),
        ];
        let response = self
            .http
            .get(
                &url,
                &headers,
                self.connect_timeout_ms,
                self.total_timeout_ms,
                &cancel,
            )
            .await;

        if response.error != ErrorCode::None {
            return LookupResult::err(response.error, response.net_ms, 0.0);
        }
        if !is_mp3_audio(&response.body, &response.content_type) {
            return LookupResult::err(ErrorCode::AudioUnavailable, response.net_ms, 0.0);
        }
        if !try_write_cache(&path, &response.body).await {
            return LookupResult::err(ErrorCode::AudioUnavailable, response.net_ms, 0.0);
        }

        LookupResult::ok(absolute_path(&path), "dictvoice", response.net_ms, 0.0)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cache_file_name_is_stable_and_case_normalized() {
        let a = cache_file_name("hello", true);
        let b = cache_file_name("hello", true);
        let uk = cache_file_name("hello", false);
        assert_eq!(a, b);
        assert_ne!(a, uk);
        assert_eq!(a.len(), 16 + 4);
        assert!(a.ends_with(".mp3"));
        assert_eq!(cache_file_name("hello", true), cache_file_name("hello", true));
        assert_ne!(cache_file_name("hello", true), cache_file_name("hellp", true));
    }

    #[test]
    fn mp3_detection_rejects_html_and_accepts_id3_or_frame_sync() {
        assert!(!is_mp3_audio(b"", "audio/mpeg"));
        assert!(!is_mp3_audio(b"<html>oops</html>", "text/html; charset=utf-8"));
        assert!(!is_mp3_audio(b"not audio", "audio/mpeg"));
        assert!(is_mp3_audio(b"ID3\x04\x00", "application/octet-stream"));
        assert!(is_mp3_audio(&[0xFF, 0xFB, 0x90, 0x00], "audio/mpeg"));
        assert!(!is_mp3_audio(&[0xFF, 0x00], "audio/mpeg"));
    }
}
