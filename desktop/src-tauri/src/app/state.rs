use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, RwLock};
use std::time::{Duration, Instant};

use tokio_util::sync::CancellationToken;

use crate::core::contracts::{
    AppSettings, CapturedFrame, InPlacePayload, LookupPayload, OcrLayout, Rect, SelectionPayload,
};
use crate::core::coordinator::LookupCoordinator;
use crate::core::file_cache::FileLookupCache;
use crate::core::storage::{default_data_dir, JsonStore, SettingsFile};
use crate::net::{build_sentence_provider, HttpTransport, YoudaoAudioProvider, YoudaoWordProvider};
use crate::platform::ocr::PlatformOcrService;

const DEFAULT_CACHE_CAPACITY: usize = 200;

#[derive(Clone)]
pub struct CropState {
    pub id: String,
    pub bgra: Vec<u8>,
    pub png: Vec<u8>,
    pub width: u32,
    pub height: u32,
    pub origin_x: i32,
    pub origin_y: i32,
    pub dpi_scale: f64,
    pub layout: Option<OcrLayout>,
    pub force_sentence: bool,
}

#[derive(Clone)]
pub struct CapturedFrameState {
    pub frame: CapturedFrame,
    pub generation: u64,
    pub force_sentence: bool,
}

#[derive(Default, Clone)]
pub struct RegisteredShortcuts {
    pub capture: Option<String>,
    pub force_inplace: Option<String>,
    pub quick: Option<String>,
}

impl RegisteredShortcuts {
    pub fn has_capture_and_quick(&self) -> bool {
        self.capture.is_some() && self.quick.is_some()
    }
}

#[derive(Clone, Copy)]
pub enum RequestScope {
    Capture,
    Quick,
    All,
}

struct RequestChannel {
    current_id: u64,
    token: CancellationToken,
}

impl RequestChannel {
    fn new() -> Self {
        Self {
            current_id: 0,
            token: CancellationToken::new(),
        }
    }
}

struct RequestChannels {
    next_id: u64,
    capture: RequestChannel,
    quick: RequestChannel,
}

impl RequestChannels {
    fn new() -> Self {
        Self {
            next_id: 0,
            capture: RequestChannel::new(),
            quick: RequestChannel::new(),
        }
    }

    fn invalidate(&mut self, capture: bool) {
        self.next_id += 1;
        let id = self.next_id;
        let channel = if capture {
            &mut self.capture
        } else {
            &mut self.quick
        };
        channel.current_id = id;
        let previous = std::mem::replace(&mut channel.token, CancellationToken::new());
        previous.cancel();
    }

    fn begin(&mut self, capture: bool) -> (u64, CancellationToken) {
        self.invalidate(capture);
        let channel = if capture {
            &mut self.capture
        } else {
            &mut self.quick
        };
        (channel.current_id, channel.token.clone())
    }

    fn begin_if_current(&mut self, capture: bool, expected_id: u64) -> Option<(u64, CancellationToken)> {
        let current = if capture {
            self.capture.current_id
        } else {
            self.quick.current_id
        };
        if current != expected_id {
            return None;
        }
        Some(self.begin(capture))
    }

    fn cancel(&mut self, scope: RequestScope) {
        match scope {
            RequestScope::Capture => self.invalidate(true),
            RequestScope::Quick => self.invalidate(false),
            RequestScope::All => {
                self.invalidate(true);
                self.invalidate(false);
            }
        }
    }

    fn cancel_capture_if_generation(&mut self, expected_gen: u64) -> bool {
        if self.capture.current_id != expected_gen {
            return false;
        }
        self.invalidate(true);
        true
    }
}

pub struct AppState {
    pub data_dir: PathBuf,
    pub custom_data_dir: Option<PathBuf>,
    pub settings_file: SettingsFile,
    pub settings: Arc<RwLock<AppSettings>>,
    pub settings_write_lock: Arc<Mutex<()>>,
    pub settings_read_only: AtomicBool,
    pub vocab_read_only: AtomicBool,
    pub update_in_progress: AtomicBool,
    pub vocab_load_error: Mutex<String>,
    pub quick_open_seq: AtomicU64,
    pub quick_auto_repositioning: Mutex<Option<Instant>>,
    pub store: Arc<JsonStore>,
    pub http: Arc<HttpTransport>,
    pub audio: Arc<YoudaoAudioProvider>,
    pub ocr: Arc<PlatformOcrService>,
    pub coordinator: Arc<LookupCoordinator>,
    pub current_frame: RwLock<Option<CapturedFrameState>>,
    pub current_crop: RwLock<Option<CropState>>,
    pub audio_files: RwLock<HashMap<String, PathBuf>>,
    pub selection_payload: RwLock<Option<SelectionPayload>>,
    pub popup_payload: RwLock<Option<LookupPayload>>,
    pub inplace_payload: RwLock<Option<InPlacePayload>>,
    pub popup_anchor: Mutex<(i32, i32)>,
    pub registered_shortcuts: Mutex<RegisteredShortcuts>,
    request_channels: Mutex<RequestChannels>,
}

