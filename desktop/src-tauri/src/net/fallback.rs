use std::future::Future;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use async_trait::async_trait;
use tokio_util::sync::CancellationToken;

use crate::core::contracts::{ErrorCode, LookupResult, SentenceProvider, TextPair};

pub const DEFAULT_TOTAL_BUDGET_MS: u64 = 5000;
pub const DEFAULT_PRIMARY_TIMEOUT_MS: u64 = 2500;
pub const DEFAULT_COOLDOWN_THRESHOLD: u32 = 2;
pub const DEFAULT_COOLDOWN_MS: u64 = 60_000;
const FALLBACK_MIN_REMAINING_MS: u64 = 400;

struct FallbackState {
    consecutive_failures: u32,
    cooldown_until: Option<Instant>,
}

/// Tries the primary sentence provider within a bounded budget and falls back to the secondary
/// provider on transient/rate-limit/rejection failures, with a lightweight cooldown circuit breaker.
pub struct FallbackSentenceProvider {
    primary: Arc<dyn SentenceProvider>,
    fallback: Arc<dyn SentenceProvider>,
    cache_id: String,
    total_budget_ms: u64,
    primary_timeout_ms: u64,
    cooldown_threshold: u32,
    cooldown_ms: u64,
    gate: Mutex<FallbackState>,
}

impl FallbackSentenceProvider {
    pub fn new(
        primary: Arc<dyn SentenceProvider>,
        fallback: Arc<dyn SentenceProvider>,
        cache_id: impl Into<String>,
    ) -> Self {
        Self {
            primary,
            fallback,
            cache_id: cache_id.into(),
            total_budget_ms: DEFAULT_TOTAL_BUDGET_MS,
            primary_timeout_ms: DEFAULT_PRIMARY_TIMEOUT_MS,
            cooldown_threshold: DEFAULT_COOLDOWN_THRESHOLD,
            cooldown_ms: DEFAULT_COOLDOWN_MS,
            gate: Mutex::new(FallbackState {
                consecutive_failures: 0,
                cooldown_until: None,
            }),
        }
    }

    async fn execute_with_fallback<T, FutP, FutF>(
        &self,
        run_primary: impl FnOnce(CancellationToken) -> FutP,
        run_fallback: impl FnOnce(CancellationToken) -> FutF,
        cancel: CancellationToken,
    ) -> LookupResult<T>
    where
        T: Send,
        FutP: Future<Output = LookupResult<T>> + Send,
        FutF: Future<Output = LookupResult<T>> + Send,
    {
        if self.is_in_cooldown() {
            return run_fallback(cancel).await;
        }

        let remaining = self.total_budget_ms;
        if remaining == 0 {
            return LookupResult::err(ErrorCode::Timeout, 0.0, 0.0);
        }

        let primary_budget_ms = self.primary_timeout_ms.min(remaining);
        let started = Instant::now();
        let first = run_primary_bounded(run_primary, primary_budget_ms, &cancel).await;
        self.record_primary_outcome(first.error);

        if first.error == ErrorCode::None || !should_fallback(first.error) {
            return first;
        }

        let elapsed = started.elapsed().as_millis() as u64;
        if self.total_budget_ms.saturating_sub(elapsed) <= FALLBACK_MIN_REMAINING_MS {
            return first;
        }

        let mut second = run_fallback(cancel).await;
        second.net_ms += first.net_ms;
        second.decode_ms += first.decode_ms;
        second
    }

    fn is_in_cooldown(&self) -> bool {
        let state = self.gate.lock().unwrap();
        state
            .cooldown_until
            .is_some_and(|until| Instant::now() < until)
    }

    fn record_primary_outcome(&self, error: ErrorCode) {
        let mut state = self.gate.lock().unwrap();
        if error == ErrorCode::None {
            state.consecutive_failures = 0;
            state.cooldown_until = None;
            return;
        }
        if !is_cooldown_failure(error) {
            return;
        }

        let now = Instant::now();
        let cooldown = Duration::from_millis(self.cooldown_ms);
        if state.cooldown_until.is_some_and(|until| now >= until) {
            // Single probe after cooldown failed: stay in cooldown.
            state.cooldown_until = Some(now + cooldown);
            return;
        }
        state.consecutive_failures = state.consecutive_failures.saturating_add(1);
        if self.cooldown_ms > 0 && state.consecutive_failures >= self.cooldown_threshold {
            state.cooldown_until = Some(now + cooldown);
        }
    }
}

