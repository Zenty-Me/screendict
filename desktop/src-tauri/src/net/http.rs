use std::collections::HashMap;
use std::sync::Mutex;
use std::time::{Duration, Instant};

use md5::Md5;
use reqwest::Method;
use sha2::{Digest, Sha256};
use tokio_util::sync::CancellationToken;
use url::{Host, Url};

use crate::core::contracts::ErrorCode;

pub const BROWSER_USER_AGENT: &str =
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36";

pub const DEFAULT_CONNECT_TIMEOUT_MS: u64 = 2000;
pub const DEFAULT_TOTAL_TIMEOUT_MS: u64 = 4000;

#[derive(Debug, Clone)]
pub struct HttpResponseData {
    pub status: u16,
    pub content_type: String,
    pub body: Vec<u8>,
    pub error: ErrorCode,
    pub net_ms: f64,
}

impl HttpResponseData {
    fn failure(error: ErrorCode, net_ms: f64) -> Self {
        Self {
            status: 0,
            content_type: String::new(),
            body: Vec::new(),
            error,
            net_ms,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BoundedDownloadError {
    TooLarge,
    RedirectBlocked,
    Request(ErrorCode),
}

/// Shared HTTP transport with two pooled reqwest clients:
/// the default client honors the system proxy, while loopback hosts always bypass it so local
/// Ollama / LM Studio keep working when a system proxy is enabled.
pub struct HttpTransport {
    default_client: reqwest::Client,
    no_proxy_client: reqwest::Client,
    clients_by_connect_timeout: Mutex<ClientCache>,
}

struct ClientCache {
    clients: HashMap<(bool, u64), reqwest::Client>,
    last_proxy_sig: String,
}

impl ClientCache {
    fn maybe_refresh_proxy(&mut self, current_sig: String) {
        if current_sig == self.last_proxy_sig {
            return;
        }
        self.clients.retain(|(no_proxy, _), _| *no_proxy);
        self.last_proxy_sig = current_sig;
    }
}

#[cfg(windows)]
fn current_system_proxy_signature() -> String {
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::ERROR_SUCCESS;
    use windows::Win32::System::Registry::{
        RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_CURRENT_USER, KEY_QUERY_VALUE,
        REG_DWORD, REG_EXPAND_SZ, REG_SZ,
    };

    const INTERNET_SETTINGS: &str = "Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings";

    fn to_wide(text: &str) -> Vec<u16> {
        text.encode_utf16().chain(core::iter::once(0)).collect()
    }

    fn query_string(key: HKEY, name: &str) -> Option<String> {
        let wide_name = to_wide(name);
        unsafe {
            let mut value_type = REG_SZ;
            let mut size = 0u32;
            let status = RegQueryValueExW(
                key,
                PCWSTR(wide_name.as_ptr()),
                None,
                Some(&mut value_type),
                None,
                Some(&mut size),
            );
            if status != ERROR_SUCCESS
                || (value_type != REG_SZ && value_type != REG_EXPAND_SZ)
                || size < 2
            {
                return None;
            }
            let mut buffer = vec![0u16; (size as usize).div_ceil(2)];
            let status = RegQueryValueExW(
                key,
                PCWSTR(wide_name.as_ptr()),
                None,
                Some(&mut value_type),
                Some(buffer.as_mut_ptr() as *mut u8),
                Some(&mut size),
            );
            if status != ERROR_SUCCESS {
                return None;
            }
            buffer.truncate((size as usize).div_ceil(2).min(buffer.len()));
            while buffer.last() == Some(&0) {
                buffer.pop();
            }
            Some(String::from_utf16_lossy(&buffer))
        }
    }

    fn query_dword(key: HKEY, name: &str) -> Option<u32> {
        let wide_name = to_wide(name);
        unsafe {
            let mut value_type = REG_DWORD;
            let mut data = 0u32;
            let mut size = std::mem::size_of::<u32>() as u32;
            let status = RegQueryValueExW(
                key,
                PCWSTR(wide_name.as_ptr()),
                None,
                Some(&mut value_type),
                Some((&mut data as *mut u32).cast::<u8>()),
                Some(&mut size),
            );
            if status == ERROR_SUCCESS && value_type == REG_DWORD && size == 4 {
                Some(data)
            } else {
                None
            }
        }
    }

    let subkey = to_wide(INTERNET_SETTINGS);
    unsafe {
        let mut key = HKEY::default();
        if RegOpenKeyExW(
            HKEY_CURRENT_USER,
            PCWSTR(subkey.as_ptr()),
            None,
            KEY_QUERY_VALUE,
            &mut key,
        ) != ERROR_SUCCESS
        {
            return String::new();
        }
        let enable = query_dword(key, "ProxyEnable");
        let server = query_string(key, "ProxyServer");
        let override_list = query_string(key, "ProxyOverride");
        let autoconfig = query_string(key, "AutoConfigURL");
        let _ = RegCloseKey(key);
        format!("{enable:?}|{server:?}|{override_list:?}|{autoconfig:?}")
    }
}

#[cfg(not(windows))]
fn current_system_proxy_signature() -> String {
    String::new()
}

fn build_client(no_proxy: bool, connect_timeout_ms: u64) -> reqwest::Client {
    let mut builder = reqwest::Client::builder()
        .connect_timeout(Duration::from_millis(connect_timeout_ms))
        .redirect(reqwest::redirect::Policy::custom(|attempt| {
            let previous_schemes: Vec<&str> = attempt
                .previous()
                .iter()
                .map(|url| url.scheme())
                .collect();
            match validate_redirect_hop(
                &previous_schemes,
                attempt.url(),
                attempt.previous().len(),
            ) {
                Ok(()) => attempt.follow(),
                Err(reason) => attempt.error(reason),
            }
        }));
    if no_proxy {
        builder = builder.no_proxy();
    }
    builder.build().expect("failed to build HTTP client")
}

fn build_update_download_client(
    connect_timeout_ms: u64,
    allow_redirect_url: fn(&str) -> bool,
) -> reqwest::Client {
    reqwest::Client::builder()
        .connect_timeout(Duration::from_millis(connect_timeout_ms))
        .redirect(reqwest::redirect::Policy::custom(move |attempt| {
            let previous_schemes: Vec<&str> = attempt
                .previous()
                .iter()
                .map(|url| url.scheme())
                .collect();
            if let Err(reason) = validate_redirect_hop(
                &previous_schemes,
                attempt.url(),
                attempt.previous().len(),
            ) {
                return attempt.error(reason);
            }
            if !allow_redirect_url(attempt.url().as_str()) {
                return attempt.error("redirect to disallowed update host");
            }
            attempt.follow()
        }))
        .build()
        .expect("failed to build HTTP client")
}

impl HttpTransport {
    pub fn new() -> Self {
        let default_client = build_client(false, DEFAULT_CONNECT_TIMEOUT_MS);
        let no_proxy_client = build_client(true, DEFAULT_CONNECT_TIMEOUT_MS);
        Self {
            default_client,
            no_proxy_client,
            clients_by_connect_timeout: Mutex::new(ClientCache {
                clients: HashMap::new(),
                last_proxy_sig: current_system_proxy_signature(),
            }),
        }
    }

    pub fn client_for_url(&self, url: &str) -> &reqwest::Client {
        if is_loopback_url(url) {
            &self.no_proxy_client
        } else {
            &self.default_client
        }
    }

    fn client_for(&self, url: &str, connect_timeout_ms: u64) -> reqwest::Client {
        let no_proxy = is_loopback_url(url);
        let mut cache = self
            .clients_by_connect_timeout
            .lock()
            .expect("HTTP client cache poisoned");
        if !no_proxy {
            cache.maybe_refresh_proxy(current_system_proxy_signature());
        }
        cache
            .clients
            .entry((no_proxy, connect_timeout_ms))
            .or_insert_with(|| build_client(no_proxy, connect_timeout_ms))
            .clone()
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn send(
        &self,
        method: Method,
        url: &str,
        headers: &[(&str, &str)],
        body: Option<&[u8]>,
        content_type: Option<&str>,
        connect_timeout_ms: u64,
        total_timeout_ms: u64,
        cancel: &CancellationToken,
    ) -> HttpResponseData {
        let started = Instant::now();
        if cancel.is_cancelled() {
            return HttpResponseData::failure(ErrorCode::Timeout, elapsed_ms(started));
        }

        let connect = if connect_timeout_ms == 0 {
            DEFAULT_CONNECT_TIMEOUT_MS
        } else {
            connect_timeout_ms
        };
        let total = if total_timeout_ms == 0 {
            DEFAULT_TOTAL_TIMEOUT_MS
        } else {
            total_timeout_ms
        };
        let connect = connect.min(total);

        let client = self.client_for(url, connect);
        let mut builder = client
            .request(method, url)
            .timeout(Duration::from_millis(total));
        for (name, value) in headers {
            builder = builder.header(*name, *value);
        }
        if let Some(ct) = content_type {
            builder = builder.header(reqwest::header::CONTENT_TYPE, ct);
        }
        if let Some(bytes) = body {
            builder = builder.body(bytes.to_vec());
        }

        let request = match builder.build() {
            Ok(request) => request,
            Err(_) => return HttpResponseData::failure(ErrorCode::Network, elapsed_ms(started)),
        };

        let response = tokio::select! {
            biased;
            _ = cancel.cancelled() => {
                return HttpResponseData::failure(ErrorCode::Timeout, elapsed_ms(started));
            }
            result = client.execute(request) => result,
        };
        let response = match response {
            Ok(response) => response,
            Err(err) => {
                let error = classify_reqwest_error(&err, started.elapsed(), total);
                return HttpResponseData::failure(error, elapsed_ms(started));
            }
        };

        let status = response.status().as_u16();
        let content_type = response
            .headers()
            .get(reqwest::header::CONTENT_TYPE)
            .and_then(|value| value.to_str().ok())
            .unwrap_or("")
            .to_string();

        let body_future = response.bytes();
        tokio::pin!(body_future);
        let bytes = tokio::select! {
            biased;
            _ = cancel.cancelled() => {
                return HttpResponseData::failure(ErrorCode::Timeout, elapsed_ms(started));
            }
            result = &mut body_future => result,
        };
        let body = match bytes {
            Ok(bytes) => bytes.to_vec(),
            Err(err) => {
                let error = classify_reqwest_error(&err, started.elapsed(), total);
                return HttpResponseData::failure(error, elapsed_ms(started));
            }
        };

        HttpResponseData {
            status,
            content_type,
            body,
            error: classify_status(status),
            net_ms: elapsed_ms(started),
        }
    }

    pub async fn get(
        &self,
        url: &str,
        headers: &[(&str, &str)],
        connect_timeout_ms: u64,
        total_timeout_ms: u64,
        cancel: &CancellationToken,
    ) -> HttpResponseData {
        self.send(
            Method::GET,
            url,
            headers,
            None,
            None,
            connect_timeout_ms,
            total_timeout_ms,
            cancel,
        )
        .await
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn post(
        &self,
        url: &str,
        headers: &[(&str, &str)],
        body: &[u8],
        content_type: &str,
        connect_timeout_ms: u64,
        total_timeout_ms: u64,
        cancel: &CancellationToken,
    ) -> HttpResponseData {
        self.send(
            Method::POST,
            url,
            headers,
            Some(body),
            Some(content_type),
            connect_timeout_ms,
            total_timeout_ms,
            cancel,
        )
        .await
    }

    /// Streams a GET response with a hard body limit and redirect-host allowlist.
    #[allow(clippy::too_many_arguments)]
    pub async fn get_bounded(
        &self,
        url: &str,
        headers: &[(&str, &str)],
        connect_timeout_ms: u64,
        total_timeout_ms: u64,
        max_bytes: usize,
        cancel: &CancellationToken,
        allow_redirect_url: fn(&str) -> bool,
    ) -> Result<HttpResponseData, BoundedDownloadError> {
        let started = Instant::now();
        if cancel.is_cancelled() {
            return Err(BoundedDownloadError::Request(ErrorCode::Timeout));
        }

        let connect = if connect_timeout_ms == 0 {
            DEFAULT_CONNECT_TIMEOUT_MS
        } else {
            connect_timeout_ms
        };
        let total = if total_timeout_ms == 0 {
            DEFAULT_TOTAL_TIMEOUT_MS
        } else {
            total_timeout_ms
        };
        let connect = connect.min(total);

        let client = build_update_download_client(connect, allow_redirect_url);
        let mut builder = client
            .request(Method::GET, url)
            .timeout(Duration::from_millis(total));
        for (name, value) in headers {
            builder = builder.header(*name, *value);
        }
        let request = builder
            .build()
            .map_err(|_| BoundedDownloadError::Request(ErrorCode::Network))?;

        let response = tokio::select! {
            biased;
            _ = cancel.cancelled() => {
                return Err(BoundedDownloadError::Request(ErrorCode::Timeout));
            }
            result = client.execute(request) => result,
        };
        let mut response = match response {
            Ok(response) => response,
            Err(err) => {
                if err.is_redirect() {
                    return Err(BoundedDownloadError::RedirectBlocked);
                }
                let error = classify_reqwest_error(&err, started.elapsed(), total);
                return Err(BoundedDownloadError::Request(error));
            }
        };

        let status = response.status().as_u16();
        let content_type = response
            .headers()
            .get(reqwest::header::CONTENT_TYPE)
            .and_then(|value| value.to_str().ok())
            .unwrap_or("")
            .to_string();
        if response
            .content_length()
            .is_some_and(|length| length > max_bytes as u64)
        {
            return Err(BoundedDownloadError::TooLarge);
        }

        let mut body = Vec::new();
        loop {
            let chunk_future = response.chunk();
            tokio::pin!(chunk_future);
            let chunk = tokio::select! {
                biased;
                _ = cancel.cancelled() => {
                    return Err(BoundedDownloadError::Request(ErrorCode::Timeout));
                }
                result = &mut chunk_future => result,
            };
            match chunk {
                Ok(Some(bytes)) => {
                    if !append_bounded_body(&mut body, &bytes, max_bytes) {
                        return Err(BoundedDownloadError::TooLarge);
                    }
                }
                Ok(None) => break,
                Err(err) => {
                    let error = classify_reqwest_error(&err, started.elapsed(), total);
                    return Err(BoundedDownloadError::Request(error));
                }
            }
        }

        Ok(HttpResponseData {
            status,
            content_type,
            body,
            error: classify_status(status),
            net_ms: elapsed_ms(started),
        })
    }
}

fn append_bounded_body(body: &mut Vec<u8>, chunk: &[u8], max_bytes: usize) -> bool {
    match body.len().checked_add(chunk.len()) {
        Some(total) if total <= max_bytes => {
            body.extend_from_slice(chunk);
            true
        }
        _ => false,
    }
}

impl Default for HttpTransport {
    fn default() -> Self {
        Self::new()
    }
}

fn elapsed_ms(started: Instant) -> f64 {
    started.elapsed().as_secs_f64() * 1000.0
}

fn is_loopback_host(host: Option<Host<&str>>) -> bool {
    match host {
        Some(Host::Domain(name)) => name.eq_ignore_ascii_case("localhost"),
        Some(Host::Ipv4(ip)) => ip.is_loopback(),
        Some(Host::Ipv6(ip)) => ip == std::net::Ipv6Addr::LOCALHOST,
        None => false,
    }
}

/// True for the loopback hosts that local model servers bind to.
pub fn is_loopback_url(url: &str) -> bool {
    let Ok(parsed) = Url::parse(url) else {
        return false;
    };
    is_loopback_host(parsed.host())
}

pub fn validate_redirect_hop(
    prev_schemes: &[&str],
    next: &Url,
    hop_count: usize,
) -> Result<(), &'static str> {
    if hop_count > 10 {
        return Err("too many redirects");
    }
    if next.scheme() == "http" && !is_loopback_host(next.host()) {
        return Err("redirect to non-loopback http blocked");
    }
    if prev_schemes.last().is_some_and(|scheme| *scheme == "https")
        && next.scheme() == "http"
    {
        return Err("HTTPS to HTTP redirect blocked");
    }
    Ok(())
}

pub fn classify_status(status: u16) -> ErrorCode {
    match status {
        200..=299 => ErrorCode::None,
        401 | 403 | 429 => ErrorCode::RateLimited,
        500..=599 => ErrorCode::Network,
        _ => ErrorCode::HttpRejected,
    }
}

pub fn classify_reqwest_error(
    err: &reqwest::Error,
    elapsed: Duration,
    timeout_ms: u64,
) -> ErrorCode {
    if err.is_timeout() || elapsed.as_millis() as u64 >= timeout_ms {
        ErrorCode::Timeout
    } else {
        ErrorCode::Network
    }
}

pub fn decode_utf8(body: &[u8]) -> String {
    let bytes = if body.len() >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF {
        &body[3..]
    } else {
        body
    };
    String::from_utf8_lossy(bytes).into_owned()
}

/// Equivalent of `Uri.EscapeDataString` used by the C# providers.
pub fn encode_component(value: &str) -> String {
    url::form_urlencoded::byte_serialize(value.as_bytes()).collect()
}

pub fn md5_raw(text: &str) -> [u8; 16] {
    let digest = Md5::digest(text.as_bytes());
    let mut out = [0u8; 16];
    out.copy_from_slice(&digest);
    out
}

pub fn md5_hex(text: &str) -> String {
    hex::encode(md5_raw(text))
}

pub fn sha256_hex(text: &str) -> String {
    hex::encode(Sha256::digest(text.as_bytes()))
}

pub fn sha256_bytes_hex(bytes: &[u8]) -> String {
    hex::encode(Sha256::digest(bytes))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn detects_loopback_hosts() {
        assert!(is_loopback_url("http://localhost:11434/v1/chat/completions"));
        assert!(is_loopback_url("http://LOCALHOST:1234"));
        assert!(is_loopback_url("http://127.0.0.1:8080/"));
        assert!(is_loopback_url("https://[::1]:9443/v1"));
        assert!(!is_loopback_url("https://api.openai.com/v1/chat/completions"));
        assert!(!is_loopback_url("https://localhost.example.com/"));
        assert!(!is_loopback_url("not a url"));
    }

    #[test]
    fn redirect_hop_policy_blocks_remote_http_downgrades_and_excess_hops() {
        let loopback_http = Url::parse("http://127.0.0.1:8080/next").unwrap();
        let remote_http = Url::parse("http://example.com/next").unwrap();
        let remote_https = Url::parse("https://api.example.com/next").unwrap();

        assert!(validate_redirect_hop(&["http"], &loopback_http, 1).is_ok());
        assert!(validate_redirect_hop(&["http"], &remote_http, 1).is_err());
        assert!(validate_redirect_hop(&["https"], &remote_https, 1).is_ok());
        assert!(validate_redirect_hop(&["https"], &loopback_http, 1).is_err());
        assert!(validate_redirect_hop(&["https"], &remote_http, 1).is_err());
        assert!(validate_redirect_hop(&["http"], &loopback_http, 9).is_ok());
        assert!(validate_redirect_hop(&["http"], &loopback_http, 10).is_ok());
        assert!(validate_redirect_hop(&["http"], &loopback_http, 11).is_err());
    }

    #[test]
    fn selects_no_proxy_client_for_loopback_only() {
        let transport = HttpTransport::new();
        let local = transport.client_for_url("http://localhost:11434/v1/chat/completions");
        let local_ip = transport.client_for_url("http://127.0.0.1:11434/v1/chat/completions");
        let remote = transport.client_for_url("https://api.openai.com/v1/chat/completions");
        assert!(std::ptr::eq(local, local_ip));
        assert!(!std::ptr::eq(local, remote));
    }

    #[test]
    fn proxy_signature_change_evicts_only_proxied_clients() {
        let mut cache = ClientCache {
            clients: HashMap::from([
                ((false, 2_000), build_client(false, 2_000)),
                ((true, 2_000), build_client(true, 2_000)),
            ]),
            last_proxy_sig: "sig-a".to_string(),
        };

        cache.maybe_refresh_proxy("sig-a".to_string());
        assert!(cache.clients.contains_key(&(false, 2_000)));
        assert!(cache.clients.contains_key(&(true, 2_000)));

        cache.maybe_refresh_proxy("sig-b".to_string());
        assert!(!cache.clients.contains_key(&(false, 2_000)));
        assert!(cache.clients.contains_key(&(true, 2_000)));
        assert_eq!(cache.last_proxy_sig, "sig-b");
    }

    #[test]
    fn classifies_http_statuses() {
        assert_eq!(classify_status(200), ErrorCode::None);
        assert_eq!(classify_status(204), ErrorCode::None);
        assert_eq!(classify_status(429), ErrorCode::RateLimited);
        assert_eq!(classify_status(401), ErrorCode::RateLimited);
        assert_eq!(classify_status(403), ErrorCode::RateLimited);
        assert_eq!(classify_status(400), ErrorCode::HttpRejected);
        assert_eq!(classify_status(404), ErrorCode::HttpRejected);
        assert_eq!(classify_status(500), ErrorCode::Network);
        assert_eq!(classify_status(503), ErrorCode::Network);
        assert_eq!(classify_status(302), ErrorCode::HttpRejected);
    }

    #[test]
    fn bounded_body_append_enforces_limit() {
        let mut body = Vec::new();
        assert!(append_bounded_body(&mut body, b"ab", 4));
        assert!(append_bounded_body(&mut body, b"cd", 4));
        assert!(!append_bounded_body(&mut body, b"e", 4));
        assert_eq!(body, b"abcd");
    }

    #[test]
    fn decodes_utf8_with_bom() {
        assert_eq!(decode_utf8(b"\xEF\xBB\xBFhello"), "hello");
        assert_eq!(decode_utf8(b"hello"), "hello");
    }

    #[test]
    fn hashes_match_known_vectors() {
        assert_eq!(md5_hex(""), "d41d8cd98f00b204e9800998ecf8427e");
        assert_eq!(
            sha256_hex("abc"),
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
    }

    #[tokio::test]
    async fn cancelled_request_returns_timeout_immediately() {
        let transport = HttpTransport::new();
        let cancel = CancellationToken::new();
        cancel.cancel();
        let response = transport
            .get(
                "http://127.0.0.1:1/",
                &[],
                DEFAULT_CONNECT_TIMEOUT_MS,
                DEFAULT_TOTAL_TIMEOUT_MS,
                &cancel,
            )
            .await;
        assert_eq!(response.error, ErrorCode::Timeout);
        assert_eq!(response.status, 0);
    }
}