impl AppState {
    pub fn init(custom_data_dir: Option<PathBuf>) -> Self {
        let data_dir = custom_data_dir.clone().unwrap_or_else(default_data_dir);
        let _ = std::fs::create_dir_all(&data_dir);

        let settings_file = SettingsFile::new(data_dir.join("settings.json"));
        let (loaded_settings, settings_read_only) = match settings_file.load() {
            Ok(settings) => (settings, false),
            Err(err) => {
                eprintln!("[ScreenDict] failed to load settings.json, using defaults: {err}");
                (AppSettings::default(), true)
            }
        };
        let settings = Arc::new(RwLock::new(loaded_settings.clone()));
        let settings_write_lock = Arc::new(Mutex::new(()));

        let store = Arc::new(JsonStore::new(
            data_dir.join("vocab.json"),
            loaded_settings.daily_new_limit,
            loaded_settings.daily_review_limit,
        ));
        let (vocab_read_only, vocab_load_error) = match store.load() {
            Ok(()) => (false, String::new()),
            Err(err) => {
                eprintln!("[ScreenDict] failed to load vocab.json: {err}");
                (true, err)
            }
        };

        let file_cache = Arc::new(FileLookupCache::new(data_dir.join("lookup-cache.json")));
        let http = Arc::new(HttpTransport::new());
        let word_provider = Arc::new(YoudaoWordProvider::new(http.clone()));
        let sentence_provider = Self::make_sentence_provider(
            http.clone(),
            &loaded_settings,
            settings.clone(),
            settings_file.file_path().to_path_buf(),
            settings_write_lock.clone(),
            settings_read_only,
        );
        let coordinator = Arc::new(LookupCoordinator::with_cache(
            word_provider,
            sentence_provider,
            Some(file_cache),
            DEFAULT_CACHE_CAPACITY,
        ));
        coordinator.set_allow_stale_cache(loaded_settings.allow_stale_cache);

        let audio = Arc::new(YoudaoAudioProvider::new(
            http.clone(),
            data_dir.join("audio-cache"),
        ));
        let ocr = Arc::new(PlatformOcrService::new());

        Self {
            data_dir,
            custom_data_dir,
            settings_file,
            settings,
            settings_write_lock,
            settings_read_only: AtomicBool::new(settings_read_only),
            vocab_read_only: AtomicBool::new(vocab_read_only),
            update_in_progress: AtomicBool::new(false),
            vocab_load_error: Mutex::new(vocab_load_error),
            quick_open_seq: AtomicU64::new(0),
            quick_auto_repositioning: Mutex::new(None),
            store,
            http,
            audio,
            ocr,
            coordinator,
            current_frame: RwLock::new(None),
            current_crop: RwLock::new(None),
            audio_files: RwLock::new(HashMap::new()),
            selection_payload: RwLock::new(None),
            popup_payload: RwLock::new(None),
            inplace_payload: RwLock::new(None),
            popup_anchor: Mutex::new((200, 200)),
            registered_shortcuts: Mutex::new(RegisteredShortcuts::default()),
            request_channels: Mutex::new(RequestChannels::new()),
        }
    }