async fn run_primary_bounded<T, Fut>(
    run_primary: impl FnOnce(CancellationToken) -> Fut,
    budget_ms: u64,
    cancel: &CancellationToken,
) -> LookupResult<T>
where
    Fut: Future<Output = LookupResult<T>>,
{
    let started = Instant::now();
    let child = cancel.child_token();
    let future = run_primary(child.clone());
    tokio::pin!(future);
    let error = tokio::select! {
        result = &mut future => return result,
        _ = tokio::time::sleep(Duration::from_millis(budget_ms)) => ErrorCode::Timeout,
        _ = cancel.cancelled() => ErrorCode::Timeout,
    };
    child.cancel();
    LookupResult::err(error, started.elapsed().as_secs_f64() * 1000.0, 0.0)
}

fn is_cooldown_failure(error: ErrorCode) -> bool {
    matches!(
        error,
        ErrorCode::Timeout | ErrorCode::Network | ErrorCode::RateLimited
    )
}

fn should_fallback(error: ErrorCode) -> bool {
    matches!(
        error,
        ErrorCode::Network
            | ErrorCode::Timeout
            | ErrorCode::RateLimited
            | ErrorCode::HttpRejected
            | ErrorCode::Parse
    )
}

#[async_trait]
impl SentenceProvider for FallbackSentenceProvider {
    fn cache_id(&self) -> &str {
        &self.cache_id
    }

    fn total_budget_ms(&self) -> u64 {
        self.total_budget_ms
    }

    async fn translate(&self, text: &str, cancel: CancellationToken) -> LookupResult<String> {
        self.execute_with_fallback(
            |token| self.primary.translate(text, token),
            |token| self.fallback.translate(text, token),
            cancel,
        )
        .await
    }

    async fn translate_to_chinese_paragraphs(
        &self,
        text: &str,
        cancel: CancellationToken,
    ) -> LookupResult<Vec<TextPair>> {
        self.execute_with_fallback(
            |token| self.primary.translate_to_chinese_paragraphs(text, token),
            |token| self.fallback.translate_to_chinese_paragraphs(text, token),
            cancel,
        )
        .await
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::VecDeque;
    use std::sync::atomic::{AtomicUsize, Ordering};

    #[derive(Clone)]
    enum Behavior {
        Ok(&'static str),
        Err(ErrorCode),
        Delay(u64),
    }

    struct FakeProvider {
        id: &'static str,
        behaviors: Mutex<VecDeque<Behavior>>,
        calls: AtomicUsize,
    }

    impl FakeProvider {
        fn new(id: &'static str, behaviors: impl IntoIterator<Item = Behavior>) -> Arc<Self> {
            Arc::new(Self {
                id,
                behaviors: Mutex::new(behaviors.into_iter().collect()),
                calls: AtomicUsize::new(0),
            })
        }

        fn calls(&self) -> usize {
            self.calls.load(Ordering::SeqCst)
        }
    }

    #[async_trait]
    impl SentenceProvider for FakeProvider {
        fn cache_id(&self) -> &str {
            self.id
        }

        async fn translate(&self, text: &str, cancel: CancellationToken) -> LookupResult<String> {
            self.calls.fetch_add(1, Ordering::SeqCst);
            let behavior = self
                .behaviors
                .lock()
                .unwrap()
                .pop_front()
                .unwrap_or(Behavior::Err(ErrorCode::Network));
            match behavior {
                Behavior::Ok(value) => LookupResult::ok(
                    format!("{value}:{text}"),
                    self.id,
                    10.0,
                    1.0,
                ),
                Behavior::Err(error) => LookupResult::err(error, 10.0, 1.0),
                Behavior::Delay(ms) => {
                    tokio::select! {
                        _ = tokio::time::sleep(Duration::from_millis(ms)) => {}
                        _ = cancel.cancelled() => {}
                    }
                    LookupResult::err(ErrorCode::Timeout, 10.0, 1.0)
                }
            }
        }

        async fn translate_to_chinese_paragraphs(
            &self,
            text: &str,
            cancel: CancellationToken,
        ) -> LookupResult<Vec<TextPair>> {
            self.calls.fetch_add(1, Ordering::SeqCst);
            let behavior = self
                .behaviors
                .lock()
                .unwrap()
                .pop_front()
                .unwrap_or(Behavior::Err(ErrorCode::Network));
            match behavior {
                Behavior::Ok(value) => LookupResult::ok(
                    vec![TextPair {
                        text: text.to_string(),
                        meaning: value.to_string(),
                    }],
                    self.id,
                    10.0,
                    1.0,
                ),
                Behavior::Err(error) => LookupResult::err(error, 10.0, 1.0),
                Behavior::Delay(ms) => {
                    tokio::select! {
                        _ = tokio::time::sleep(Duration::from_millis(ms)) => {}
                        _ = cancel.cancelled() => {}
                    }
                    LookupResult::err(ErrorCode::Timeout, 10.0, 1.0)
                }
            }
        }
    }

    fn provider_with(
        primary: Arc<FakeProvider>,
        fallback: Arc<FakeProvider>,
        total_budget_ms: u64,
        primary_timeout_ms: u64,
        cooldown_threshold: u32,
        cooldown_ms: u64,
    ) -> FallbackSentenceProvider {
        FallbackSentenceProvider {
            primary,
            fallback,
            cache_id: "google".to_string(),
            total_budget_ms,
            primary_timeout_ms,
            cooldown_threshold,
            cooldown_ms,
            gate: Mutex::new(FallbackState {
                consecutive_failures: 0,
                cooldown_until: None,
            }),
        }
    }

    #[tokio::test]
    async fn falls_back_on_transient_primary_failure() {
        let primary = FakeProvider::new("youdao", [Behavior::Err(ErrorCode::Network)]);
        let fallback = FakeProvider::new("google", [Behavior::Ok("fallback")]);
        let provider = provider_with(primary.clone(), fallback.clone(), 5000, 2500, 2, 60_000);

        let result = provider
            .translate("hello", CancellationToken::new())
            .await;
        assert_eq!(result.error, ErrorCode::None);
        assert_eq!(result.value.as_deref(), Some("fallback:hello"));
        assert_eq!(result.source, "google");
        assert_eq!(result.net_ms, 20.0);
        assert_eq!(result.decode_ms, 2.0);
        assert_eq!(primary.calls(), 1);
        assert_eq!(fallback.calls(), 1);
    }

    fn spawn_status_server(status: &'static str) -> String {
        use std::io::{Read, Write};
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = listener.local_addr().unwrap();
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                let Ok(mut stream) = stream else { break };
                let mut buf = [0u8; 4096];
                let _ = stream.read(&mut buf);
                let response = format!(
                    "HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                );
                let _ = stream.write_all(response.as_bytes());
            }
        });
        format!("http://{addr}")
    }

