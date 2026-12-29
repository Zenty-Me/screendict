use serde_json::Value;
use tokio_util::sync::CancellationToken;
use url::Url;

use crate::core::contracts::{ErrorCode, UpdateCheckResult};

use super::http::{decode_utf8, sha256_bytes_hex, BoundedDownloadError, HttpTransport};

const LATEST_RELEASE_API_URL: &str =
    "https://api.github.com/repos/Zenty-Me/screendict/releases/latest";
const RELEASES_PAGE_URL: &str = "https://github.com/Zenty-Me/screendict/releases/latest";
const CHECK_CONNECT_TIMEOUT_MS: u64 = 5000;
const CHECK_TOTAL_TIMEOUT_MS: u64 = 12000;
const DOWNLOAD_CONNECT_TIMEOUT_MS: u64 = 10_000;
const DOWNLOAD_TOTAL_TIMEOUT_MS: u64 = 300_000;
const ASSET_NAME: &str = "ScreenDict.exe";
const MAX_ASSET_BYTES: u64 = 25 * 1024 * 1024;
const SHA256_HEX_LEN: usize = 64;
const HASH_LABEL_MAX_GAP_BYTES: usize = 24;

#[derive(Debug, Clone, PartialEq, Eq)]
struct ReleaseAsset {
    download_url: String,
    size: u64,
    sha256: String,
}

#[derive(Debug, Clone)]
struct ReleaseInfo {
    latest: [u32; 4],
    release_url: String,
    release_notes: String,
    asset: Option<ReleaseAsset>,
}

impl ReleaseInfo {
    fn into_check_result(self, current_version: &str) -> UpdateCheckResult {
        let has_update = parse_version(current_version.trim())
            .map(|current| is_newer(current, self.latest))
            .unwrap_or(false);
        UpdateCheckResult {
            current_version: current_version.trim().to_string(),
            latest_version: format_version(self.latest),
            has_update,
            can_auto_update: has_update && self.asset.is_some(),
            release_url: self.release_url,
            release_notes: self.release_notes,
        }
    }
}

fn is_rate_limited_response(status: u16, error: ErrorCode, body: &[u8]) -> bool {
    if error == ErrorCode::RateLimited || status == 429 {
        return true;
    }
    if status != 403 {
        return false;
    }
    if body.is_empty() {
        return true;
    }
    decode_utf8(body)
        .to_ascii_lowercase()
        .contains("rate limit")
}

async fn fetch_latest_release(
    http: &HttpTransport,
    current_version: &str,
    cancel: &CancellationToken,
) -> Result<ReleaseInfo, ErrorCode> {
    let user_agent = format!("ScreenDict/{}", current_version.trim());
    let headers = [
        ("User-Agent", user_agent.as_str()),
        ("Accept", "application/vnd.github+json"),
        ("X-GitHub-Api-Version", "2022-11-28"),
    ];
    let response = http
        .get(
            LATEST_RELEASE_API_URL,
            &headers,
            CHECK_CONNECT_TIMEOUT_MS,
            CHECK_TOTAL_TIMEOUT_MS,
            cancel,
        )
        .await;

    if response.status == 404 {
        return Err(ErrorCode::NotFound);
    }
    if is_rate_limited_response(response.status, response.error, &response.body) {
        return Err(ErrorCode::RateLimited);
    }
    if response.error != ErrorCode::None {
        return Err(response.error);
    }

    parse_release_info(&decode_utf8(&response.body))
}

pub async fn check_for_update(
    http: &HttpTransport,
    current_version: &str,
    cancel: CancellationToken,
) -> Result<UpdateCheckResult, ErrorCode> {
    let release = fetch_latest_release(http, current_version, &cancel).await?;
    Ok(release.into_check_result(current_version))
}

fn update_lookup_error_message(code: ErrorCode) -> String {
    match code {
        ErrorCode::Network => "网络连接失败，请检查网络或代理设置后重试".to_string(),
        ErrorCode::Timeout => "检查更新超时，请检查网络或代理设置后重试".to_string(),
        ErrorCode::NotFound => {
            "未找到最新版本信息，请稍后重试或前往发布页面手动下载".to_string()
        }
        ErrorCode::RateLimited => {
            "检查更新过于频繁，请稍后重试或前往发布页面手动下载".to_string()
        }
        ErrorCode::Parse => {
            "更新信息解析失败，请稍后重试或前往发布页面手动下载".to_string()
        }
        _ => "检查更新失败，请稍后重试或前往发布页面手动下载".to_string(),
    }
}

