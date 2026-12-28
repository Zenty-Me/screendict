use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, RwLock};
use std::time::{Duration, Instant};

use chrono::Utc;
use tokio::sync::watch;
use tokio_util::sync::CancellationToken;
use unicode_normalization::UnicodeNormalization;

use super::contracts::{
    ErrorCode, LookupIntent, LookupResult, SentenceProvider, TextPair, WordEntry, WordLookupProvider,
};
use super::file_cache::FileLookupCache;
use super::text_rules::{
    classify, make_cache_key, normalize_sentence_key, normalize_word_key,
};

const TOTAL_BUDGET_MS: u64 = 4000;
const RETRY_MIN_REMAINING_MS: u64 = 1800;
const RETRY_BACKOFF_MS: u64 = 250;
const DEFAULT_CACHE_CAPACITY: usize = 200;

#[derive(Clone)]
enum CacheValue {
    Word(WordEntry),
    Text(String),
}

struct CacheEntry {
    value: CacheValue,
    last_used: u64,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum FlightKind {
    Word,
    Text,
}

#[derive(Clone)]
enum Value {
    Word(WordEntry),
    Text(String),
}

impl Value {
    fn has_value(&self) -> bool {
        match self {
            Value::Word(word) => !word.word.is_empty(),
            Value::Text(text) => !text.is_empty(),
        }
    }
}

#[derive(Clone)]
enum FlightValue {
    Word(LookupResult<WordEntry>),
    Text(LookupResult<String>),
}

enum Request {
    Word {
        raw: String,
    },
    Sentence {
        raw: String,
        provider: Arc<dyn SentenceProvider>,
    },
    Blocks {
        blocks: Vec<String>,
        provider: Arc<dyn SentenceProvider>,
    },
}

impl Request {
    fn kind(&self) -> FlightKind {
        match self {
            Request::Word { .. } => FlightKind::Word,
            Request::Sentence { .. } | Request::Blocks { .. } => FlightKind::Text,
        }
    }

