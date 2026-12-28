use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, RwLock};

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
}

pub struct AppState {
    pub data_dir: PathBuf,
    pub custom_data_dir: Option<PathBuf>,
    pub settings_file: SettingsFile,
    pub settings: Arc<RwLock<AppSettings>>,
    pub store: Arc<JsonStore>,
    pub http: Arc<HttpTransport>,
    pub audio: Arc<YoudaoAudioProvider>,
    pub ocr: Arc<PlatformOcrService>,
    pub coordinator: Arc<LookupCoordinator>,
    pub current_frame: RwLock<Option<CapturedFrame>>,
    pub current_crop: RwLock<Option<CropState>>,
    pub audio_files: RwLock<HashMap<String, PathBuf>>,
    pub selection_payload: RwLock<Option<SelectionPayload>>,
    pub popup_payload: RwLock<Option<LookupPayload>>,
    pub inplace_payload: RwLock<Option<InPlacePayload>>,
    pub popup_anchor: Mutex<(i32, i32)>,
    pub registered_shortcuts: Mutex<(Option<String>, Option<String>)>,
    request_seq: AtomicU64,
    active_cancel: Mutex<CancellationToken>,
}

impl AppState {
    pub fn init(custom_data_dir: Option<PathBuf>) -> Self {
        let data_dir = custom_data_dir.clone().unwrap_or_else(default_data_dir);
        let _ = std::fs::create_dir_all(&data_dir);

        let settings_file = SettingsFile::new(data_dir.join("settings.json"));
        let loaded_settings = settings_file.load().unwrap_or_else(|err| {
            eprintln!("[ScreenDict] failed to load settings.json, using defaults: {err}");
            AppSettings::default()
        });
        let settings = Arc::new(RwLock::new(loaded_settings.clone()));

        let store = Arc::new(JsonStore::new(
            data_dir.join("vocab.json"),
            loaded_settings.daily_new_limit,
            loaded_settings.daily_review_limit,
        ));
        if let Err(err) = store.load() {
            eprintln!("[ScreenDict] failed to load vocab.json: {err}");
        }

        let file_cache = Arc::new(FileLookupCache::new(data_dir.join("lookup-cache.json")));
        let http = Arc::new(HttpTransport::new());
        let word_provider = Arc::new(YoudaoWordProvider::new(http.clone()));
        let sentence_provider = Self::make_sentence_provider(
            http.clone(),
            &loaded_settings,
            settings.clone(),
            settings_file.file_path().to_path_buf(),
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
            registered_shortcuts: Mutex::new((None, None)),
            request_seq: AtomicU64::new(0),
            active_cancel: Mutex::new(CancellationToken::new()),
        }
    }

    pub fn make_sentence_provider(
        http: Arc<HttpTransport>,
        current: &AppSettings,
        settings_lock: Arc<RwLock<AppSettings>>,
        settings_path: PathBuf,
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
            let updated = {
                let mut guard = settings_lock.write().unwrap_or_else(|p| p.into_inner());
                if guard.outfox_search_user_id == id {
                    return;
                }
                guard.outfox_search_user_id = id;
                guard.clone()
            };
            let sf = SettingsFile::new(&settings_path);
            let _ = sf.save(&updated);
        });
        build_sentence_provider(http, current, Some(get_user_id), Some(set_user_id))
    }

    pub fn current_settings(&self) -> AppSettings {
        self.settings
            .read()
            .unwrap_or_else(|p| p.into_inner())
            .clone()
    }

    pub fn next_request_id(&self) -> u64 {
        self.request_seq.fetch_add(1, Ordering::SeqCst) + 1
    }

    pub fn begin_cancelable(&self) -> (u64, CancellationToken) {
        let id = self.next_request_id();
        let token = CancellationToken::new();
        let prev = {
            let mut guard = self.active_cancel.lock().unwrap_or_else(|p| p.into_inner());
            std::mem::replace(&mut *guard, token.clone())
        };
        prev.cancel();
        (id, token)
    }

    pub fn cancel_active(&self) {
        let prev = {
            let mut guard = self.active_cancel.lock().unwrap_or_else(|p| p.into_inner());
            std::mem::replace(&mut *guard, CancellationToken::new())
        };
        prev.cancel();
        self.coordinator.cancel_all();
    }

    pub fn is_latest_request(&self, id: u64) -> bool {
        self.request_seq.load(Ordering::SeqCst) == id
    }

    pub fn rebuild_sentence_provider(&self, next: &AppSettings) {
        let provider = Self::make_sentence_provider(
            self.http.clone(),
            next,
            self.settings.clone(),
            self.settings_file.file_path().to_path_buf(),
        );
        self.coordinator.set_sentence_provider(provider);
        self.coordinator.set_allow_stale_cache(next.allow_stale_cache);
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

pub fn parse_data_dir_arg() -> Option<PathBuf> {
    let mut args = std::env::args_os().skip(1);
    while let Some(arg) = args.next() {
        let s = arg.to_string_lossy();
        if s == "--data-dir" {
            if let Some(val) = args.next() {
                let p = PathBuf::from(val);
                if !p.as_os_str().is_empty() {
                    return Some(p);
                }
            }
        } else if let Some(rest) = s.strip_prefix("--data-dir=") {
            if !rest.is_empty() {
                return Some(PathBuf::from(rest));
            }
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