fn download_transport_error_message(error: ErrorCode, status: u16) -> String {
    match error {
        ErrorCode::Network => "下载更新失败，请检查网络或代理设置后重试".to_string(),
        ErrorCode::Timeout => "下载更新超时，请检查网络或代理设置后重试".to_string(),
        ErrorCode::RateLimited => {
            "下载更新被限流，请稍后重试或前往发布页面手动下载".to_string()
        }
        _ if status == 0 => "下载更新失败，请检查网络或代理设置后重试".to_string(),
        _ => format!(
            "下载更新失败（HTTP {status}），请稍后重试或前往发布页面手动下载"
        ),
    }
}

fn select_update_asset<'a>(
    current_version: &str,
    release: &'a ReleaseInfo,
) -> Result<&'a ReleaseAsset, String> {
    let current = parse_version(current_version.trim())
        .ok_or_else(|| "无法识别当前版本，无法自动更新，请前往发布页面手动下载".to_string())?;
    if !is_newer(current, release.latest) {
        return Err("当前已是最新版本".to_string());
    }
    release.asset.as_ref().ok_or_else(|| {
        "该版本未提供可校验的自动更新安装包，请前往发布页面手动下载".to_string()
    })
}

pub fn validate_download_bytes(
    bytes: &[u8],
    expected_size: u64,
    expected_sha256: &str,
) -> Result<(), String> {
    if bytes.is_empty() {
        return Err("下载的更新文件为空，请重试或前往发布页面手动下载".to_string());
    }
    if !bytes.starts_with(b"MZ") {
        return Err("下载的内容不是有效的 Windows 可执行文件，已取消安装".to_string());
    }
    let actual_len = bytes.len() as u64;
    if actual_len > MAX_ASSET_BYTES {
        return Err(format!(
            "更新文件超过 {} MiB 限制，请前往发布页面手动下载",
            MAX_ASSET_BYTES / (1024 * 1024)
        ));
    }
    if expected_size > 0 && actual_len != expected_size {
        return Err("更新文件大小校验失败，请重试或前往发布页面手动下载".to_string());
    }
    if sha256_bytes_hex(bytes) != expected_sha256.trim().to_ascii_lowercase() {
        return Err("更新文件校验失败，已取消安装，请重试或前往发布页面手动下载".to_string());
    }
    Ok(())
}

/// Re-fetches the latest release, downloads the verified ScreenDict.exe asset,
/// and validates its byte size and SHA-256 before anything is staged.
pub async fn download_update(
    http: &HttpTransport,
    current_version: &str,
    cancel: CancellationToken,
) -> Result<Vec<u8>, String> {
    let release = fetch_latest_release(http, current_version, &cancel)
        .await
        .map_err(update_lookup_error_message)?;
    let asset = select_update_asset(current_version, &release)?;

    let user_agent = format!("ScreenDict/{}", current_version.trim());
    let headers = [
        ("User-Agent", user_agent.as_str()),
        ("Accept", "application/octet-stream"),
    ];
    let response = match http
        .get_bounded(
            &asset.download_url,
            &headers,
            DOWNLOAD_CONNECT_TIMEOUT_MS,
            DOWNLOAD_TOTAL_TIMEOUT_MS,
            MAX_ASSET_BYTES as usize,
            &cancel,
            is_allowed_download_url,
        )
        .await
    {
        Ok(response) => response,
        Err(BoundedDownloadError::TooLarge) => {
            return Err(format!(
                "更新文件超过 {} MiB 限制，请前往发布页面手动下载",
                MAX_ASSET_BYTES / (1024 * 1024)
            ));
        }
        Err(BoundedDownloadError::RedirectBlocked) => {
            return Err(
                "下载更新被重定向到不受信任的地址，已取消，请稍后重试或前往发布页面手动下载"
                    .to_string(),
            );
        }
        Err(BoundedDownloadError::Request(error)) => {
            return Err(download_transport_error_message(error, 0));
        }
    };

    if response.status == 404 {
        return Err("更新文件不存在，请稍后重试或前往发布页面手动下载".to_string());
    }
    if is_rate_limited_response(response.status, response.error, &response.body) {
        return Err("下载更新被限流，请稍后重试或前往发布页面手动下载".to_string());
    }
    if response.error != ErrorCode::None {
        return Err(download_transport_error_message(
            response.error,
            response.status,
        ));
    }

    validate_download_bytes(&response.body, asset.size, &asset.sha256)?;
    Ok(response.body)
}