    fn budget_ms(&self) -> u64 {
        match self {
            Request::Word { .. } => TOTAL_BUDGET_MS,
            Request::Sentence { provider, .. } | Request::Blocks { provider, .. } => {
                provider.total_budget_ms().max(TOTAL_BUDGET_MS)
            }
        }
    }
}

struct Flight {
    key: String,
    kind: FlightKind,
    token: CancellationToken,
    tx: watch::Sender<Option<FlightValue>>,
    subscribers: AtomicUsize,
    completed: AtomicBool,
    cancel_requested: AtomicBool,
}

struct State {
    entries: HashMap<String, CacheEntry>,
    tick: u64,
    active: HashMap<String, Arc<Flight>>,
    cancel_all_token: CancellationToken,
}

struct Inner {
    word_provider: Arc<dyn WordLookupProvider>,
    sentence_provider: RwLock<Arc<dyn SentenceProvider>>,
    stale_cache: Option<Arc<FileLookupCache>>,
    cache_capacity: usize,
    allow_stale_cache: AtomicBool,
    state: Mutex<State>,
}

#[derive(Clone)]
pub struct LookupCoordinator {
    inner: Arc<Inner>,
}

fn lock_state(inner: &Inner) -> std::sync::MutexGuard<'_, State> {
    inner
        .state
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

fn read_sentence_provider(inner: &Inner) -> Arc<dyn SentenceProvider> {
    inner
        .sentence_provider
        .read()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
        .clone()
}

fn failure<T>(error: ErrorCode, net_ms: f64, decode_ms: f64) -> LookupResult<T> {
    LookupResult {
        error,
        value: None,
        source: "error".to_string(),
        net_ms,
        decode_ms,
    }
}

fn cancelled<T>() -> LookupResult<T> {
    LookupResult {
        error: ErrorCode::Timeout,
        value: None,
        source: "cancelled".to_string(),
        net_ms: 0.0,
        decode_ms: 0.0,
    }
}

fn failure_value(error: ErrorCode, net_ms: f64, decode_ms: f64) -> LookupResult<Value> {
    failure(error, net_ms, decode_ms)
}

fn cancelled_value() -> LookupResult<Value> {
    cancelled()
}

fn map_word_result(result: LookupResult<WordEntry>) -> LookupResult<Value> {
    LookupResult {
        error: result.error,
        value: result.value.map(Value::Word),
        source: result.source,
        net_ms: result.net_ms,
        decode_ms: result.decode_ms,
    }
}

fn map_text_result(result: LookupResult<String>) -> LookupResult<Value> {
    LookupResult {
        error: result.error,
        value: result.value.map(Value::Text),
        source: result.source,
        net_ms: result.net_ms,
        decode_ms: result.decode_ms,
    }
}

fn unwrap_word_result(result: LookupResult<Value>) -> LookupResult<WordEntry> {
    LookupResult {
        error: result.error,
        value: result.value.and_then(|value| match value {
            Value::Word(word) => Some(word),
            Value::Text(_) => None,
        }),
        source: result.source,
        net_ms: result.net_ms,
        decode_ms: result.decode_ms,
    }
}

fn unwrap_text_result(result: LookupResult<Value>) -> LookupResult<String> {
    LookupResult {
        error: result.error,
        value: result.value.and_then(|value| match value {
            Value::Text(text) => Some(text),
            Value::Word(_) => None,
        }),
        source: result.source,
        net_ms: result.net_ms,
        decode_ms: result.decode_ms,
    }
}

fn can_fallback(error: ErrorCode) -> bool {
    matches!(
        error,
        ErrorCode::Network | ErrorCode::Timeout | ErrorCode::RateLimited | ErrorCode::KeyPoisoned
    )
}

fn single_line(raw: &str) -> String {
    if raw.is_empty() {
        return String::new();
    }
    let normalized = raw.replace("\r\n", "\n").replace('\r', "\n");
    let mut builder = String::new();
    for line in normalized.split('\n') {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        if !builder.is_empty() {
            builder.push(' ');
        }
        builder.push_str(trimmed);
    }
    builder
}

fn single_line_parts(value: &str) -> Vec<String> {
    if value.is_empty() {
        return Vec::new();
    }
    value
        .replace("\r\n", "\n")
        .replace('\r', "\n")
        .split('\n')
        .map(single_line)
        .collect()
}

fn strip_whitespace(text: &str) -> String {
    text.nfc()
        .filter(|c| !c.is_whitespace())
        .collect::<String>()
}

fn join_meanings(pairs: &[TextPair]) -> String {
    let mut parts = Vec::new();
    for pair in pairs {
        let line = single_line(&pair.meaning);
        if !line.is_empty() {
            parts.push(line);
        }
    }
    parts.join(" ")
}

fn try_align(pairs: &[TextPair], blocks: &[String]) -> Option<Vec<String>> {
    if pairs.len() != blocks.len() {
        return None;
    }
    let mut lines = Vec::with_capacity(blocks.len());
    for (pair, block) in pairs.iter().zip(blocks.iter()) {
        let src = single_line(&pair.text);
        let tgt = single_line(&pair.meaning);
        if src.is_empty() || tgt.is_empty() {
            return None;
        }
        if strip_whitespace(&src) != strip_whitespace(block) {
            return None;
        }
        lines.push(tgt);
    }
    Some(lines)
}

async fn fetch_blocks(
    provider: &dyn SentenceProvider,
    blocks: &[String],
    cancel: CancellationToken,
    deadline: Instant,
) -> LookupResult<String> {
    let mut net_ms = 0.0;
    let mut decode_ms = 0.0;

    if blocks.len() == 1 {
        let single = provider
            .translate_to_chinese_paragraphs(&blocks[0], cancel)
            .await;
        net_ms += single.net_ms;
        decode_ms += single.decode_ms;
        if single.error != ErrorCode::None {
            return failure(single.error, net_ms, decode_ms);
        }
        let text = join_meanings(single.value.as_deref().unwrap_or(&[]));
        if text.is_empty() {
            return failure(ErrorCode::Parse, net_ms, decode_ms);
        }
        return LookupResult::ok(text, single.source, net_ms, decode_ms);
    }

    let joined = blocks.join("\n");
    let batch = provider
        .translate_to_chinese_paragraphs(&joined, cancel.clone())
        .await;
    net_ms += batch.net_ms;
    decode_ms += batch.decode_ms;

    if batch.error.is_transport_failure() {
        return failure(batch.error, net_ms, decode_ms);
    }

    if batch.error == ErrorCode::None {
        if let Some(aligned) = try_align(batch.value.as_deref().unwrap_or(&[]), blocks) {
            return LookupResult::ok(aligned.join("\n"), batch.source, net_ms, decode_ms);
        }
    }

    let mut translations = Vec::with_capacity(blocks.len());
    let mut source = String::new();
    for block in blocks {
        if cancel.is_cancelled() {
            return failure(ErrorCode::Timeout, net_ms, decode_ms);
        }
        if Instant::now() >= deadline {
            return failure(ErrorCode::Timeout, net_ms, decode_ms);
        }
        let one = provider
            .translate_to_chinese_paragraphs(block, cancel.clone())
            .await;
        net_ms += one.net_ms;
        decode_ms += one.decode_ms;
        let line = if one.error == ErrorCode::None {
            join_meanings(one.value.as_deref().unwrap_or(&[]))
        } else {
            String::new()
        };
        if line.is_empty() {
            let error = if one.error == ErrorCode::None {
                ErrorCode::Parse
            } else {
                one.error
            };
            return failure(error, net_ms, decode_ms);
        }
        translations.push(line);
        source = one.source;
    }
    LookupResult::ok(translations.join("\n"), source, net_ms, decode_ms)
}

async fn run_attempt(
    inner: &Arc<Inner>,
    flight: &Arc<Flight>,
    request: &Request,
    remaining_ms: u64,
    deadline: Instant,
) -> Result<LookupResult<Value>, ()> {
    let attempt_token = flight.token.child_token();
    let provider_token = attempt_token.clone();
    let word_provider = inner.word_provider.clone();
    let request_clone = clone_request(request);

    let future = async move {
        match request_clone {
            Request::Word { raw } => {
                map_word_result(word_provider.lookup(&raw, provider_token).await)
            }
            Request::Sentence { raw, provider } => {
                map_text_result(provider.translate(&raw, provider_token).await)
            }
            Request::Blocks { blocks, provider } => {
                map_text_result(
                    fetch_blocks(provider.as_ref(), &blocks, provider_token, deadline).await,
                )
            }
        }
    };
    tokio::pin!(future);

    let sleep = tokio::time::sleep(Duration::from_millis(remaining_ms));
    tokio::pin!(sleep);

    tokio::select! {
        biased;
        result = &mut future => {
            if flight.token.is_cancelled() {
                Err(())
            } else {
                Ok(result)
            }
        }
        _ = flight.token.cancelled() => {
            attempt_token.cancel();
            Err(())
        }
        _ = &mut sleep => {
            attempt_token.cancel();
            if flight.token.is_cancelled() {
                Err(())
            } else {
                Ok(failure_value(ErrorCode::Timeout, 0.0, 0.0))
            }
        }
    }
}

fn clone_request(request: &Request) -> Request {
    match request {
        Request::Word { raw } => Request::Word { raw: raw.clone() },
        Request::Sentence { raw, provider } => Request::Sentence {
            raw: raw.clone(),
            provider: provider.clone(),
        },
        Request::Blocks { blocks, provider } => Request::Blocks {
            blocks: blocks.clone(),
            provider: provider.clone(),
        },
    }
}

fn cache_value_for_kind(value: &CacheValue, kind: FlightKind) -> Option<Value> {
    match (kind, value) {
        (FlightKind::Word, CacheValue::Word(word)) => Some(Value::Word(word.clone())),
        (FlightKind::Text, CacheValue::Text(text)) => Some(Value::Text(text.clone())),
        _ => None,
    }
}

fn item_value_for_kind(value: &Value, kind: FlightKind) -> Option<CacheValue> {
    match (kind, value) {
        (FlightKind::Word, Value::Word(word)) => Some(CacheValue::Word(word.clone())),
        (FlightKind::Text, Value::Text(text)) => Some(CacheValue::Text(text.clone())),
        _ => None,
    }
}

fn add_to_cache_locked(inner: &Inner, state: &mut State, key: &str, value: CacheValue) {
    if inner.cache_capacity == 0 {
        return;
    }
    state.tick = state.tick.wrapping_add(1);
    let tick = state.tick;
    if let Some(entry) = state.entries.get_mut(key) {
        entry.value = value;
        entry.last_used = tick;
        return;
    }
    state.entries.insert(
        key.to_string(),
        CacheEntry {
            value,
            last_used: tick,
        },
    );
    while state.entries.len() > inner.cache_capacity {
        let Some(oldest_key) = state
            .entries
            .iter()
            .min_by_key(|(_, entry)| entry.last_used)
            .map(|(key, _)| key.clone())
        else {
            break;
        };
        state.entries.remove(&oldest_key);
    }
}

fn commit_locked(inner: &Inner, flight: &Arc<Flight>, value: &Value) -> bool {
    let Some(cache_value) = item_value_for_kind(value, flight.kind) else {
        return false;
    };
    let mut state = lock_state(inner);
    if flight.cancel_requested.load(Ordering::SeqCst) || flight.token.is_cancelled() {
        return false;
    }
    let active_matches = state
        .active
        .get(&flight.key)
        .is_some_and(|active| Arc::ptr_eq(active, flight));
    if !active_matches {
        return false;
    }
    add_to_cache_locked(inner, &mut state, &flight.key, cache_value);
    flight.completed.store(true, Ordering::SeqCst);
    state.active.remove(&flight.key);
    remember_stale(inner, flight, value);
    true
}

fn remember_stale(inner: &Inner, flight: &Flight, value: &Value) {
    let Some(cache) = &inner.stale_cache else {
        return;
    };
    let now = Utc::now();
    match (flight.kind, value) {
        (FlightKind::Word, Value::Word(word)) => {
            cache.remember_word(&flight.key, word, now);
        }
        (FlightKind::Text, Value::Text(text)) => {
            cache.remember_sentence(&flight.key, text, now);
        }
        _ => {}
    }
}

async fn execute_flight(
    inner: &Arc<Inner>,
    flight: &Arc<Flight>,
    request: &Request,
) -> LookupResult<Value> {
    let total_budget_ms = request.budget_ms().max(TOTAL_BUDGET_MS);
    let started = Instant::now();
    let mut net_ms = 0.0;
    let mut decode_ms = 0.0;
    let mut attempt = 0;

    loop {
        if flight.token.is_cancelled() {
            return cancelled_value();
        }
        let elapsed = started.elapsed().as_millis() as u64;
        if elapsed >= total_budget_ms {
            return failure_value(ErrorCode::Timeout, net_ms, decode_ms);
        }
        let remaining = total_budget_ms - elapsed;
        let deadline = Instant::now() + Duration::from_millis(remaining);
        let mut result = match run_attempt(inner, flight, request, remaining, deadline).await {
            Ok(result) => result,
            Err(()) => return cancelled_value(),
        };
        net_ms += result.net_ms;
        decode_ms += result.decode_ms;

        if attempt == 0 {
            let retryable = matches!(result.error, ErrorCode::Network | ErrorCode::RateLimited);
            let left = total_budget_ms.saturating_sub(started.elapsed().as_millis() as u64);
            if retryable && left > RETRY_MIN_REMAINING_MS {
                tokio::select! {
                    _ = tokio::time::sleep(Duration::from_millis(RETRY_BACKOFF_MS)) => {}
                    _ = flight.token.cancelled() => return cancelled_value(),
                }
                if total_budget_ms.saturating_sub(started.elapsed().as_millis() as u64) == 0 {
                    return failure_value(ErrorCode::Timeout, net_ms, decode_ms);
                }
                attempt += 1;
                continue;
            }
        }

        result.net_ms = net_ms;
        result.decode_ms = decode_ms;
        if result.error == ErrorCode::None {
            if let Some(value) = &result.value {
                if value.has_value() && !commit_locked(inner, flight, value) {
                    return cancelled_value();
                }
            }
        }
        return result;
    }
}

struct FlightCleanupGuard {
    inner: Arc<Inner>,
    flight: Arc<Flight>,
    finished: bool,
}

impl Drop for FlightCleanupGuard {
    fn drop(&mut self) {
        if self.finished {
            return;
        }
        let mut state = lock_state(&self.inner);
        self.flight.completed.store(true, Ordering::SeqCst);
        self.flight.token.cancel();
        if state
            .active
            .get(&self.flight.key)
            .is_some_and(|active| Arc::ptr_eq(active, &self.flight))
        {
            state.active.remove(&self.flight.key);
        }
    }
}

struct WaiterGuard<'a> {
    inner: &'a Inner,
    flight: &'a Arc<Flight>,
}