    pub fn make_sentence_provider(
        http: Arc<HttpTransport>,
        current: &AppSettings,
        settings_lock: Arc<RwLock<AppSettings>>,
        settings_path: PathBuf,
        settings_write_lock: Arc<Mutex<()>>,
        settings_read_only: bool,
    ) -> Arc<dyn crate::core::contracts::SentenceProvider> {
        let get_settings = settings_lock.clone();
        let get_user_id = Box::new(move || {
            get_settings
                .read()
                .unwrap_or_else(|p| p.into_inner())
                .outfox_search_user_id
                .clone()
        });
        let set_user_id = Box::new(move |id: String| {
            if settings_read_only {
                return;
            }
            let _write_guard = settings_write_lock
                .lock()
                .unwrap_or_else(|p| p.into_inner());
            let mut guard = settings_lock.write().unwrap_or_else(|p| p.into_inner());
            if guard.outfox_search_user_id == id {
                return;
            }
            let mut updated = guard.clone();
            updated.outfox_search_user_id = id;
            let sf = SettingsFile::new(&settings_path);
            match sf.save(&updated) {
                Ok(()) => {
                    *guard = updated;
                }
                Err(err) => {
                    eprintln!("[ScreenDict] failed to persist youdao user id: {err}");
                }
            }
        });
        build_sentence_provider(http, current, Some(get_user_id), Some(set_user_id))
    }

    pub fn current_settings(&self) -> AppSettings {
        self.settings
            .read()
            .unwrap_or_else(|p| p.into_inner())
            .clone()
    }

    pub fn begin_capture_cancelable(&self) -> (u64, CancellationToken) {
        self.request_channels
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .begin(true)
    }

    pub fn begin_capture_if_current(&self, expected_id: u64) -> Option<(u64, CancellationToken)> {
        self.request_channels
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .begin_if_current(true, expected_id)
    }

    pub fn begin_quick_cancelable(&self) -> (u64, CancellationToken) {
        self.request_channels
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .begin(false)
    }

    pub fn cancel_capture(&self) {
        self.cancel_scope(RequestScope::Capture);
    }

    pub fn cancel_capture_if_generation(&self, expected_gen: u64) -> bool {
        self.request_channels
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .cancel_capture_if_generation(expected_gen)
    }

    pub fn cancel_quick(&self) {
        self.cancel_scope(RequestScope::Quick);
    }

    pub fn cancel_scope(&self, scope: RequestScope) {
        self.request_channels
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .cancel(scope);
    }

    pub fn is_latest_capture(&self, id: u64) -> bool {
        self.request_channels
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .capture
            .current_id
            == id
    }

    pub fn take_capture_token_if_current(&self, id: u64) -> Option<CancellationToken> {
        let channels = self
            .request_channels
            .lock()
            .unwrap_or_else(|p| p.into_inner());
        if channels.capture.current_id == id {
            Some(channels.capture.token.clone())
        } else {
            None
        }
    }

    pub fn is_latest_quick(&self, id: u64) -> bool {
        self.request_channels
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .quick
            .current_id
            == id
    }

    pub fn rebuild_sentence_provider(&self, next: &AppSettings) {
        let provider = Self::make_sentence_provider(
            self.http.clone(),
            next,
            self.settings.clone(),
            self.settings_file.file_path().to_path_buf(),
            self.settings_write_lock.clone(),
            self.settings_read_only.load(Ordering::SeqCst),
        );
        self.coordinator.set_sentence_provider(provider);
        self.coordinator.set_allow_stale_cache(next.allow_stale_cache);
    }

    pub fn mark_quick_auto_reposition(&self) {
        *self
            .quick_auto_repositioning
            .lock()
            .unwrap_or_else(|p| p.into_inner()) = Some(Instant::now());
    }

    pub fn is_quick_auto_repositioning(&self) -> bool {
        self.quick_auto_repositioning
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .is_some_and(|at| at.elapsed() < Duration::from_millis(300))
    }

    pub fn set_popup_anchor(&self, x: i32, y: i32) {
        *self.popup_anchor.lock().unwrap_or_else(|p| p.into_inner()) = (x, y);
    }

    pub fn get_popup_anchor(&self) -> (i32, i32) {
        *self.popup_anchor.lock().unwrap_or_else(|p| p.into_inner())
    }

    pub fn crop_rect_anchor(frame: &CapturedFrame, rect: Rect) -> (i32, i32) {
        let x = frame.origin_x + rect.x;
        let y = frame.origin_y + rect.bottom() + 8;
        (x, y)
    }
}

pub(crate) fn selection_cancel_matches(
    frame_id: Option<&str>,
    active_frame_id: Option<&str>,
) -> bool {
    match frame_id {
        None => true,
        Some(id) => active_frame_id == Some(id),
    }
}

pub fn parse_data_dir_arg() -> Option<PathBuf> {
    parse_data_dir_args(std::env::args_os().skip(1))
}