pub fn parse_version(raw: &str) -> Option<[u32; 4]> {
    if raw.trim().is_empty() {
        return None;
    }
    let mut text = raw.trim();
    if text.starts_with('v') || text.starts_with('V') {
        text = &text[1..];
    }
    if let Some(plus) = text.find('+') {
        text = &text[..plus];
    }
    if text.contains('-') {
        return None;
    }

    let parts: Vec<&str> = text.split('.').collect();
    if parts.len() < 2 || parts.len() > 4 {
        return None;
    }
    let mut nums = [0u32; 4];
    for (i, part) in parts.iter().enumerate() {
        if part.is_empty() || !part.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }
        nums[i] = part.parse::<u32>().ok()?;
    }
    Some(nums)
}

pub fn format_version(version: [u32; 4]) -> String {
    if version[3] > 0 {
        format!("{}.{}.{}.{}", version[0], version[1], version[2], version[3])
    } else {
        format!("{}.{}.{}", version[0], version[1], version[2])
    }
}

pub fn is_newer(current: [u32; 4], candidate: [u32; 4]) -> bool {
    candidate > current
}

fn is_allowed_release_page_url(url: &str) -> bool {
    if url.trim().is_empty() {
        return false;
    }
    let Ok(parsed) = Url::parse(url) else {
        return false;
    };
    parsed.scheme() == "https"
        && parsed
            .host_str()
            .is_some_and(|host| host.eq_ignore_ascii_case("github.com"))
}

fn is_allowed_download_url(url: &str) -> bool {
    if url.trim().is_empty() {
        return false;
    }
    let Ok(parsed) = Url::parse(url) else {
        return false;
    };
    if parsed.scheme() != "https" {
        return false;
    }
    let Some(host) = parsed.host_str() else {
        return false;
    };
    host.eq_ignore_ascii_case("github.com")
        || host
            .to_ascii_lowercase()
            .ends_with(".githubusercontent.com")
}

fn normalize_sha256_hex(raw: &str) -> Option<String> {
    let trimmed = raw.trim();
    if trimmed.len() != SHA256_HEX_LEN || !trimmed.bytes().all(|b| b.is_ascii_hexdigit()) {
        return None;
    }
    Some(trimmed.to_ascii_lowercase())
}

fn parse_digest_sha256(value: &str) -> Option<String> {
    let (algorithm, hex_part) = value.trim().split_once(':')?;
    if !algorithm.eq_ignore_ascii_case("sha256") {
        return None;
    }
    normalize_sha256_hex(hex_part)
}

fn is_hash_boundary(byte: u8) -> bool {
    !byte.is_ascii_alphanumeric()
}

fn find_sha256_tokens(text: &str) -> Vec<(usize, String)> {
    let bytes = text.as_bytes();
    let mut tokens = Vec::new();
    if bytes.len() < SHA256_HEX_LEN {
        return tokens;
    }
    for start in 0..=bytes.len() - SHA256_HEX_LEN {
        let end = start + SHA256_HEX_LEN;
        if start > 0 && !is_hash_boundary(bytes[start - 1]) {
            continue;
        }
        if end < bytes.len() && !is_hash_boundary(bytes[end]) {
            continue;
        }
        if bytes[start..end].iter().all(|b| b.is_ascii_hexdigit()) {
            tokens.push((start, text[start..end].to_ascii_lowercase()));
        }
    }
    tokens
}

fn parse_line_hash_for_asset(line: &str, asset_name: &str) -> Option<String> {
    let asset_bytes = asset_name.as_bytes();
    for (start, hash) in find_sha256_tokens(line) {
        let rest = line[start + SHA256_HEX_LEN..].trim_start();
        let rest = rest.strip_prefix('*').unwrap_or(rest).trim_start();
        let rest_bytes = rest.as_bytes();
        if rest_bytes.len() < asset_bytes.len() {
            continue;
        }
        if !rest_bytes[..asset_bytes.len()].eq_ignore_ascii_case(asset_bytes) {
            continue;
        }
        let after = rest_bytes.get(asset_bytes.len()).copied();
        if after.is_none_or(|b| !b.is_ascii_alphanumeric() && b != b'.' && b != b'_') {
            return Some(hash);
        }
    }
    None
}

