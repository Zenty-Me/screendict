use serde_json::Value;
use tokio_util::sync::CancellationToken;
use url::Url;

use crate::core::contracts::{ErrorCode, UpdateCheckResult};

use super::http::{decode_utf8, HttpTransport};

const LATEST_RELEASE_API_URL: &str =
    "https://api.github.com/repos/Zenty-Me/screendict/releases/latest";
const RELEASES_PAGE_URL: &str = "https://github.com/Zenty-Me/screendict/releases/latest";
const CHECK_CONNECT_TIMEOUT_MS: u64 = 5000;
const CHECK_TOTAL_TIMEOUT_MS: u64 = 12000;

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

pub async fn check_for_update(
    http: &HttpTransport,
    current_version: &str,
    cancel: CancellationToken,
) -> Result<UpdateCheckResult, ErrorCode> {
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
            &cancel,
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

    parse_latest_release(&decode_utf8(&response.body), current_version)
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

pub fn parse_latest_release(
    json_text: &str,
    current_version: &str,
) -> Result<UpdateCheckResult, ErrorCode> {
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

    let has_update = parse_version(current_version.trim())
        .map(|current| is_newer(current, latest))
        .unwrap_or(false);

    Ok(UpdateCheckResult {
        current_version: current_version.trim().to_string(),
        latest_version: format_version(latest),
        has_update,
        release_url,
        release_notes,
    })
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