    #[tokio::test]
    async fn google_403_falls_back_to_youdao() {
        use super::super::google_translate::GoogleTranslateProvider;
        use super::super::http::HttpTransport;

        let base_url = spawn_status_server("403 Forbidden");
        let http = Arc::new(HttpTransport::new());
        let primary: Arc<dyn SentenceProvider> = Arc::new(GoogleTranslateProvider::with_config(
            http,
            &base_url,
            1000,
            2000,
        ));
        let fallback = FakeProvider::new("youdao", [Behavior::Ok("youdao")]);
        let provider = FallbackSentenceProvider::new(primary, fallback.clone(), "google");

        let result = provider
            .translate("hello", CancellationToken::new())
            .await;
        assert_eq!(result.error, ErrorCode::None);
        assert_eq!(result.value.as_deref(), Some("youdao:hello"));
        assert_eq!(result.source, "youdao");
        assert_eq!(fallback.calls(), 1);
    }

    #[tokio::test]
    async fn does_not_fallback_on_non_transient_error() {
        let primary = FakeProvider::new("youdao", [Behavior::Err(ErrorCode::AuthFailed)]);
        let fallback = FakeProvider::new("google", [Behavior::Ok("fallback")]);
        let provider = provider_with(primary.clone(), fallback.clone(), 5000, 2500, 2, 60_000);

        let result = provider
            .translate("hello", CancellationToken::new())
            .await;
        assert_eq!(result.error, ErrorCode::AuthFailed);
        assert_eq!(fallback.calls(), 0);
    }