fn parse_hash_label_in_line(line: &str) -> Option<String> {
    let tokens = find_sha256_tokens(line);
    if tokens.is_empty() {
        return None;
    }
    let lower = line.to_ascii_lowercase();
    let mut label_ranges = Vec::new();
    for label in ["sha-256", "sha256"] {
        let mut from = 0;
        while let Some(offset) = lower[from..].find(label) {
            let start = from + offset;
            let end = start + label.len();
            label_ranges.push((start, end));
            from = end;
        }
    }
    for (start, hash) in tokens {
        for (_, label_end) in &label_ranges {
            if start >= *label_end && start - *label_end <= HASH_LABEL_MAX_GAP_BYTES {
                return Some(hash);
            }
        }
    }
    None
}

fn parse_hash_near_label(text: &str) -> Option<String> {
    text.lines().find_map(parse_hash_label_in_line)
}

fn parse_body_sha256(body: &str, asset_name: &str) -> Option<String> {
    for line in body.lines() {
        if let Some(hash) = parse_line_hash_for_asset(line, asset_name) {
            return Some(hash);
        }
    }
    parse_hash_near_label(body)
}

fn select_release_asset(
    root: &serde_json::Map<String, Value>,
    body: &str,
) -> Option<ReleaseAsset> {
    let assets = root.get("assets")?.as_array()?;
    for raw in assets {
        let Some(asset) = raw.as_object() else {
            continue;
        };
        let Some(name) = asset.get("name").and_then(Value::as_str) else {
            continue;
        };
        if !name.eq_ignore_ascii_case(ASSET_NAME) {
            continue;
        }
        if let Some(state) = asset.get("state").and_then(Value::as_str) {
            if !state.eq_ignore_ascii_case("uploaded") {
                continue;
            }
        }
        let Some(download_url) = asset
            .get("browser_download_url")
            .and_then(Value::as_str)
        else {
            continue;
        };
        if !is_allowed_download_url(download_url) {
            continue;
        }
        let Some(size) = asset.get("size").and_then(Value::as_u64) else {
            continue;
        };
        if size == 0 || size > MAX_ASSET_BYTES {
            continue;
        }
        let sha256 = asset
            .get("digest")
            .and_then(Value::as_str)
            .and_then(parse_digest_sha256)
            .or_else(|| parse_body_sha256(body, name));
        let Some(sha256) = sha256 else {
            continue;
        };
        return Some(ReleaseAsset {
            download_url: download_url.to_string(),
            size,
            sha256,
        });
    }
    None
}

fn parse_release_info(json_text: &str) -> Result<ReleaseInfo, ErrorCode> {
    if json_text.trim().is_empty() {
        return Err(ErrorCode::Parse);
    }
    let root: Value = serde_json::from_str(json_text).map_err(|_| ErrorCode::Parse)?;
    let root = root.as_object().ok_or(ErrorCode::Parse)?;

    let is_true = |key: &str| matches!(root.get(key), Some(Value::Bool(true)));
    if is_true("draft") || is_true("prerelease") {
        return Err(ErrorCode::Parse);
    }

    let tag = root
        .get("tag_name")
        .and_then(|v| v.as_str())
        .ok_or(ErrorCode::Parse)?;
    let latest = parse_version(tag).ok_or(ErrorCode::Parse)?;

    let release_url = root
        .get("html_url")
        .and_then(|v| v.as_str())
        .filter(|url| is_allowed_release_page_url(url))
        .unwrap_or(RELEASES_PAGE_URL)
        .to_string();
    let release_notes = root
        .get("body")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let asset = select_release_asset(root, &release_notes);

    Ok(ReleaseInfo {
        latest,
        release_url,
        release_notes,
        asset,
    })
}