impl Drop for WaiterGuard<'_> {
    fn drop(&mut self) {
        detach(self.inner, self.flight);
    }
}

async fn run_flight(inner: Arc<Inner>, flight: Arc<Flight>, request: Request) {
    let mut cleanup = FlightCleanupGuard {
        inner: inner.clone(),
        flight: flight.clone(),
        finished: false,
    };
    let result = execute_flight(&inner, &flight, &request).await;
    let outcome = match request.kind() {
        FlightKind::Word => FlightValue::Word(unwrap_word_result(result)),
        FlightKind::Text => FlightValue::Text(unwrap_text_result(result)),
    };
    {
        let mut state = lock_state(&inner);
        flight.completed.store(true, Ordering::SeqCst);
        if state
            .active
            .get(&flight.key)
            .is_some_and(|active| Arc::ptr_eq(active, &flight))
        {
            state.active.remove(&flight.key);
        }
        cleanup.finished = true;
    }
    let _ = flight.tx.send(Some(outcome));
}

fn detach(inner: &Inner, flight: &Arc<Flight>) {
    let mut state = lock_state(inner);
    let previous = flight.subscribers.fetch_sub(1, Ordering::SeqCst);
    if previous <= 1 {
        flight.subscribers.store(0, Ordering::SeqCst);
        if !flight.completed.load(Ordering::SeqCst) {
            flight.cancel_requested.store(true, Ordering::SeqCst);
            flight.token.cancel();
        }
    }
    let _ = &mut state;
}

async fn wait_for_flight(
    flight: &Arc<Flight>,
    rx: &mut watch::Receiver<Option<FlightValue>>,
    cancel: &CancellationToken,
) -> Option<FlightValue> {
    loop {
        if let Some(value) = rx.borrow().clone() {
            return Some(value);
        }
        if flight.token.is_cancelled() {
            return rx.borrow().clone();
        }
        if cancel.is_cancelled() {
            return rx.borrow().clone();
        }
        tokio::select! {
            biased;
            changed = rx.changed() => {
                if changed.is_err() {
                    return rx.borrow().clone();
                }
            }
            _ = cancel.cancelled() => {
                return rx.borrow().clone();
            }
            _ = flight.token.cancelled() => {
                return rx.borrow().clone();
            }
        }
    }
}

enum SharedOutcome {
    Completed(LookupResult<Value>),
    Cancelled,
}

impl LookupCoordinator {
    pub fn new(
        word_provider: Arc<dyn WordLookupProvider>,
        sentence_provider: Arc<dyn SentenceProvider>,
    ) -> Self {
        Self::with_cache(word_provider, sentence_provider, None, DEFAULT_CACHE_CAPACITY)
    }

    pub fn with_cache(
        word_provider: Arc<dyn WordLookupProvider>,
        sentence_provider: Arc<dyn SentenceProvider>,
        stale_cache: Option<Arc<FileLookupCache>>,
        cache_capacity: usize,
    ) -> Self {
        Self {
            inner: Arc::new(Inner {
                word_provider,
                sentence_provider: RwLock::new(sentence_provider),
                stale_cache,
                cache_capacity,
                allow_stale_cache: AtomicBool::new(true),
                state: Mutex::new(State {
                    entries: HashMap::new(),
                    tick: 0,
                    active: HashMap::new(),
                    cancel_all_token: CancellationToken::new(),
                }),
            }),
        }
    }

    pub fn set_allow_stale_cache(&self, allow: bool) {
        self.inner.allow_stale_cache.store(allow, Ordering::SeqCst);
    }

    pub fn allow_stale_cache(&self) -> bool {
        self.inner.allow_stale_cache.load(Ordering::SeqCst)
    }

    pub fn set_sentence_provider(&self, provider: Arc<dyn SentenceProvider>) {
        *self
            .inner
            .sentence_provider
            .write()
            .unwrap_or_else(|poisoned| poisoned.into_inner()) = provider;
    }

    pub fn cancel_all(&self) {
        let (flights, previous) = {
            let mut state = lock_state(&self.inner);
            let previous = std::mem::replace(&mut state.cancel_all_token, CancellationToken::new());
            let flights: Vec<Arc<Flight>> = state.active.values().cloned().collect();
            for flight in &flights {
                if !flight.completed.load(Ordering::SeqCst) {
                    flight.cancel_requested.store(true, Ordering::SeqCst);
                }
            }
            (flights, previous)
        };
        for flight in flights {
            if !flight.completed.load(Ordering::SeqCst) {
                flight.token.cancel();
            }
        }
        previous.cancel();
    }

    pub fn clear_cache(&self) {
        let mut state = lock_state(&self.inner);
        state.entries.clear();
    }

    pub fn is_cached(&self, raw_text: &str, force_sentence: bool) -> bool {
        let intent = classify(raw_text, force_sentence);
        if intent == LookupIntent::Empty {
            return false;
        }
        let key = if intent == LookupIntent::Word {
            make_cache_key(false, &normalize_word_key(raw_text))
        } else {
            let provider = read_sentence_provider(&self.inner);
            format!(
                "{}{}",
                sentence_prefix(provider.cache_id()),
                make_cache_key(true, &normalize_sentence_key(raw_text))
            )
        };
        let state = lock_state(&self.inner);
        self.inner.cache_capacity > 0 && state.entries.contains_key(&key)
    }