    #[tokio::test]
    async fn cooldown_routes_directly_to_fallback_after_two_failures() {
        let primary = FakeProvider::new(
            "youdao",
            [
                Behavior::Err(ErrorCode::Timeout),
                Behavior::Err(ErrorCode::Network),
            ],
        );
        let fallback = FakeProvider::new(
            "google",
            [
                Behavior::Ok("a"),
                Behavior::Ok("b"),
                Behavior::Ok("c"),
                Behavior::Ok("d"),
            ],
        );
        let provider = provider_with(primary.clone(), fallback.clone(), 5000, 2500, 2, 60_000);

        for _ in 0..3 {
            let result = provider
                .translate("hello", CancellationToken::new())
                .await;
            assert_eq!(result.error, ErrorCode::None);
        }
        assert_eq!(primary.calls(), 2);
        assert_eq!(fallback.calls(), 3);

        let result = provider
            .translate_to_chinese_paragraphs("hello", CancellationToken::new())
            .await;
        assert_eq!(result.error, ErrorCode::None);
        assert_eq!(primary.calls(), 2);
        assert_eq!(fallback.calls(), 4);
    }

    #[tokio::test]
    async fn success_resets_failure_counter() {
        let primary = FakeProvider::new(
            "youdao",
            [
                Behavior::Err(ErrorCode::Network),
                Behavior::Ok("p1"),
                Behavior::Err(ErrorCode::Network),
            ],
        );
        let fallback = FakeProvider::new("google", [Behavior::Ok("f1"), Behavior::Ok("f2")]);
        let provider = provider_with(primary.clone(), fallback.clone(), 5000, 2500, 2, 60_000);

        // fail (count 1) -> fallback
        assert_eq!(
            provider.translate("x", CancellationToken::new()).await.error,
            ErrorCode::None
        );
        // success -> count reset to 0
        let ok = provider.translate("x", CancellationToken::new()).await;
        assert_eq!(ok.source, "youdao");
        // fail again -> count 1, still not in cooldown
        let result = provider.translate("x", CancellationToken::new()).await;
        assert_eq!(result.source, "google");
        // next call should still try the primary
        let result = provider.translate("x", CancellationToken::new()).await;
        assert_eq!(result.error, ErrorCode::Network);
        assert_eq!(primary.calls(), 4);
    }

    #[tokio::test]
    async fn failed_probe_after_cooldown_extends_cooldown() {
        let primary = FakeProvider::new(
            "youdao",
            [
                Behavior::Err(ErrorCode::Network),
                Behavior::Err(ErrorCode::Network),
                Behavior::Err(ErrorCode::Network),
            ],
        );
        let fallback = FakeProvider::new(
            "google",
            [
                Behavior::Ok("1"),
                Behavior::Ok("2"),
                Behavior::Ok("3"),
                Behavior::Ok("4"),
                Behavior::Ok("5"),
            ],
        );
        let provider = provider_with(primary.clone(), fallback.clone(), 5000, 2500, 2, 40);

        let _ = provider.translate("x", CancellationToken::new()).await;
        let _ = provider.translate("x", CancellationToken::new()).await;
        assert_eq!(primary.calls(), 2);

        // In cooldown: primary skipped.
        let _ = provider.translate("x", CancellationToken::new()).await;
        assert_eq!(primary.calls(), 2);

        tokio::time::sleep(Duration::from_millis(60)).await;

        // Cooldown expired: one probe runs and fails, re-entering cooldown.
        let _ = provider.translate("x", CancellationToken::new()).await;
        assert_eq!(primary.calls(), 3);

        // Immediately after failed probe, primary is skipped again.
        let _ = provider.translate("x", CancellationToken::new()).await;
        assert_eq!(primary.calls(), 3);
        assert_eq!(fallback.calls(), 5);
    }

    #[tokio::test]
    async fn primary_timeout_triggers_fallback_and_skips_when_budget_exhausted() {
        let primary = FakeProvider::new("youdao", [Behavior::Delay(500)]);
        let fallback = FakeProvider::new("google", [Behavior::Ok("fast")]);
        let provider = provider_with(primary.clone(), fallback.clone(), 5000, 30, 2, 60_000);

        let result = provider.translate("x", CancellationToken::new()).await;
        assert_eq!(result.error, ErrorCode::None);
        assert_eq!(result.value.as_deref(), Some("fast:x"));
        assert_eq!(primary.calls(), 1);
        assert_eq!(fallback.calls(), 1);

        // A budget that leaves <= 400ms after the primary timeout skips the fallback.
        let primary = FakeProvider::new("youdao", [Behavior::Delay(500)]);
        let fallback = FakeProvider::new("google", [Behavior::Ok("fast")]);
        let provider = provider_with(primary.clone(), fallback.clone(), 80, 70, 2, 60_000);
        let result = provider.translate("x", CancellationToken::new()).await;
        assert_eq!(result.error, ErrorCode::Timeout);
        assert_eq!(fallback.calls(), 0);
    }
}