pub fn parse_latest_release(
    json_text: &str,
    current_version: &str,
) -> Result<UpdateCheckResult, ErrorCode> {
    let release = parse_release_info(json_text)?;
    Ok(release.into_check_result(current_version))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_versions() {
        assert_eq!(parse_version("1.2.3"), Some([1, 2, 3, 0]));
        assert_eq!(parse_version("v1.2.3"), Some([1, 2, 3, 0]));
        assert_eq!(parse_version(" V1.2 "), Some([1, 2, 0, 0]));
        assert_eq!(parse_version("1.2.3.4"), Some([1, 2, 3, 4]));
        assert_eq!(parse_version("1.2.3+build.7"), Some([1, 2, 3, 0]));
        assert_eq!(parse_version(""), None);
        assert_eq!(parse_version("1"), None);
        assert_eq!(parse_version("1.2-beta.1"), None);
        assert_eq!(parse_version("1.2.x"), None);
        assert_eq!(parse_version("1..2"), None);
        assert_eq!(parse_version("+1.2"), None);
        assert_eq!(parse_version("1.2.3.4.5"), None);
        assert_eq!(parse_version("v"), None);
    }

    #[test]
    fn formats_versions() {
        assert_eq!(format_version([1, 2, 3, 0]), "1.2.3");
        assert_eq!(format_version([1, 2, 3, 4]), "1.2.3.4");
        assert_eq!(format_version([0, 0, 0, 0]), "0.0.0");
    }

    #[test]
    fn compares_versions() {
        assert!(is_newer([1, 2, 3, 0], [1, 2, 4, 0]));
        assert!(is_newer([1, 2, 3, 0], [1, 2, 3, 1]));
        assert!(is_newer([1, 2, 3, 0], [1, 3, 0, 0]));
        assert!(!is_newer([1, 2, 3, 0], [1, 2, 3, 0]));
        assert!(!is_newer([1, 2, 3, 0], [1, 2, 2, 9]));
    }

    #[test]
    fn parses_latest_release_with_update_available() {
        let json = r#"{
            "tag_name": "v1.4.0",
            "html_url": "https://github.com/Zenty-Me/screendict/releases/tag/v1.4.0",
            "body": "notes here",
            "draft": false,
            "prerelease": false
        }"#;
        let result = parse_latest_release(json, "1.3.10").unwrap();
        assert_eq!(result.current_version, "1.3.10");
        assert_eq!(result.latest_version, "1.4.0");
        assert!(result.has_update);
        assert!(!result.can_auto_update);
        assert_eq!(
            result.release_url,
            "https://github.com/Zenty-Me/screendict/releases/tag/v1.4.0"
        );
        assert_eq!(result.release_notes, "notes here");
    }

    #[test]
    fn current_version_is_up_to_date_or_newer() {
        let json = r#"{"tag_name":"1.3.10","draft":false,"prerelease":false}"#;
        let result = parse_latest_release(json, "1.3.10").unwrap();
        assert!(!result.has_update);
        assert_eq!(result.release_url, RELEASES_PAGE_URL);
        assert_eq!(result.release_notes, "");

        let result = parse_latest_release(r#"{"tag_name":"1.3.9"}"#, "1.3.10").unwrap();
        assert!(!result.has_update);

        // Invalid current version still returns metadata, just no update notification.
        let result = parse_latest_release(json, "").unwrap();
        assert!(!result.has_update);
        assert_eq!(result.current_version, "");
    }

    #[test]
    fn falls_back_to_release_page_for_untrusted_html_url() {
        let cases = [
            r#"{"tag_name":"1.4.0","html_url":"http://github.com/Zenty-Me/screendict/releases/tag/v1.4.0"}"#,
            r#"{"tag_name":"1.4.0","html_url":"https://evil.example.com/release"}"#,
            r#"{"tag_name":"1.4.0","html_url":123}"#,
            r#"{"tag_name":"1.4.0"}"#,
        ];
        for json in cases {
            let result = parse_latest_release(json, "1.0.0").unwrap();
            assert_eq!(result.release_url, RELEASES_PAGE_URL);
        }
        let result = parse_latest_release(
            r#"{"tag_name":"1.4.0","html_url":"https://GitHub.com/Zenty-Me/screendict/releases/tag/v1.4.0"}"#,
            "1.0.0",
        )
        .unwrap();
        assert_ne!(result.release_url, RELEASES_PAGE_URL);
    }

    #[test]
    fn rejects_draft_prerelease_and_malformed_releases() {
        assert_eq!(
            parse_latest_release(
                r#"{"tag_name":"1.4.0","draft":true}"#,
                "1.0.0"
            )
            .unwrap_err(),
            ErrorCode::Parse
        );
        assert_eq!(
            parse_latest_release(
                r#"{"tag_name":"1.4.0","prerelease":true}"#,
                "1.0.0"
            )
            .unwrap_err(),
            ErrorCode::Parse
        );
        assert_eq!(parse_latest_release("", "1.0.0").unwrap_err(), ErrorCode::Parse);
        assert_eq!(
            parse_latest_release("not json", "1.0.0").unwrap_err(),
            ErrorCode::Parse
        );
        assert_eq!(
            parse_latest_release("[]", "1.0.0").unwrap_err(),
            ErrorCode::Parse
        );
        assert_eq!(
            parse_latest_release(r#"{"tag_name":"bad"}"#, "1.0.0").unwrap_err(),
            ErrorCode::Parse
        );
        assert_eq!(
            parse_latest_release(r#"{"tag_name":123}"#, "1.0.0").unwrap_err(),
            ErrorCode::Parse
        );
    }

    const TEST_SHA: &str = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    fn release_json(asset: Value) -> String {
        serde_json::json!({
            "tag_name": "v2.1.0",
            "html_url": "https://github.com/Zenty-Me/screendict/releases/tag/v2.1.0",
            "body": "",
            "draft": false,
            "prerelease": false,
            "assets": [asset]
        })
        .to_string()
    }

    fn valid_asset() -> Value {
        serde_json::json!({
            "name": "ScreenDict.exe",
            "browser_download_url": "https://github.com/Zenty-Me/screendict/releases/download/v2.1.0/ScreenDict.exe",
            "size": 1024,
            "digest": format!("sha256:{TEST_SHA}")
        })
    }

    #[test]
    fn allows_only_https_github_download_hosts() {
        assert!(is_allowed_download_url(
            "https://github.com/Zenty-Me/screendict/releases/download/v2.1.0/ScreenDict.exe"
        ));
        assert!(is_allowed_download_url(
            "https://objects.githubusercontent.com/github-production-release-asset/1?x=1"
        ));
        assert!(is_allowed_download_url(
            "https://release-assets.githubusercontent.com/asset"
        ));
        for bad in [
            "http://github.com/Zenty-Me/screendict/releases/download/v2.1.0/ScreenDict.exe",
            "http://objects.githubusercontent.com/asset",
            "https://evil.example.com/ScreenDict.exe",
            "https://githubusercontent.com.evil.com/asset",
            "https://evilgithubusercontent.com/asset",
            "",
            "not a url",
        ] {
            assert!(!is_allowed_download_url(bad), "url={bad}");
        }
    }

    #[test]
    fn parses_digest_field_and_body_hash_patterns() {
        assert_eq!(
            parse_digest_sha256(&format!("sha256:{TEST_SHA}")),
            Some(TEST_SHA.to_string())
        );
        assert_eq!(
            parse_digest_sha256(&format!("SHA256:{}", TEST_SHA.to_ascii_uppercase())),
            Some(TEST_SHA.to_string())
        );
        for bad in [
            "".to_string(),
            format!("sha1:{TEST_SHA}"),
            "sha256:1234".to_string(),
            format!("sha256:{}0", TEST_SHA),
            format!("sha256:{}g", &TEST_SHA[..63]),
        ] {
            assert_eq!(parse_digest_sha256(&bad), None, "digest={bad}");
        }

        let same_line_cases = [
            format!("{TEST_SHA}  ScreenDict.exe"),
            format!("{TEST_SHA} *ScreenDict.exe"),
            format!("{TEST_SHA}  screendict.EXE"),
            format!("SHA256: {}", TEST_SHA.to_ascii_uppercase()),
            format!("SHA-256 = {TEST_SHA}"),
            format!("other notes\nSHA256: {TEST_SHA}\nmore notes"),
            format!("{TEST_SHA}  ScreenDict.exe (windows)"),
        ];
        for body in same_line_cases {
            assert_eq!(parse_body_sha256(&body, ASSET_NAME), Some(TEST_SHA.to_string()), "body={body}");
        }

        let missing_cases = [
            format!("{TEST_SHA}  Other.exe").to_string(),
            format!("{TEST_SHA}  ScreenDict.exe.sig"),
            format!("{TEST_SHA}0  ScreenDict.exe"),
            format!("SHA256:\n{TEST_SHA}"),
            format!("ScreenDict.exe: {TEST_SHA}"),
            "no hash here".to_string(),
        ];
        for body in missing_cases {
            assert_eq!(parse_body_sha256(&body, ASSET_NAME), None, "body={body}");
        }
    }

    #[test]
    fn sets_can_auto_update_only_for_newer_release_with_valid_asset() {
        let result = parse_latest_release(&release_json(valid_asset()), "2.0.2").unwrap();
        assert!(result.has_update);
        assert!(result.can_auto_update);
        let serialized = serde_json::to_value(&result).unwrap();
        assert_eq!(serialized["canAutoUpdate"], Value::Bool(true));

        let up_to_date = parse_latest_release(&release_json(valid_asset()), "2.1.0").unwrap();
        assert!(!up_to_date.has_update);
        assert!(!up_to_date.can_auto_update);

        let mut case_insensitive_asset = valid_asset();
        case_insensitive_asset["name"] = Value::String("screendict.EXE".to_string());
        assert!(
            parse_latest_release(&release_json(case_insensitive_asset), "1.0.0")
                .unwrap()
                .can_auto_update
        );

        let mut zero_size = valid_asset();
        zero_size["size"] = Value::from(0);
        assert!(
            !parse_latest_release(&release_json(zero_size), "1.0.0")
                .unwrap()
                .can_auto_update
        );

        let mut max_size = valid_asset();
        max_size["size"] = Value::from(MAX_ASSET_BYTES);
        assert!(
            parse_latest_release(&release_json(max_size), "1.0.0")
                .unwrap()
                .can_auto_update
        );

        let mut no_assets = serde_json::json!({
            "tag_name": "v2.1.0",
            "draft": false,
            "prerelease": false
        });
        let no_assets_result = parse_latest_release(&no_assets.to_string(), "1.0.0").unwrap();
        assert!(no_assets_result.has_update);
        assert!(!no_assets_result.can_auto_update);
        no_assets["assets"] = Value::Array(Vec::new());
        assert!(
            !parse_latest_release(&no_assets.to_string(), "1.0.0")
                .unwrap()
                .can_auto_update
        );

        let mut bad_cases: Vec<Value> = Vec::new();
        let mut wrong_name = valid_asset();
        wrong_name["name"] = Value::String("Other.exe".to_string());
        bad_cases.push(wrong_name);
        let mut wrong_host = valid_asset();
        wrong_host["browser_download_url"] = Value::String("https://evil.example.com/ScreenDict.exe".to_string());
        bad_cases.push(wrong_host);
        let mut http_url = valid_asset();
        http_url["browser_download_url"] = Value::String("http://github.com/a/ScreenDict.exe".to_string());
        bad_cases.push(http_url);
        let mut oversized = valid_asset();
        oversized["size"] = Value::from(MAX_ASSET_BYTES + 1);
        bad_cases.push(oversized);
        let mut missing_size = valid_asset();
        missing_size.as_object_mut().unwrap().remove("size");
        bad_cases.push(missing_size);
        let mut bad_digest = valid_asset();
        bad_digest["digest"] = Value::String("md5:abc".to_string());
        bad_cases.push(bad_digest);
        let mut not_uploaded = valid_asset();
        not_uploaded["state"] = Value::String("starter".to_string());
        bad_cases.push(not_uploaded);

        for asset in bad_cases {
            let result = parse_latest_release(&release_json(asset.clone()), "1.0.0").unwrap();
            assert!(result.has_update, "asset={asset}");
            assert!(!result.can_auto_update, "asset={asset}");
        }
    }

    #[test]
    fn falls_back_to_release_body_digest_when_asset_digest_is_missing() {
        let mut asset = valid_asset();
        asset.as_object_mut().unwrap().remove("digest");
        let json = serde_json::json!({
            "tag_name": "v2.1.0",
            "body": format!("Release notes\n{TEST_SHA}  ScreenDict.exe\n"),
            "assets": [asset]
        })
        .to_string();
        let release = parse_release_info(&json).unwrap();
        assert_eq!(release.asset.unwrap().sha256, TEST_SHA);

        // Asset digest wins over a conflicting release body hash.
        let mut asset = valid_asset();
        asset["digest"] = Value::String(format!("sha256:{}", "0".repeat(64)));
        let json = serde_json::json!({
            "tag_name": "v2.1.0",
            "body": format!("{TEST_SHA}  ScreenDict.exe"),
            "assets": [asset]
        })
        .to_string();
        let release = parse_release_info(&json).unwrap();
        assert_eq!(release.asset.unwrap().sha256, "0".repeat(64));
    }

    #[test]
    fn validates_download_size_and_sha256() {
        let payload = b"MZ test payload";
        let payload_hash = sha256_bytes_hex(payload);
        assert!(
            validate_download_bytes(payload, payload.len() as u64, &payload_hash).is_ok()
        );
        assert!(validate_download_bytes(
            payload,
            payload.len() as u64,
            &payload_hash.to_ascii_uppercase()
        )
        .is_ok());
        assert!(validate_download_bytes(payload, 0, &payload_hash).is_ok());

        let empty_error = validate_download_bytes(b"", 0, &sha256_bytes_hex(b"")).unwrap_err();
        assert!(empty_error.contains("为空"));

        let not_exe = b"<html>";
        let not_exe_error =
            validate_download_bytes(not_exe, not_exe.len() as u64, &sha256_bytes_hex(not_exe))
                .unwrap_err();
        assert!(not_exe_error.contains("Windows 可执行文件"));

        let size_error =
            validate_download_bytes(payload, payload.len() as u64 + 1, &payload_hash)
                .unwrap_err();
        assert!(size_error.contains("大小校验失败"));

        let hash_error = validate_download_bytes(b"MZ bad", 6, &"0".repeat(64)).unwrap_err();
        assert!(hash_error.contains("校验失败"));

        let mut oversized = vec![b'0'; (MAX_ASSET_BYTES + 1) as usize];
        oversized[..2].copy_from_slice(b"MZ");
        let limit_error =
            validate_download_bytes(&oversized, MAX_ASSET_BYTES + 1, TEST_SHA).unwrap_err();
        assert!(limit_error.contains("超过"));
    }

    #[test]
    fn selects_asset_from_mixed_asset_list() {
        let json = serde_json::json!({
            "tag_name": "v2.1.0",
            "assets": [
                {
                    "name": "ScreenDict.exe",
                    "browser_download_url": "https://evil.example.com/ScreenDict.exe",
                    "size": 10,
                    "digest": format!("sha256:{TEST_SHA}")
                },
                {
                    "name": "notes.txt",
                    "browser_download_url": "https://github.com/a/notes.txt",
                    "size": 10,
                    "digest": format!("sha256:{TEST_SHA}")
                },
                valid_asset()
            ]
        })
        .to_string();
        let release = parse_release_info(&json).unwrap();
        assert_eq!(release.asset.unwrap().size, 1024);
    }

    #[test]
    fn select_update_asset_rejects_incomplete_or_non_newer_updates() {
        let release = parse_release_info(&release_json(valid_asset())).unwrap();
        let asset = select_update_asset("2.0.2", &release).unwrap();
        assert_eq!(asset.sha256, TEST_SHA);

        assert_eq!(
            select_update_asset("2.1.0", &release).unwrap_err(),
            "当前已是最新版本"
        );
        assert!(select_update_asset("bad", &release)
            .unwrap_err()
            .contains("无法识别当前版本"));

        let no_asset = parse_release_info(
            r#"{"tag_name":"v2.1.0","assets":[]}"#,
        )
        .unwrap();
        assert!(select_update_asset("2.0.2", &no_asset)
            .unwrap_err()
            .contains("手动下载"));
    }

    #[test]
    fn detects_github_rate_limit_responses() {
        assert!(is_rate_limited_response(403, ErrorCode::AuthFailed, b""));
        assert!(is_rate_limited_response(
            403,
            ErrorCode::AuthFailed,
            b"{\"message\":\"API Rate Limit exceeded\"}"
        ));
        assert!(!is_rate_limited_response(
            403,
            ErrorCode::AuthFailed,
            b"{\"message\":\"Forbidden\"}"
        ));
        assert!(is_rate_limited_response(429, ErrorCode::RateLimited, b""));
        assert!(is_rate_limited_response(200, ErrorCode::RateLimited, b""));
        assert!(!is_rate_limited_response(200, ErrorCode::None, b""));
    }
}