fn parse_data_dir_args<I>(args: I) -> Option<PathBuf>
where
    I: IntoIterator<Item = std::ffi::OsString>,
{
    let mut args = args.into_iter();
    while let Some(arg) = args.next() {
        let s = arg.to_string_lossy();
        let candidate = if s == "--data-dir" {
            args.next().map(PathBuf::from)
        } else if let Some(rest) = s.strip_prefix("--data-dir=") {
            if rest.is_empty() {
                None
            } else {
                Some(PathBuf::from(rest))
            }
        } else {
            None
        };
        if let Some(path) = candidate.filter(|path| !path.as_os_str().is_empty()) {
            return Some(std::path::absolute(&path).unwrap_or(path));
        }
    }
    None
}

pub fn protocol_url(path: &str) -> String {
    let clean = path.trim_start_matches('/');
    #[cfg(windows)]
    {
        format!("http://screendict.localhost/{clean}")
    }
    #[cfg(not(windows))]
    {
        format!("screendict://localhost/{clean}")
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn data_dir_arg_is_absolutized() {
        use std::ffi::OsString;

        let relative = parse_data_dir_args(vec![
            OsString::from("--data-dir"),
            OsString::from("relative-data"),
        ])
        .unwrap();
        assert!(relative.is_absolute());
        assert!(relative.ends_with("relative-data"));

        let equals = parse_data_dir_args(vec![OsString::from("--data-dir=relative-data")]).unwrap();
        assert!(equals.is_absolute());
        assert!(equals.ends_with("relative-data"));

        let absolute = std::path::absolute("abs-data").unwrap();
        let parsed = parse_data_dir_args(vec![
            OsString::from("--data-dir"),
            absolute.as_os_str().to_owned(),
        ])
        .unwrap();
        assert_eq!(parsed, absolute);
    }

    #[test]
    fn capture_generation_guards_newer_capture_and_cancel() {
        let mut channels = RequestChannels::new();
        let (gen_a, token_a) = channels.begin(true);
        assert!(!token_a.is_cancelled());
        assert_eq!(channels.capture.current_id, gen_a);

        // A -> B: starting a newer capture invalidates A's generation and token.
        let (gen_b, token_b) = channels.begin(true);
        assert_ne!(gen_a, gen_b);
        assert!(token_a.is_cancelled());
        assert!(!token_b.is_cancelled());
        assert_eq!(channels.capture.current_id, gen_b);
        assert!(!selection_cancel_matches(Some("frame-a"), Some("frame-b")));
        assert!(selection_cancel_matches(Some("frame-b"), Some("frame-b")));
        assert!(selection_cancel_matches(None, Some("frame-b")));

        // A -> Esc: cancelling the active frame bumps generation and cancels its token.
        channels.cancel(RequestScope::Capture);
        assert_ne!(channels.capture.current_id, gen_b);
        assert!(token_b.is_cancelled());
        assert!(selection_cancel_matches(Some("frame-b"), Some("frame-b")));
    }

    #[test]
    fn cancel_capture_if_generation_keeps_newer_capture_active() {
        let mut channels = RequestChannels::new();
        let (gen_1, token_1) = channels.begin(true);
        let (gen_2, token_2) = channels.begin(true);
        assert!(token_1.is_cancelled());
        assert!(!token_2.is_cancelled());

        // A delayed hide from generation 1 must not cancel generation 2.
        assert!(!channels.cancel_capture_if_generation(gen_1));
        assert_eq!(channels.capture.current_id, gen_2);
        assert!(!token_2.is_cancelled());

        // Cancelling the current generation bumps it and cancels its token.
        assert!(channels.cancel_capture_if_generation(gen_2));
        assert_ne!(channels.capture.current_id, gen_2);
        assert!(token_2.is_cancelled());
    }

    #[test]
    fn retry_cannot_steal_generation_from_newer_capture() {
        let mut channels = RequestChannels::new();
        let (gen_a, _token_a) = channels.begin(true);
        let (gen_b, token_b) = channels.begin(true);

        // Delayed retry for A must fail atomically and leave B intact.
        assert!(channels.begin_if_current(true, gen_a).is_none());
        assert_eq!(channels.capture.current_id, gen_b);
        assert!(!token_b.is_cancelled());

        // Retry for current capture B succeeds atomically and advances generation.
        let (gen_b_retry, token_b_retry) = channels
            .begin_if_current(true, gen_b)
            .expect("current capture retry should succeed");
        assert!(gen_b_retry > gen_b);
        assert!(token_b.is_cancelled());
        assert!(!token_b_retry.is_cancelled());
    }
}