    pub async fn lookup_word(
        &self,
        raw_text: &str,
        cancel: CancellationToken,
        use_cache: bool,
    ) -> LookupResult<WordEntry> {
        if cancel.is_cancelled() {
            return cancelled();
        }
        let key = make_cache_key(false, &normalize_word_key(raw_text));
        let request = Request::Word {
            raw: raw_text.to_string(),
        };
        let shared = self
            .lookup_shared(&key, FlightKind::Word, use_cache, &cancel, request)
            .await;
        let result = match shared {
            SharedOutcome::Cancelled => cancelled(),
            SharedOutcome::Completed(shared) => {
                unwrap_word_result(self.with_stale_fallback(&key, FlightKind::Word, shared, use_cache, &cancel))
            }
        };
        result
    }

    pub async fn translate_sentence(
        &self,
        raw_text: &str,
        cancel: CancellationToken,
        use_cache: bool,
    ) -> LookupResult<String> {
        if cancel.is_cancelled() {
            return cancelled();
        }
        let provider = read_sentence_provider(&self.inner);
        let key = format!(
            "{}{}",
            sentence_prefix(provider.cache_id()),
            make_cache_key(true, &normalize_sentence_key(raw_text))
        );
        let request = Request::Sentence {
            raw: raw_text.to_string(),
            provider,
        };
        let shared = self
            .lookup_shared(&key, FlightKind::Text, use_cache, &cancel, request)
            .await;
        match shared {
            SharedOutcome::Cancelled => cancelled(),
            SharedOutcome::Completed(shared) => unwrap_text_result(
                self.with_stale_fallback(&key, FlightKind::Text, shared, use_cache, &cancel),
            ),
        }
    }

    pub async fn translate_blocks(
        &self,
        blocks: &[String],
        cancel: CancellationToken,
        use_cache: bool,
    ) -> LookupResult<Vec<String>> {
        if cancel.is_cancelled() {
            return cancelled();
        }
        if blocks.is_empty() {
            return failure(ErrorCode::Parse, 0.0, 0.0);
        }
        let mut normalized = Vec::with_capacity(blocks.len());
        for block in blocks {
            let line = single_line(block);
            if line.is_empty() {
                return failure(ErrorCode::Parse, 0.0, 0.0);
            }
            normalized.push(line);
        }
        let provider = read_sentence_provider(&self.inner);
        let key = format!(
            "{}B:zh-CHS:v1:{}",
            sentence_prefix(provider.cache_id()),
            normalized.join("\n")
        );
        let request = Request::Blocks {
            blocks: normalized.clone(),
            provider,
        };
        let shared = self
            .lookup_shared(&key, FlightKind::Text, use_cache, &cancel, request)
            .await;
        let shared = match shared {
            SharedOutcome::Cancelled => return cancelled(),
            SharedOutcome::Completed(shared) => {
                self.with_stale_fallback(&key, FlightKind::Text, shared, use_cache, &cancel)
            }
        };
        if shared.error != ErrorCode::None {
            return LookupResult {
                error: shared.error,
                value: None,
                source: shared.source,
                net_ms: shared.net_ms,
                decode_ms: shared.decode_ms,
            };
        }
        let shared_text = match &shared.value {
            Some(Value::Text(text)) => text.clone(),
            _ => String::new(),
        };
        let lines = single_line_parts(&shared_text);
        if lines.len() != normalized.len() || lines.iter().any(|line| line.is_empty()) {
            return failure(ErrorCode::Parse, shared.net_ms, shared.decode_ms);
        }
        LookupResult::ok(lines, shared.source, shared.net_ms, shared.decode_ms)
    }

    async fn lookup_shared(
        &self,
        key: &str,
        kind: FlightKind,
        use_cache: bool,
        cancel: &CancellationToken,
        request: Request,
    ) -> SharedOutcome {
        if cancel.is_cancelled() {
            return SharedOutcome::Cancelled;
        }

        let (flight, mut rx, cached): (Arc<Flight>, watch::Receiver<Option<FlightValue>>, Option<LookupResult<Value>>) = {
            let mut state = lock_state(&self.inner);
            let mut cached = None;
            if use_cache && self.inner.cache_capacity > 0 {
                if let Some(entry) = state.entries.get(key) {
                    if let Some(value) = cache_value_for_kind(&entry.value, kind) {
                        state.tick = state.tick.wrapping_add(1);
                        let tick = state.tick;
                        if let Some(entry) = state.entries.get_mut(key) {
                            entry.last_used = tick;
                        }
                        cached = Some(LookupResult::ok(value, "cache", 0.0, 0.0));
                    }
                }
            }
            if let Some(cached) = cached {
                return SharedOutcome::Completed(cached);
            }

            let same = state
                .active
                .get(key)
                .filter(|active| {
                    active.kind == kind
                        && !active.completed.load(Ordering::SeqCst)
                        && !active.cancel_requested.load(Ordering::SeqCst)
                })
                .cloned();
            let flight = if let Some(same) = same {
                same.subscribers.fetch_add(1, Ordering::SeqCst);
                same
            } else {
                if let Some(active) = state.active.remove(key) {
                    if !active.completed.load(Ordering::SeqCst) {
                        active.cancel_requested.store(true, Ordering::SeqCst);
                        active.token.cancel();
                    }
                }
                let token = state.cancel_all_token.child_token();
                let (tx, _) = watch::channel(None);
                let flight = Arc::new(Flight {
                    key: key.to_string(),
                    kind,
                    token,
                    tx,
                    subscribers: AtomicUsize::new(1),
                    completed: AtomicBool::new(false),
                    cancel_requested: AtomicBool::new(false),
                });
                state.active.insert(key.to_string(), flight.clone());
                let inner = self.inner.clone();
                let task_flight = flight.clone();
                tokio::spawn(async move {
                    run_flight(inner, task_flight, request).await;
                });
                flight
            };
            let rx = flight.tx.subscribe();
            (flight, rx, cached)
        };
        let _ = cached;

        let _waiter_guard = WaiterGuard {
            inner: &self.inner,
            flight: &flight,
        };
        let value = wait_for_flight(&flight, &mut rx, cancel).await;
        drop(_waiter_guard);
        match value {
            None => SharedOutcome::Cancelled,
            Some(FlightValue::Word(result)) if kind == FlightKind::Word => {
                SharedOutcome::Completed(map_word_result(result))
            }
            Some(FlightValue::Text(result)) if kind == FlightKind::Text => {
                SharedOutcome::Completed(map_text_result(result))
            }
            Some(_) => SharedOutcome::Completed(failure_value(ErrorCode::Parse, 0.0, 0.0)),
        }
    }

    fn with_stale_fallback(
        &self,
        key: &str,
        kind: FlightKind,
        shared: LookupResult<Value>,
        use_cache: bool,
        cancel: &CancellationToken,
    ) -> LookupResult<Value> {
        if !use_cache || shared.source == "cancelled" || !can_fallback(shared.error) {
            return shared;
        }
        if !self.allow_stale_cache() {
            return shared;
        }
        let Some(cache) = &self.inner.stale_cache else {
            return shared;
        };
        if cancel.is_cancelled() {
            return cancelled_value();
        }
        let now = Utc::now();
        let stale = match kind {
            FlightKind::Word => cache
                .read_word(key, now)
                .filter(|word| !word.word.is_empty())
                .map(Value::Word),
            FlightKind::Text => cache
                .read_sentence(key, now)
                .filter(|text| !text.is_empty())
                .map(Value::Text),
        };
        let Some(stale) = stale else {
            return shared;
        };
        if cancel.is_cancelled() {
            return cancelled_value();
        }
        if !self.allow_stale_cache() {
            return shared;
        }
        LookupResult {
            error: ErrorCode::None,
            value: Some(stale),
            source: "stale".to_string(),
            net_ms: shared.net_ms,
            decode_ms: shared.decode_ms,
        }
    }
}

fn sentence_prefix(cache_id: &str) -> String {
    if cache_id.is_empty() {
        String::new()
    } else {
        format!("{}:", cache_id)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use async_trait::async_trait;
    use std::sync::atomic::{AtomicBool, AtomicUsize};
    use tempfile::tempdir;
    use tokio::sync::Notify;

    fn word_entry(word: &str) -> WordEntry {
        WordEntry {
            word: word.to_string(),
            definitions: vec![format!("{} definition", word)],
            ..WordEntry::default()
        }
    }

    struct ScriptedWordProvider {
        calls: AtomicUsize,
        results: Mutex<Vec<LookupResult<WordEntry>>>,
        notify: Option<Arc<Notify>>,
        wait_for_release: Option<Arc<Notify>>,
    }

    impl ScriptedWordProvider {
        fn new(results: Vec<LookupResult<WordEntry>>) -> Arc<Self> {
            Arc::new(Self {
                calls: AtomicUsize::new(0),
                results: Mutex::new(results),
                notify: None,
                wait_for_release: None,
            })
        }

        fn delayed(releases: Arc<Notify>, started: Arc<Notify>) -> Arc<Self> {
            Arc::new(Self {
                calls: AtomicUsize::new(0),
                results: Mutex::new(vec![LookupResult::ok(word_entry("slow"), "net", 5.0, 2.0)]),
                notify: Some(started),
                wait_for_release: Some(releases),
            })
        }

        fn calls(&self) -> usize {
            self.calls.load(Ordering::SeqCst)
        }
    }

    #[async_trait]
    impl WordLookupProvider for ScriptedWordProvider {
        async fn lookup(&self, word: &str, cancel: CancellationToken) -> LookupResult<WordEntry> {
            self.calls.fetch_add(1, Ordering::SeqCst);
            if let Some(started) = &self.notify {
                started.notify_waiters();
            }
            if let Some(release) = &self.wait_for_release {
                tokio::select! {
                    _ = release.notified() => {}
                    _ = cancel.cancelled() => return LookupResult::err(ErrorCode::Timeout, 0.0, 0.0),
                }
            } else if word == "hang" {
                cancel.cancelled().await;
                return LookupResult::err(ErrorCode::Timeout, 0.0, 0.0);
            }
            let mut results = self.results.lock().unwrap();
            if results.is_empty() {
                LookupResult::ok(word_entry(word), "net", 10.0, 1.0)
            } else if results.len() == 1 {
                results.pop().unwrap()
            } else {
                results.remove(0)
            }
        }
    }

    struct ScriptedSentenceProvider {
        cache_id: String,
        budget_ms: u64,
        calls: AtomicUsize,
        handler: Box<dyn Fn(&str) -> LookupResult<Vec<TextPair>> + Send + Sync>,
    }

    impl ScriptedSentenceProvider {
        fn new(
            cache_id: &str,
            budget_ms: u64,
            handler: impl Fn(&str) -> LookupResult<Vec<TextPair>> + Send + Sync + 'static,
        ) -> Arc<Self> {
            Arc::new(Self {
                cache_id: cache_id.to_string(),
                budget_ms,
                calls: AtomicUsize::new(0),
                handler: Box::new(handler),
            })
        }
    }

    #[async_trait]
    impl SentenceProvider for ScriptedSentenceProvider {
        fn cache_id(&self) -> &str {
            &self.cache_id
        }

        fn total_budget_ms(&self) -> u64 {
            self.budget_ms
        }

        async fn translate(&self, text: &str, _cancel: CancellationToken) -> LookupResult<String> {
            self.calls.fetch_add(1, Ordering::SeqCst);
            let result = (self.handler)(text);
            LookupResult {
                error: result.error,
                value: result
                    .value
                    .as_deref()
                    .map(join_meanings)
                    .filter(|value| !value.is_empty()),
                source: result.source,
                net_ms: result.net_ms,
                decode_ms: result.decode_ms,
            }
        }

        async fn translate_to_chinese_paragraphs(
            &self,
            text: &str,
            _cancel: CancellationToken,
        ) -> LookupResult<Vec<TextPair>> {
            self.calls.fetch_add(1, Ordering::SeqCst);
            (self.handler)(text)
        }
    }

    #[tokio::test]
    async fn word_lookup_caches_and_hits_lru() {
        let provider = ScriptedWordProvider::new(vec![LookupResult::ok(
            word_entry("cat"),
            "net",
            12.0,
            3.0,
        )]);
        let sentence = ScriptedSentenceProvider::new("", 4000, |_| {
            LookupResult::ok(Vec::new(), "net", 0.0, 0.0)
        });
        let coordinator = LookupCoordinator::new(provider.clone(), sentence);
        let cmd = CancellationToken::new();
        let first = coordinator.lookup_word("  Cat! ", cmd.clone(), true).await;
        assert_eq!(first.error, ErrorCode::None);
        assert_eq!(first.value.unwrap().word, "cat");
        assert_eq!(first.source, "net");
        assert_eq!(first.net_ms, 12.0);
        assert_eq!(provider.calls(), 1);
        assert!(coordinator.is_cached("cat", false));

        let second = coordinator.lookup_word("cat", cmd.clone(), true).await;
        assert_eq!(second.source, "cache");
        assert_eq!(second.net_ms, 0.0);
        assert_eq!(second.decode_ms, 0.0);
        assert_eq!(provider.calls(), 1);

        let bypass = coordinator.lookup_word("cat", cmd.clone(), false).await;
        assert_eq!(bypass.source, "net");
        assert_eq!(provider.calls(), 2);
        assert!(!coordinator.is_cached("", false));
    }

    #[tokio::test]
    async fn lru_evicts_oldest_entry() {
        let provider = ScriptedWordProvider::new(Vec::new());
        let sentence = ScriptedSentenceProvider::new("", 4000, |_| {
            LookupResult::ok(Vec::new(), "net", 0.0, 0.0)
        });
        let coordinator = LookupCoordinator::with_cache(provider.clone(), sentence, None, 2);
        let cmd = CancellationToken::new();
        for word in ["one", "two", "three"] {
            assert_eq!(coordinator.lookup_word(word, cmd.clone(), true).await.error, ErrorCode::None);
        }
        assert!(!coordinator.is_cached("one", false));
        assert!(coordinator.is_cached("two", false));
        assert!(coordinator.is_cached("three", false));
        let calls_before = provider.calls();
        coordinator.lookup_word("one", cmd.clone(), true).await;
        assert_eq!(provider.calls(), calls_before + 1);
        assert!(coordinator.is_cached("one", false));
    }

    #[tokio::test]
    async fn concurrent_same_key_shares_one_flight() {
        let started = Arc::new(Notify::new());
        let release = Arc::new(Notify::new());
        let provider = ScriptedWordProvider::delayed(release.clone(), started.clone());
        let sentence = ScriptedSentenceProvider::new("", 4000, |_| {
            LookupResult::ok(Vec::new(), "net", 0.0, 0.0)
        });
        let coordinator = LookupCoordinator::new(provider.clone(), sentence);
        let coordinator2 = coordinator.clone();
        let cmd = CancellationToken::new();
        let cmd2 = cmd.clone();
        let first = tokio::spawn(async move {
            coordinator2.lookup_word("shared", cmd2, true).await
        });
        started.notified().await;
        let coordinator3 = coordinator.clone();
        let cmd3 = cmd.clone();
        let second = tokio::spawn(async move {
            coordinator3.lookup_word("shared", cmd3, true).await
        });
        tokio::time::sleep(Duration::from_millis(30)).await;
        release.notify_waiters();
        let first = first.await.unwrap();
        let second = second.await.unwrap();
        assert_eq!(first.error, ErrorCode::None);
        assert_eq!(second.error, ErrorCode::None);
        assert_eq!(provider.calls(), 1);
        assert_eq!(first.value.unwrap().word, "slow");
        assert_eq!(second.value.unwrap().word, "slow");
    }

    #[tokio::test]
    async fn different_keys_run_concurrently_without_cancelling_each_other() {
        let started = Arc::new(Notify::new());
        let release = Arc::new(Notify::new());
        let provider = ScriptedWordProvider::delayed(release.clone(), started.clone());
        let sentence = ScriptedSentenceProvider::new("", 4000, |_| {
            LookupResult::ok(Vec::new(), "net", 0.0, 0.0)
        });
        let coordinator = LookupCoordinator::new(provider.clone(), sentence);
        let c1 = coordinator.clone();
        let first = tokio::spawn(async move {
            c1.lookup_word("alpha", CancellationToken::new(), true).await
        });
        started.notified().await;
        let c2 = coordinator.clone();
        let second = tokio::spawn(async move {
            c2.lookup_word("beta", CancellationToken::new(), true).await
        });
        tokio::time::sleep(Duration::from_millis(30)).await;
        assert!(!first.is_finished(), "different-key lookup must not cancel first");
        assert_eq!(provider.calls(), 2);
        release.notify_waiters();
        let first = first.await.unwrap();
        let second = second.await.unwrap();
        assert_eq!(first.error, ErrorCode::None);
        assert_eq!(second.error, ErrorCode::None);
        assert_eq!(provider.calls(), 2);
    }

    #[tokio::test]
    async fn cancelling_one_shared_waiter_keeps_flight_for_other_waiter() {
        let started = Arc::new(Notify::new());
        let release = Arc::new(Notify::new());
        let provider = ScriptedWordProvider::delayed(release.clone(), started.clone());
        let sentence = ScriptedSentenceProvider::new("", 4000, |_| {
            LookupResult::ok(Vec::new(), "net", 0.0, 0.0)
        });
        let coordinator = LookupCoordinator::new(provider.clone(), sentence);
        let cmd1 = CancellationToken::new();
        let first_cmd = cmd1.clone();
        let c1 = coordinator.clone();
        let first = tokio::spawn(async move { c1.lookup_word("shared", first_cmd, true).await });
        started.notified().await;
        let cmd2 = CancellationToken::new();
        let c2 = coordinator.clone();
        let second = tokio::spawn(async move { c2.lookup_word("shared", cmd2, true).await });
        tokio::time::sleep(Duration::from_millis(30)).await;
        cmd1.cancel();
        let first = first.await.unwrap();
        assert_eq!(first.source, "cancelled");
        release.notify_waiters();
        let second = second.await.unwrap();
        assert_eq!(second.error, ErrorCode::None);
        assert_eq!(second.value.unwrap().word, "slow");
        assert_eq!(provider.calls(), 1);
    }

    #[tokio::test]
    async fn cancel_all_and_caller_cancel_return_cancelled_without_caching() {
        let provider = ScriptedWordProvider::new(Vec::new());
        let sentence = ScriptedSentenceProvider::new("", 4000, |_| {
            LookupResult::ok(Vec::new(), "net", 0.0, 0.0)
        });
        let coordinator = LookupCoordinator::new(provider.clone(), sentence);
        let cmd = CancellationToken::new();
        let c = coordinator.clone();
        let c2 = cmd.clone();
        let task = tokio::spawn(async move { c.lookup_word("hang", c2, true).await });
        tokio::time::sleep(Duration::from_millis(20)).await;
        coordinator.cancel_all();
        let result = task.await.unwrap();
        assert_eq!(result.error, ErrorCode::Timeout);
        assert_eq!(result.source, "cancelled");
        assert_eq!(result.net_ms, 0.0);
        assert_eq!(result.decode_ms, 0.0);
        assert!(!coordinator.is_cached("hang", false));

        let caller = CancellationToken::new();
        let c = coordinator.clone();
        let c3 = caller.clone();
        let task = tokio::spawn(async move { c.lookup_word("hang", c3, true).await });
        tokio::time::sleep(Duration::from_millis(20)).await;
        caller.cancel();
        let result = task.await.unwrap();
        assert_eq!(result.source, "cancelled");
        assert!(!coordinator.is_cached("hang", false));

        // CancelAll replaced its token, so a normal lookup still works afterwards.
        let ok = coordinator.lookup_word("new", cmd, true).await;
        assert_eq!(ok.error, ErrorCode::None);
    }

    #[tokio::test]
    async fn retries_network_once_and_accumulates_timing() {
        let provider = ScriptedWordProvider::new(vec![
            LookupResult::err(ErrorCode::Network, 11.0, 1.0),
            LookupResult::ok(word_entry("cat"), "net", 22.0, 2.0),
        ]);
        let sentence = ScriptedSentenceProvider::new("", 4000, |_| {
            LookupResult::ok(Vec::new(), "net", 0.0, 0.0)
        });
        let coordinator = LookupCoordinator::new(provider.clone(), sentence);
        let result = coordinator
            .lookup_word("cat", CancellationToken::new(), true)
            .await;
        assert_eq!(result.error, ErrorCode::None);
        assert_eq!(provider.calls(), 2);
        assert_eq!(result.net_ms, 33.0);
        assert_eq!(result.decode_ms, 3.0);
    }

    #[tokio::test]
    async fn does_not_retry_not_found_or_parse_errors() {
        let provider = ScriptedWordProvider::new(vec![LookupResult::err(
            ErrorCode::NotFound,
            3.0,
            1.0,
        )]);
        let sentence = ScriptedSentenceProvider::new("", 4000, |_| {
            LookupResult::ok(Vec::new(), "net", 0.0, 0.0)
        });
        let coordinator = LookupCoordinator::new(provider.clone(), sentence);
        let result = coordinator
            .lookup_word("missing", CancellationToken::new(), true)
            .await;
        assert_eq!(result.error, ErrorCode::NotFound);
        assert_eq!(provider.calls(), 1);
        assert_eq!(result.net_ms, 3.0);
        assert_eq!(result.decode_ms, 1.0);
    }

    #[tokio::test]
    async fn stale_fallback_respects_flags_and_use_cache() {
        let dir = tempdir().unwrap();
        let cache = Arc::new(FileLookupCache::new(dir.path().join("lookup-cache.json")));
        cache.remember_word("W:cat", &word_entry("stale cat"), Utc::now());
        cache.remember_sentence("S:Hello.", "缓存你好", Utc::now());
        let provider = Arc::new(NetworkWordProvider::new());
        let sentence = Arc::new(NetworkSentenceProvider);
        let coordinator = LookupCoordinator::with_cache(
            provider.clone(),
            sentence,
            Some(cache.clone()),
            200,
        );

        let stale = coordinator
            .lookup_word("cat", CancellationToken::new(), true)
            .await;
        assert_eq!(stale.error, ErrorCode::None);
        assert_eq!(stale.source, "stale");
        assert_eq!(stale.value.unwrap().word, "stale cat");
        assert_eq!(provider.calls(), 2);

        coordinator.set_allow_stale_cache(false);
        assert!(!coordinator.allow_stale_cache());
        let fresh_fail = coordinator
            .lookup_word("cat", CancellationToken::new(), true)
            .await;
        assert_eq!(fresh_fail.error, ErrorCode::Network);
        assert_eq!(fresh_fail.source, "");

        coordinator.set_allow_stale_cache(true);
        let bypass = coordinator
            .lookup_word("cat", CancellationToken::new(), false)
            .await;
        assert_eq!(bypass.error, ErrorCode::Network);
    }

    struct NetworkWordProvider {
        calls: AtomicUsize,
    }

    impl NetworkWordProvider {
        fn new() -> Self {
            Self {
                calls: AtomicUsize::new(0),
            }
        }
        fn calls(&self) -> usize {
            self.calls.load(Ordering::SeqCst)
        }
    }

    #[async_trait]
    impl WordLookupProvider for NetworkWordProvider {
        async fn lookup(&self, _word: &str, _cancel: CancellationToken) -> LookupResult<WordEntry> {
            self.calls.fetch_add(1, Ordering::SeqCst);
            LookupResult::err(ErrorCode::Network, 40.0, 5.0)
        }
    }

    struct NetworkSentenceProvider;

    #[async_trait]
    impl SentenceProvider for NetworkSentenceProvider {
        fn cache_id(&self) -> &str {
            ""
        }
        async fn translate(&self, _text: &str, _cancel: CancellationToken) -> LookupResult<String> {
            LookupResult::err(ErrorCode::Network, 40.0, 5.0)
        }
        async fn translate_to_chinese_paragraphs(
            &self,
            _text: &str,
            _cancel: CancellationToken,
        ) -> LookupResult<Vec<TextPair>> {
            LookupResult::err(ErrorCode::Network, 40.0, 5.0)
        }
    }

    #[tokio::test]
    async fn sentence_cache_uses_provider_prefix_and_swaps_provider() {
        let first = ScriptedSentenceProvider::new("profile-a", 6000, |text| {
            LookupResult::ok(
                vec![TextPair {
                    text: text.to_string(),
                    meaning: "甲".to_string(),
                }],
                "net",
                8.0,
                1.0,
            )
        });
        let word = ScriptedWordProvider::new(Vec::new());
        let coordinator = LookupCoordinator::new(word, first.clone());
        let cmd = CancellationToken::new();
        let result = coordinator.translate_sentence("Hello world", cmd.clone(), true).await;
        assert_eq!(result.value.as_deref(), Some("甲"));
        assert_eq!(result.source, "net");
        let cached = coordinator.translate_sentence("Hello world", cmd.clone(), true).await;
        assert_eq!(cached.source, "cache");
        assert_eq!(first.calls.load(Ordering::SeqCst), 1);

        let second = ScriptedSentenceProvider::new("profile-b", 6000, |text| {
            LookupResult::ok(
                vec![TextPair {
                    text: text.to_string(),
                    meaning: "乙".to_string(),
                }],
                "net",
                8.0,
                1.0,
            )
        });
        coordinator.set_sentence_provider(second.clone());
        let after_swap = coordinator.translate_sentence("Hello world", cmd.clone(), true).await;
        assert_eq!(after_swap.value.as_deref(), Some("乙"));
        assert_eq!(after_swap.source, "net");
        assert_eq!(second.calls.load(Ordering::SeqCst), 1);
    }

    #[tokio::test]
    async fn translate_blocks_aligns_batch_and_falls_back_serially() {
        let provider = ScriptedSentenceProvider::new("", 5000, |text| {
            if text.contains('\n') {
                // Misaligned batch response triggers per-block fallback.
                LookupResult::ok(
                    vec![TextPair {
                        text: "wrong".to_string(),
                        meaning: "错误".to_string(),
                    }],
                    "batch",
                    5.0,
                    1.0,
                )
            } else {
                LookupResult::ok(
                    vec![TextPair {
                        text: text.to_string(),
                        meaning: format!("译:{}", text),
                    }],
                    "net",
                    2.0,
                    1.0,
                )
            }
        });
        let word = ScriptedWordProvider::new(Vec::new());
        let coordinator = LookupCoordinator::new(word, provider.clone());
        let blocks = vec!["Line one".to_string(), "Line two".to_string()];
        let result = coordinator
            .translate_blocks(&blocks, CancellationToken::new(), true)
            .await;
        assert_eq!(result.error, ErrorCode::None);
        assert_eq!(
            result.value.unwrap(),
            vec!["译:Line one".to_string(), "译:Line two".to_string()]
        );
        assert_eq!(result.source, "net");
        // 1 batch + 2 serial calls.
        assert_eq!(provider.calls.load(Ordering::SeqCst), 3);

        // Cached result is split and validated.
        let cached = coordinator
            .translate_blocks(&blocks, CancellationToken::new(), true)
            .await;
        assert_eq!(cached.source, "cache");
        assert_eq!(
            cached.value.unwrap(),
            vec!["译:Line one".to_string(), "译:Line two".to_string()]
        );
    }

    #[tokio::test]
    async fn translate_blocks_batch_alignment_success_and_invalid_input() {
        let provider = ScriptedSentenceProvider::new("", 5000, |text| {
            if text.contains('\n') {
                let parts: Vec<&str> = text.split('\n').collect();
                let pairs = parts
                    .iter()
                    .map(|part| TextPair {
                        text: part.to_string(),
                        meaning: format!("中:{}", part),
                    })
                    .collect();
                LookupResult::ok(pairs, "batch", 9.0, 2.0)
            } else {
                LookupResult::ok(
                    vec![TextPair {
                        text: text.to_string(),
                        meaning: format!("中:{}", text),
                    }],
                    "single",
                    4.0,
                    1.0,
                )
            }
        });
        let coordinator = LookupCoordinator::new(
            ScriptedWordProvider::new(Vec::new()),
            provider.clone(),
        );
        let blocks = vec!["One".to_string(), "Two".to_string()];
        let result = coordinator
            .translate_blocks(&blocks, CancellationToken::new(), true)
            .await;
        assert_eq!(result.source, "batch");
        assert_eq!(result.value.unwrap(), vec!["中:One".to_string(), "中:Two".to_string()]);
        assert_eq!(provider.calls.load(Ordering::SeqCst), 1);

        let invalid = coordinator
            .translate_blocks(&["ok".to_string(), "  ".to_string()], CancellationToken::new(), true)
            .await;
        assert_eq!(invalid.error, ErrorCode::Parse);
        assert_eq!(invalid.source, "error");
        let empty = coordinator
            .translate_blocks(&[], CancellationToken::new(), true)
            .await;
        assert_eq!(empty.error, ErrorCode::Parse);
    }

    #[tokio::test]
    async fn translate_blocks_transport_failure_does_not_fan_out() {
        let provider = ScriptedSentenceProvider::new("", 5000, |_| {
            LookupResult::err(ErrorCode::RateLimited, 30.0, 0.0)
        });
        let coordinator = LookupCoordinator::new(
            ScriptedWordProvider::new(Vec::new()),
            provider.clone(),
        );
        let blocks = vec!["One".to_string(), "Two".to_string()];
        let result = coordinator
            .translate_blocks(&blocks, CancellationToken::new(), true)
            .await;
        assert_eq!(result.error, ErrorCode::RateLimited);
        // It retries the whole flight once, but never fans out to per-block calls.
        assert_eq!(provider.calls.load(Ordering::SeqCst), 2);
    }

    #[test]
    fn commit_rejects_cancelled_and_superseded_flights_without_caching() {
        let dir = tempdir().unwrap();
        let cache_path = dir.path().join("lookup-cache.json");
        let cache = Arc::new(FileLookupCache::new(&cache_path));
        let coordinator = LookupCoordinator::with_cache(
            ScriptedWordProvider::new(Vec::new()),
            ScriptedSentenceProvider::new("", 4000, |_| {
                LookupResult::ok(Vec::new(), "net", 0.0, 0.0)
            }),
            Some(cache),
            10,
        );
        let key = make_cache_key(false, &normalize_word_key("cat"));
        let make_flight = |key: &str, kind: FlightKind, cancelled: bool| {
            let token = CancellationToken::new();
            if cancelled {
                token.cancel();
            }
            let (tx, _) = watch::channel(None);
            Arc::new(Flight {
                key: key.to_string(),
                kind,
                token,
                tx,
                subscribers: AtomicUsize::new(1),
                completed: AtomicBool::new(false),
                cancel_requested: AtomicBool::new(cancelled),
            })
        };
        let value = Value::Word(word_entry("cat"));

        let cancelled = make_flight(&key, FlightKind::Word, true);
        {
            let mut state = lock_state(&coordinator.inner);
            state.active.insert(key.clone(), cancelled.clone());
        }
        assert!(!commit_locked(&coordinator.inner, &cancelled, &value));
        assert!(!coordinator.is_cached("cat", false));
        assert!(!cache_path.exists());

        let superseded = make_flight(&key, FlightKind::Word, false);
        let newer = make_flight(&key, FlightKind::Word, false);
        {
            let mut state = lock_state(&coordinator.inner);
            state.active.insert(key.clone(), newer);
        }
        assert!(!commit_locked(&coordinator.inner, &superseded, &value));
        assert!(!coordinator.is_cached("cat", false));
        assert!(!cache_path.exists());

        let unrelated = make_flight("W:other", FlightKind::Word, false);
        {
            let mut state = lock_state(&coordinator.inner);
            state.active.insert(unrelated.key.clone(), unrelated);
        }
        let unblocked = make_flight("W:dog", FlightKind::Word, false);
        {
            let mut state = lock_state(&coordinator.inner);
            state.active.insert(unblocked.key.clone(), unblocked.clone());
        }
        assert!(!commit_locked(&coordinator.inner, &superseded, &value));
        assert!(!coordinator.is_cached("cat", false));
        assert!(commit_locked(
            &coordinator.inner,
            &unblocked,
            &Value::Word(word_entry("dog"))
        ));
        assert!(coordinator.is_cached("dog", false));

        let live = make_flight(&key, FlightKind::Word, false);
        {
            let mut state = lock_state(&coordinator.inner);
            state.active.insert(key.clone(), live.clone());
        }
        assert!(commit_locked(&coordinator.inner, &live, &value));
        assert!(coordinator.is_cached("cat", false));
        assert!(cache_path.exists());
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

    struct HttpStatusWordProvider {
        http: Arc<crate::net::http::HttpTransport>,
        url: String,
        calls: AtomicUsize,
    }

    #[async_trait]
    impl WordLookupProvider for HttpStatusWordProvider {
        async fn lookup(&self, _word: &str, cancel: CancellationToken) -> LookupResult<WordEntry> {
            self.calls.fetch_add(1, Ordering::SeqCst);
            let response = self.http.get(&self.url, &[], 1000, 1000, &cancel).await;
            LookupResult::err(response.error, response.net_ms, 0.0)
        }
    }

    #[tokio::test]
    async fn status_503_retries_and_uses_stale_cache() {
        let dir = tempdir().unwrap();
        let cache = Arc::new(FileLookupCache::new(dir.path().join("lookup-cache.json")));
        cache.remember_word("W:cat", &word_entry("stale cat"), Utc::now());
        let provider = Arc::new(HttpStatusWordProvider {
            http: Arc::new(crate::net::http::HttpTransport::new()),
            url: spawn_status_server("503 Service Unavailable"),
            calls: AtomicUsize::new(0),
        });
        let coordinator = LookupCoordinator::with_cache(
            provider.clone(),
            ScriptedSentenceProvider::new("", 4000, |_| {
                LookupResult::ok(Vec::new(), "net", 0.0, 0.0)
            }),
            Some(cache),
            200,
        );

        let result = coordinator
            .lookup_word("cat", CancellationToken::new(), true)
            .await;
        assert_eq!(result.error, ErrorCode::None);
        assert_eq!(result.source, "stale");
        assert_eq!(result.value.unwrap().word, "stale cat");
        assert_eq!(provider.calls.load(Ordering::SeqCst), 2);
    }

    #[test]
    fn helper_text_rules_match_csharp() {
        assert_eq!(single_line(" a \r\n\r\n b "), "a b");
        assert_eq!(single_line_parts("a\n\nb"), vec!["a", "", "b"]);
        assert_eq!(strip_whitespace(" a\u{0301} b"), "á b".replace(' ', ""));
        let blocks = vec!["One".to_string()];
        let pairs = vec![TextPair {
            text: " One ".to_string(),
            meaning: "一".to_string(),
        }];
        assert_eq!(try_align(&pairs, &blocks), Some(vec!["一".to_string()]));
        let wrong = vec![TextPair {
            text: "one".to_string(),
            meaning: "一".to_string(),
        }];
        assert_eq!(try_align(&wrong, &blocks), None);
    }

    struct PanicOnceWordProvider {
        calls: AtomicUsize,
    }

    #[async_trait]
    impl WordLookupProvider for PanicOnceWordProvider {
        async fn lookup(&self, word: &str, _cancel: CancellationToken) -> LookupResult<WordEntry> {
            let n = self.calls.fetch_add(1, Ordering::SeqCst);
            if n == 0 {
                panic!("simulated provider panic");
            }
            LookupResult::ok(word_entry(word), "net", 1.0, 0.0)
        }
    }

    #[tokio::test]
    async fn flight_recovers_after_provider_panic_and_aborted_waiter() {
        let provider = Arc::new(PanicOnceWordProvider {
            calls: AtomicUsize::new(0),
        });
        let coordinator = LookupCoordinator::new(
            provider.clone(),
            ScriptedSentenceProvider::new("", 4000, |_| {
                LookupResult::ok(Vec::new(), "net", 0.0, 0.0)
            }),
        );

        // First call panics inside spawned flight task; FlightCleanupGuard must wake waiter and clean active slot.
        let res1 = tokio::time::timeout(
            Duration::from_secs(2),
            coordinator.lookup_word("boom", CancellationToken::new(), true),
        )
        .await
        .expect("waiter must not hang after flight panic");
        assert_eq!(res1.error, ErrorCode::Timeout);

        // Subsequent request for the same key rebuilds a fresh flight and succeeds.
        let res2 = tokio::time::timeout(
            Duration::from_secs(2),
            coordinator.lookup_word("boom", CancellationToken::new(), true),
        )
        .await
        .expect("subsequent lookup must succeed");
        assert_eq!(res2.error, ErrorCode::None);
        assert_eq!(res2.value.unwrap().word, "boom");
    }
}
