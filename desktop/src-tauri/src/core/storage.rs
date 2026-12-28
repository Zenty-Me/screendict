use chrono::{DateTime, Datelike, Local, NaiveDate, NaiveDateTime, Utc};
use serde_json::{json, Map, Value};
use std::collections::HashMap;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Mutex, MutexGuard};
use uuid::Uuid;

use super::contracts::{AppSettings, DailyUsage, GradeReceipt, GradeSnapshot, VocabItem};
use super::review_schedule;
use super::text_rules::normalize_word_key;

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

pub fn default_data_dir() -> PathBuf {
    if let Some(dir) = dirs::config_dir() {
        return dir.join("screendict");
    }
    if let Ok(appdata) = std::env::var("APPDATA") {
        return PathBuf::from(appdata).join("screendict");
    }
    std::env::current_dir()
        .unwrap_or_else(|_| PathBuf::from("."))
        .join("screendict")
}

pub(crate) fn atomic_write_text(path: &Path, text: &str) -> std::io::Result<()> {
    if let Some(parent) = path.parent() {
        if !parent.as_os_str().is_empty() {
            fs::create_dir_all(parent)?;
        }
    }

    let mut temp_name = path.as_os_str().to_os_string();
    temp_name.push(format!(".{}.tmp", Uuid::new_v4().simple()));
    let temp_path = PathBuf::from(temp_name);

    let result = (|| {
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temp_path)?;
        file.write_all(text.as_bytes())?;
        file.sync_all()?;
        drop(file);
        fs::rename(&temp_path, path)
    })();

    if result.is_err() {
        let _ = fs::remove_file(&temp_path);
    }
    result
}

pub(crate) fn format_utc(value: DateTime<Utc>) -> String {
    let value = value.with_timezone(&Utc);
    format!(
        "{}.{:07}Z",
        value.format("%Y-%m-%dT%H:%M:%S"),
        value.timestamp_subsec_nanos() / 100
    )
}

pub(crate) fn parse_utc(text: &str) -> Option<DateTime<Utc>> {
    if text.is_empty() {
        return None;
    }
    if let Ok(parsed) = DateTime::parse_from_rfc3339(text) {
        return Some(parsed.with_timezone(&Utc));
    }
    for format in [
        "%Y-%m-%dT%H:%M:%S%.f",
        "%Y-%m-%d %H:%M:%S%.f",
        "%Y-%m-%dT%H:%M:%S",
        "%Y-%m-%d %H:%M:%S",
    ] {
        if let Ok(naive) = NaiveDateTime::parse_from_str(text, format) {
            return Some(naive.and_utc());
        }
    }
    NaiveDate::parse_from_str(text, "%Y-%m-%d")
        .ok()
        .and_then(|date| date.and_hms_opt(0, 0, 0))
        .map(|naive| naive.and_utc())
}

fn get_i32(obj: &Map<String, Value>, key: &str, fallback: i32) -> Result<i32, String> {
    match obj.get(key) {
        None | Some(Value::Null) => Ok(fallback),
        Some(value) => value
            .as_i64()
            .and_then(|number| i32::try_from(number).ok())
            .ok_or_else(|| format!("settings.json '{key}' must be an integer.")),
    }
}

fn get_nullable_i32(obj: &Map<String, Value>, key: &str) -> Result<Option<i32>, String> {
    match obj.get(key) {
        None | Some(Value::Null) => Ok(None),
        Some(value) => value
            .as_i64()
            .and_then(|number| i32::try_from(number).ok())
            .map(Some)
            .ok_or_else(|| format!("settings.json '{key}' must be an integer.")),
    }
}

fn get_bool(obj: &Map<String, Value>, key: &str, fallback: bool) -> Result<bool, String> {
    match obj.get(key) {
        None | Some(Value::Null) => Ok(fallback),
        Some(Value::Bool(value)) => Ok(*value),
        Some(_) => Err(format!("settings.json '{key}' must be a boolean.")),
    }
}

fn get_string(obj: &Map<String, Value>, key: &str) -> Result<String, String> {
    match obj.get(key) {
        None | Some(Value::Null) => Ok(String::new()),
        Some(Value::String(value)) => Ok(value.clone()),
        Some(_) => Err(format!("settings.json '{key}' must be a string.")),
    }
}

const READ_ONLY_ERROR: &str =
    "配置文件或词库加载失败，已转为只读以防覆盖原数据，请修复文件后重启";

pub fn normalize_provider(value: &str) -> String {
    let normalized = value.trim().to_lowercase();
    match normalized.as_str() {
        "youdao" | "openai" | "google" => normalized,
        _ => "google".to_string(),
    }
}

pub struct SettingsFile {
    file_path: PathBuf,
    load_failed: AtomicBool,
}

impl SettingsFile {
    pub fn new(file_path: impl Into<PathBuf>) -> Self {
        Self {
            file_path: file_path.into(),
            load_failed: AtomicBool::new(false),
        }
    }

    pub fn default_path() -> PathBuf {
        default_data_dir().join("settings.json")
    }

    pub fn file_path(&self) -> &Path {
        &self.file_path
    }

    pub fn is_read_only(&self) -> bool {
        self.load_failed.load(Ordering::SeqCst)
    }

    pub fn load(&self) -> Result<AppSettings, String> {
        let result = self.load_inner();
        self.load_failed.store(result.is_err(), Ordering::SeqCst);
        result
    }

    fn load_inner(&self) -> Result<AppSettings, String> {
        let text = match fs::read_to_string(&self.file_path) {
            Ok(text) => text,
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => {
                return Ok(AppSettings::default());
            }
            Err(err) => return Err(err.to_string()),
        };
        let root: Value = serde_json::from_str(&text)
            .map_err(|_| "settings.json is not valid JSON.".to_string())?;
        let obj = root
            .as_object()
            .ok_or_else(|| "settings.json root must be an object.".to_string())?;
        if obj.get("version").and_then(Value::as_i64) != Some(1) {
            return Err("Unsupported settings.json version.".to_string());
        }

        let mut settings = AppSettings {
            hotkey_modifiers: get_i32(obj, "hotkeyModifiers", 1)?,
            hotkey_vk: get_i32(obj, "hotkeyVk", 90)?,
            quick_hotkey_modifiers: get_i32(obj, "quickHotkeyModifiers", 1)?,
            quick_hotkey_vk: get_i32(obj, "quickHotkeyVk", 81)?,
            review_auto_audio: get_bool(obj, "reviewAutoAudio", true)?,
            daily_new_limit: get_i32(obj, "dailyNewLimit", 100)?,
            daily_review_limit: get_i32(obj, "dailyReviewLimit", 100)?,
            us_audio: get_bool(obj, "usAudio", true)?,
            outfox_search_user_id: get_string(obj, "outfoxSearchUserId")?,
            allow_stale_cache: get_bool(obj, "allowStaleCache", true)?,
            run_at_startup: get_bool(obj, "runAtStartup", false)?,
            quick_launcher_x: get_nullable_i32(obj, "quickLauncherX")?,
            quick_launcher_y: get_nullable_i32(obj, "quickLauncherY")?,
            translation_provider: normalize_provider(&get_string(obj, "translationProvider")?),
            open_ai_base_url: get_string(obj, "openAiBaseUrl")?,
            open_ai_api_key: get_string(obj, "openAiApiKey")?,
            open_ai_model: get_string(obj, "openAiModel")?,
            open_ai_timeout_ms: get_i32(obj, "openAiTimeoutMs", 15000)?,
        };

        if settings.quick_launcher_x.is_none() || settings.quick_launcher_y.is_none() {
            settings.quick_launcher_x = None;
            settings.quick_launcher_y = None;
        }
        if settings.daily_new_limit < 0 {
            return Err("settings.json has a negative dailyNewLimit.".to_string());
        }
        if settings.daily_review_limit < 0 {
            return Err("settings.json has a negative dailyReviewLimit.".to_string());
        }
        if settings.open_ai_timeout_ms < 0 {
            return Err("settings.json has a negative openAiTimeoutMs.".to_string());
        }
        Ok(settings)
    }

    pub fn save(&self, settings: &AppSettings) -> Result<(), String> {
        if self.is_read_only() {
            return Err(READ_ONLY_ERROR.to_string());
        }
        let mut root = json!({
            "version": 1,
            "hotkeyModifiers": settings.hotkey_modifiers,
            "hotkeyVk": settings.hotkey_vk,
            "quickHotkeyModifiers": settings.quick_hotkey_modifiers,
            "quickHotkeyVk": settings.quick_hotkey_vk,
            "reviewAutoAudio": settings.review_auto_audio,
            "dailyNewLimit": settings.daily_new_limit,
            "dailyReviewLimit": settings.daily_review_limit,
            "usAudio": settings.us_audio,
            "allowStaleCache": settings.allow_stale_cache,
            "outfoxSearchUserId": &settings.outfox_search_user_id,
            "runAtStartup": settings.run_at_startup,
            "translationProvider": normalize_provider(&settings.translation_provider),
            "openAiBaseUrl": &settings.open_ai_base_url,
            "openAiApiKey": &settings.open_ai_api_key,
            "openAiModel": &settings.open_ai_model,
            "openAiTimeoutMs": if settings.open_ai_timeout_ms > 0 { settings.open_ai_timeout_ms } else { 15000 }
        });
        if let (Some(x), Some(y)) = (settings.quick_launcher_x, settings.quick_launcher_y) {
            if let Some(obj) = root.as_object_mut() {
                obj.insert("quickLauncherX".to_string(), json!(x));
                obj.insert("quickLauncherY".to_string(), json!(y));
            }
        }
        let text = root.to_string();
        atomic_write_text(&self.file_path, &text).map_err(|err| err.to_string())
    }
}

struct StateSnapshot {
    items: Vec<VocabItem>,
    daily_day: String,
    daily_new: i32,
    daily_review: i32,
}

impl StateSnapshot {
    fn take(state: &StoreState) -> Self {
        Self {
            items: state.items.clone(),
            daily_day: state.daily_day.clone(),
            daily_new: state.daily_new,
            daily_review: state.daily_review,
        }
    }

    fn restore(self, state: &mut StoreState) {
        state.items = self.items;
        rebuild_index(state);
        state.daily_day = self.daily_day;
        state.daily_new = self.daily_new;
        state.daily_review = self.daily_review;
    }
}

struct StoreState {
    items: Vec<VocabItem>,
    index: HashMap<String, usize>,
    daily_day: String,
    daily_new: i32,
    daily_review: i32,
    daily_new_limit: i32,
    daily_review_limit: i32,
}

fn rebuild_index(state: &mut StoreState) {
    let mut index = HashMap::with_capacity(state.items.len());
    for (position, item) in state.items.iter().enumerate() {
        index.insert(normalize_word_key(&item.word), position);
    }
    state.index = index;
}

fn read_daily_counter(daily: &Map<String, Value>, key: &str) -> Result<i32, String> {
    let Some(value) = daily.get(key) else {
        return Ok(0);
    };
    if value.is_null() {
        return Ok(0);
    }
    let Some(number) = value.as_i64() else {
        return Err(format!(
            "vocab.json 'daily.{key}' must be a non-negative integer."
        ));
    };
    if number < 0 || number > i32::MAX as i64 {
        return Err(format!(
            "vocab.json 'daily.{key}' must be a non-negative integer."
        ));
    }
    Ok(number as i32)
}

fn read_optional_string(node: &Map<String, Value>, key: &str) -> Result<String, String> {
    match node.get(key) {
        None | Some(Value::Null) => Ok(String::new()),
        Some(Value::String(value)) => Ok(value.clone()),
        Some(_) => Err(format!("vocab.json '{key}' must be a string.")),
    }
}

fn read_optional_count(node: &Map<String, Value>, key: &str) -> Result<i32, String> {
    match node.get(key) {
        None | Some(Value::Null) => Ok(0),
        Some(value) => match value.as_i64() {
            Some(number) if (0..=i32::MAX as i64).contains(&number) => Ok(number as i32),
            _ => Err(format!(
                "vocab.json '{key}' must be a non-negative integer."
            )),
        },
    }
}

fn read_optional_date(
    node: &Map<String, Value>,
    key: &str,
    fallback: DateTime<Utc>,
) -> Result<DateTime<Utc>, String> {
    match node.get(key) {
        None | Some(Value::Null) => Ok(fallback),
        Some(Value::String(text)) => parse_utc(text)
            .ok_or_else(|| format!("vocab.json '{key}' must be a valid timestamp string.")),
        Some(_) => Err(format!("vocab.json '{key}' must be a valid timestamp string.")),
    }
}

fn read_optional_ease(node: &Map<String, Value>) -> Result<f64, String> {
    match node.get("ease") {
        None | Some(Value::Null) => Ok(2.5),
        Some(value) => match value.as_f64() {
            Some(ease) if ease.is_finite() && ease >= 1.3 => Ok(ease),
            _ => Err("vocab.json 'ease' must be a finite number >= 1.3.".to_string()),
        },
    }
}

fn read_optional_bool(
    node: &Map<String, Value>,
    key: &str,
    fallback: bool,
) -> Result<bool, String> {
    match node.get(key) {
        None | Some(Value::Null) => Ok(fallback),
        Some(Value::Bool(value)) => Ok(*value),
        Some(_) => Err(format!("vocab.json '{key}' must be a boolean.")),
    }
}

fn parse_definitions(node: &Map<String, Value>) -> Result<Vec<String>, String> {
    match node.get("defs") {
        None | Some(Value::Null) => Ok(Vec::new()),
        Some(Value::Array(values)) => {
            let mut definitions = Vec::with_capacity(values.len());
            for value in values {
                if value.is_null() {
                    definitions.push(String::new());
                } else if let Some(text) = value.as_str() {
                    definitions.push(text.to_string());
                } else {
                    return Err("vocab.json 'defs' entries must be strings.".to_string());
                }
            }
            Ok(definitions)
        }
        Some(_) => Err("vocab.json 'defs' must be an array.".to_string()),
    }
}

fn parse_item(node: &Map<String, Value>) -> Result<VocabItem, String> {
    let word = node
        .get("w")
        .and_then(Value::as_str)
        .filter(|value| !value.is_empty())
        .ok_or_else(|| "vocab.json contains a word entry without 'w'.".to_string())?
        .to_string();

    let added_at = read_optional_date(node, "addedAt", Utc::now())?;
    let reps = read_optional_count(node, "reps")?;
    let lapses = read_optional_count(node, "lapses")?;
    let phone = read_optional_string(node, "phone")?;
    let definitions = parse_definitions(node)?;
    let context = read_optional_string(node, "ctx")?;
    let ease = read_optional_ease(node)?;
    let interval = read_optional_count(node, "interval")?;
    if interval > review_schedule::MAX_INTERVAL_DAYS {
        return Err(format!(
            "vocab.json 'interval' must be between 0 and {}.",
            review_schedule::MAX_INTERVAL_DAYS
        ));
    }
    let due = read_optional_date(node, "due", added_at)?;
    let has_been_graded = read_optional_bool(node, "hasBeenGraded", reps > 0 || lapses > 0)?;

    Ok(VocabItem {
        word,
        phone,
        definitions,
        context,
        added_at,
        ease,
        interval,
        due,
        reps,
        lapses,
        has_been_graded,
    })
}

fn word_to_value(item: &VocabItem) -> Value {
    json!({
        "w": &item.word,
        "phone": &item.phone,
        "defs": &item.definitions,
        "ctx": &item.context,
        "addedAt": format_utc(item.added_at),
        "ease": item.ease,
        "interval": item.interval,
        "due": format_utc(item.due),
        "reps": item.reps,
        "lapses": item.lapses,
        "hasBeenGraded": item.has_been_graded
    })
}

fn serialize_state(state: &StoreState) -> String {
    let words: Vec<Value> = state.items.iter().map(word_to_value).collect();
    json!({
        "version": 1,
        "daily": {
            "day": &state.daily_day,
            "new": state.daily_new,
            "review": state.daily_review
        },
        "words": words
    })
    .to_string()
}

fn save_state(state: &StoreState, path: &Path) -> Result<(), String> {
    let text = serialize_state(state);
    atomic_write_text(path, &text).map_err(|err| err.to_string())
}

fn ensure_day(state: &mut StoreState, now: DateTime<Utc>) {
    let day = now
        .with_timezone(&Local)
        .format("%Y-%m-%d")
        .to_string();
    if state.daily_day == day {
        return;
    }
    state.daily_day = day;
    state.daily_new = 0;
    state.daily_review = 0;
}

fn upsert_core(state: &mut StoreState, item: &VocabItem) -> Result<(), String> {
    let key = normalize_word_key(&item.word);
    if key.is_empty() {
        return Err("Word must not be empty.".to_string());
    }

    if let Some(&position) = state.index.get(&key) {
        let existing = &mut state.items[position];
        if !item.context.is_empty() {
            existing.context = item.context.clone();
        }
        if !item.phone.is_empty() {
            existing.phone = item.phone.clone();
        }
        if !item.definitions.is_empty() {
            existing.definitions = item.definitions.clone();
        }
        return Ok(());
    }

    let added_at = if item.added_at.year() <= 1 {
        Utc::now()
    } else {
        item.added_at
    };
    let card = VocabItem {
        word: item.word.trim().to_string(),
        phone: item.phone.clone(),
        definitions: item.definitions.clone(),
        context: item.context.clone(),
        added_at,
        ease: 2.5,
        interval: 0,
        due: added_at,
        reps: 0,
        lapses: 0,
        has_been_graded: false,
    };
    let position = state.items.len();
    state.items.push(card);
    state.index.insert(key, position);
    Ok(())
}

struct ParsedStore {
    items: Vec<VocabItem>,
    index: HashMap<String, usize>,
    daily_day: String,
    daily_new: i32,
    daily_review: i32,
}

fn parse_store_file(path: &Path) -> Result<Option<ParsedStore>, String> {
    let text = match fs::read_to_string(path) {
        Ok(text) => text,
        Err(err) if err.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(err) => return Err(err.to_string()),
    };
    let root: Value = serde_json::from_str(&text)
        .map_err(|_| "vocab.json is not valid JSON.".to_string())?;
    let obj = root
        .as_object()
        .ok_or_else(|| "vocab.json root must be an object.".to_string())?;
    if obj.get("version").and_then(Value::as_i64) != Some(1) {
        return Err("Unsupported vocab.json version.".to_string());
    }

    let mut daily_day = String::new();
    let mut daily_new = 0;
    let mut daily_review = 0;
    match obj.get("daily") {
        None | Some(Value::Null) => {}
        Some(Value::Object(daily)) => {
            if let Some(day_value) = daily.get("day") {
                if !day_value.is_null() {
                    let text = day_value.as_str().ok_or_else(|| {
                        "vocab.json 'daily.day' must be a yyyy-MM-dd date string.".to_string()
                    })?;
                    if !text.is_empty()
                        && (text.len() != 10
                            || NaiveDate::parse_from_str(text, "%Y-%m-%d").is_err())
                    {
                        return Err(
                            "vocab.json 'daily.day' must be a yyyy-MM-dd date string.".to_string()
                        );
                    }
                    daily_day = text.to_string();
                }
            }
            daily_new = read_daily_counter(daily, "new")?;
            daily_review = read_daily_counter(daily, "review")?;
        }
        Some(_) => return Err("vocab.json 'daily' must be an object.".to_string()),
    }

    let words = obj
        .get("words")
        .and_then(Value::as_array)
        .ok_or_else(|| "vocab.json 'words' must be an array.".to_string())?;
    let mut items = Vec::with_capacity(words.len());
    let mut index = HashMap::with_capacity(words.len());
    for raw in words {
        let node = raw
            .as_object()
            .ok_or_else(|| "vocab.json contains a non-object word entry.".to_string())?;
        let item = parse_item(node)?;
        let key = normalize_word_key(&item.word);
        if key.is_empty() {
            return Err(format!(
                "词库包含无效词条（归一化后为空）: {:?}",
                item.word
            ));
        }
        if index.contains_key(&key) {
            continue;
        }
        let position = items.len();
        index.insert(key, position);
        items.push(item);
    }

    Ok(Some(ParsedStore {
        items,
        index,
        daily_day,
        daily_new,
        daily_review,
    }))
}

pub struct JsonStore {
    file_path: PathBuf,
    state: Mutex<StoreState>,
    load_failed: AtomicBool,
}

impl JsonStore {
    pub fn new(
        file_path: impl Into<PathBuf>,
        daily_new_limit: i32,
        daily_review_limit: i32,
    ) -> Self {
        Self {
            file_path: file_path.into(),
            state: Mutex::new(StoreState {
                items: Vec::new(),
                index: HashMap::new(),
                daily_day: String::new(),
                daily_new: 0,
                daily_review: 0,
                daily_new_limit,
                daily_review_limit,
            }),
            load_failed: AtomicBool::new(false),
        }
    }

    pub fn default_path() -> PathBuf {
        default_data_dir().join("vocab.json")
    }

    pub fn file_path(&self) -> &Path {
        &self.file_path
    }

    pub fn is_read_only(&self) -> bool {
        self.load_failed.load(Ordering::SeqCst)
    }

    fn ensure_writable(&self) -> Result<(), String> {
        if self.is_read_only() {
            Err(READ_ONLY_ERROR.to_string())
        } else {
            Ok(())
        }
    }

    pub fn load(&self) -> Result<(), String> {
        let parsed = match parse_store_file(&self.file_path) {
            Ok(parsed) => {
                self.load_failed.store(false, Ordering::SeqCst);
                parsed
            }
            Err(err) => {
                self.load_failed.store(true, Ordering::SeqCst);
                return Err(err);
            }
        };
        let mut state = lock(&self.state);
        match parsed {
            Some(parsed) => {
                state.items = parsed.items;
                state.index = parsed.index;
                state.daily_day = parsed.daily_day;
                state.daily_new = parsed.daily_new;
                state.daily_review = parsed.daily_review;
            }
            None => {
                state.items.clear();
                state.index.clear();
                state.daily_day.clear();
                state.daily_new = 0;
                state.daily_review = 0;
            }
        }
        Ok(())
    }

    pub fn save(&self) -> Result<(), String> {
        self.ensure_writable()?;
        let state = lock(&self.state);
        save_state(&state, &self.file_path)
    }

    pub fn upsert(&self, item: &VocabItem) -> Result<(), String> {
        let mut state = lock(&self.state);
        upsert_core(&mut state, item)
    }

    pub fn upsert_and_save(&self, item: &VocabItem) -> Result<(), String> {
        self.ensure_writable()?;
        let mut state = lock(&self.state);
        let snapshot = StateSnapshot::take(&state);
        upsert_core(&mut state, item)?;
        if let Err(err) = save_state(&state, &self.file_path) {
            snapshot.restore(&mut state);
            return Err(err);
        }
        Ok(())
    }

    pub fn delete(&self, word: &str) -> bool {
        let key = normalize_word_key(word);
        if key.is_empty() {
            return false;
        }
        let mut state = lock(&self.state);
        let Some(position) = state.index.get(&key).copied() else {
            return false;
        };
        state.items.remove(position);
        rebuild_index(&mut state);
        true
    }

    pub fn delete_and_save(&self, word: &str) -> Result<bool, String> {
        self.ensure_writable()?;
        let key = normalize_word_key(word);
        if key.is_empty() {
            return Ok(false);
        }
        let mut state = lock(&self.state);
        let Some(position) = state.index.get(&key).copied() else {
            return Ok(false);
        };
        let snapshot = StateSnapshot::take(&state);
        state.items.remove(position);
        rebuild_index(&mut state);
        if let Err(err) = save_state(&state, &self.file_path) {
            snapshot.restore(&mut state);
            return Err(err);
        }
        Ok(true)
    }

    pub fn get(&self, word: &str) -> Option<VocabItem> {
        let key = normalize_word_key(word);
        if key.is_empty() {
            return None;
        }
        let state = lock(&self.state);
        state
            .index
            .get(&key)
            .and_then(|&position| state.items.get(position))
            .cloned()
    }

    pub fn all(&self) -> Vec<VocabItem> {
        let state = lock(&self.state);
        state.items.clone()
    }

    pub fn is_saved(&self, word: &str) -> bool {
        let key = normalize_word_key(word);
        if key.is_empty() {
            return false;
        }
        let state = lock(&self.state);
        state.index.contains_key(&key)
    }

    pub fn count(&self) -> usize {
        let state = lock(&self.state);
        state.items.len()
    }

    pub fn count_due(&self, now: DateTime<Utc>) -> usize {
        let state = lock(&self.state);
        state.items.iter().filter(|item| item.due <= now).count()
    }

    pub fn get_daily_used(&self, now: DateTime<Utc>) -> (i32, i32) {
        let mut state = lock(&self.state);
        ensure_day(&mut state, now);
        (state.daily_new, state.daily_review)
    }

    pub fn due(&self, now: DateTime<Utc>, limit: i32) -> Vec<VocabItem> {
        if limit <= 0 {
            return Vec::new();
        }
        let mut state = lock(&self.state);
        ensure_day(&mut state, now);
        let mut due: Vec<&VocabItem> = state.items.iter().filter(|item| item.due <= now).collect();
        due.sort_by(|left, right| {
            left.due
                .cmp(&right.due)
                .then_with(|| left.word.cmp(&right.word))
        });

        let mut new_left = state.daily_new_limit as i64 - state.daily_new as i64;
        let mut review_left = state.daily_review_limit as i64 - state.daily_review as i64;
        let mut result = Vec::new();
        for item in due {
            if item.has_been_graded {
                if review_left <= 0 {
                    continue;
                }
                review_left -= 1;
            } else {
                if new_left <= 0 {
                    continue;
                }
                new_left -= 1;
            }
            result.push(item.clone());
            if result.len() >= limit as usize {
                break;
            }
        }
        result
    }

    pub fn grade_and_save(
        &self,
        word: &str,
        q: i32,
        now: DateTime<Utc>,
        count_quota: bool,
    ) -> Result<GradeReceipt, String> {
        self.grade_and_save_checked(word, q, now, count_quota, None, None)
    }

    pub fn grade_and_save_checked(
        &self,
        word: &str,
        q: i32,
        now: DateTime<Utc>,
        count_quota: bool,
        expected_added_at: Option<&str>,
        session_day: Option<&str>,
    ) -> Result<GradeReceipt, String> {
        self.ensure_writable()?;
        if !matches!(q, 1 | 3 | 5) {
            return Err(format!("Grade must be 1, 3 or 5. (got {q})"));
        }
        let key = normalize_word_key(word);
        if key.is_empty() {
            return Err(format!("Word not found: {word}"));
        }

        let mut state = lock(&self.state);
        let Some(position) = state.index.get(&key).copied() else {
            return Err(format!("Word not found: {word}"));
        };
        let today = now.with_timezone(&Local).format("%Y-%m-%d").to_string();
        if let Some(expected_day) = session_day.filter(|d| !d.is_empty()) {
            if expected_day != today {
                return Err("复习日期已切换，已刷新今日复习列表".to_string());
            }
        }
        if let Some(expected_added) = expected_added_at.filter(|s| !s.is_empty()) {
            let current_added = serde_json::to_value(state.items[position].added_at)
                .ok()
                .and_then(|v| v.as_str().map(str::to_string))
                .unwrap_or_else(|| state.items[position].added_at.to_rfc3339());
            let parsed_match = DateTime::parse_from_rfc3339(expected_added)
                .map(|dt| dt.with_timezone(&Utc) == state.items[position].added_at)
                .unwrap_or(false);
            if current_added != expected_added && !parsed_match {
                return Err("词条已变更，已刷新复习列表".to_string());
            }
        }

        let snapshot = StateSnapshot::take(&state);
        let before_usage = DailyUsage {
            day: state.daily_day.clone(),
            new_used: state.daily_new,
            review_used: state.daily_review,
        };
        let before_item = state.items[position].clone();
        let after = review_schedule::preview(&before_item, q, now)?;
        let was_graded = before_item.has_been_graded;

        ensure_day(&mut state, now);
        if count_quota {
            if was_graded {
                if state.daily_review_limit >= 0 && state.daily_review >= state.daily_review_limit {
                    return Err(format!(
                        "今日复习额度已用完（上限 {}）",
                        state.daily_review_limit
                    ));
                }
            } else if state.daily_new_limit >= 0 && state.daily_new >= state.daily_new_limit {
                return Err(format!("今日新词额度已用完（上限 {}）", state.daily_new_limit));
            }
        }

        {
            let item = &mut state.items[position];
            item.ease = after.ease;
            item.interval = after.interval;
            item.due = after.due;
            item.reps = after.reps;
            item.lapses = after.lapses;
            item.has_been_graded = after.has_been_graded;
        }

        if count_quota {
            if was_graded {
                state.daily_review += 1;
            } else {
                state.daily_new += 1;
            }
        }

        let receipt = GradeReceipt {
            before: GradeSnapshot {
                item: before_item,
                usage: before_usage,
            },
            after: state.items[position].clone(),
            usage: DailyUsage {
                day: state.daily_day.clone(),
                new_used: state.daily_new,
                review_used: state.daily_review,
            },
        };

        if let Err(err) = save_state(&state, &self.file_path) {
            snapshot.restore(&mut state);
            return Err(err);
        }
        Ok(receipt)
    }

    pub fn restore_snapshot(&self, snapshot: &GradeSnapshot) -> Result<(), String> {
        self.ensure_writable()?;
        let today = Local::now().format("%Y-%m-%d").to_string();
        if snapshot.usage.day != today {
            return Err("无法撤销昨天的复习记录".to_string());
        }
        let key = normalize_word_key(&snapshot.item.word);
        if key.is_empty() {
            return Err(format!("Word not found: {}", snapshot.item.word));
        }
        let mut state = lock(&self.state);
        let Some(position) = state.index.get(&key).copied() else {
            return Err(format!("Word not found: {}", snapshot.item.word));
        };
        if state.items[position].added_at != snapshot.item.added_at {
            return Err(format!(
                "无法撤销 {}：该词已被删除或重新添加",
                snapshot.item.word
            ));
        }
        let undo = StateSnapshot::take(&state);
        {
            let item = &mut state.items[position];
            item.ease = snapshot.item.ease;
            item.interval = snapshot.item.interval;
            item.due = snapshot.item.due;
            item.reps = snapshot.item.reps;
            item.lapses = snapshot.item.lapses;
            item.has_been_graded = snapshot.item.has_been_graded;
        }
        state.daily_day = snapshot.usage.day.clone();
        state.daily_new = snapshot.usage.new_used;
        state.daily_review = snapshot.usage.review_used;

        if let Err(err) = save_state(&state, &self.file_path) {
            undo.restore(&mut state);
            return Err(err);
        }
        Ok(())
    }

    pub fn update_limits(&self, daily_new_limit: i32, daily_review_limit: i32) {
        let mut state = lock(&self.state);
        state.daily_new_limit = daily_new_limit;
        state.daily_review_limit = daily_review_limit;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use chrono::{Duration, TimeZone};
    use tempfile::tempdir;

    fn utc(y: i32, m: u32, d: u32) -> DateTime<Utc> {
        Utc.with_ymd_and_hms(y, m, d, 12, 0, 0).unwrap()
    }

    #[test]
    fn settings_missing_uses_defaults_and_round_trips() {
        let dir = tempdir().unwrap();
        let file = SettingsFile::new(dir.path().join("settings.json"));
        let defaults = file.load().unwrap();
        assert_eq!(defaults, AppSettings::default());

        let mut settings = defaults.clone();
        settings.hotkey_vk = 65;
        settings.review_auto_audio = false;
        settings.daily_new_limit = 7;
        settings.quick_launcher_x = Some(-10);
        settings.quick_launcher_y = Some(20);
        settings.translation_provider = "  OpenAI ".to_string();
        settings.open_ai_timeout_ms = 0;
        file.save(&settings).unwrap();

        let loaded = file.load().unwrap();
        assert_eq!(loaded.hotkey_vk, 65);
        assert!(!loaded.review_auto_audio);
        assert_eq!(loaded.daily_new_limit, 7);
        assert_eq!(loaded.quick_launcher_x, Some(-10));
        assert_eq!(loaded.quick_launcher_y, Some(20));
        assert_eq!(loaded.translation_provider, "openai");
        assert_eq!(loaded.open_ai_timeout_ms, 15000);

        let raw: Value = serde_json::from_str(&fs::read_to_string(file.file_path()).unwrap()).unwrap();
        assert_eq!(raw["version"], 1);
        assert_eq!(raw["quickLauncherX"], -10);
        assert_eq!(raw["quickLauncherY"], 20);
    }

    #[test]
    fn settings_normalizes_partial_launcher_and_provider() {
        let dir = tempdir().unwrap();
        let file = SettingsFile::new(dir.path().join("settings.json"));
        fs::write(
            file.file_path(),
            r#"{"version":1,"dailyNewLimit":0,"quickLauncherX":12,"translationProvider":"weird"}"#,
        )
        .unwrap();
        let loaded = file.load().unwrap();
        assert_eq!(loaded.quick_launcher_x, None);
        assert_eq!(loaded.quick_launcher_y, None);
        assert_eq!(loaded.translation_provider, "google");
        assert_eq!(normalize_provider("  Youdao "), "youdao");
        assert_eq!(normalize_provider(""), "google");
    }

    #[test]
    fn settings_rejects_invalid_documents() {
        let dir = tempdir().unwrap();
        let file = SettingsFile::new(dir.path().join("settings.json"));
        for (text, expected) in [
            ("{", "settings.json is not valid JSON."),
            ("[]", "settings.json root must be an object."),
            (r#"{"version":2}"#, "Unsupported settings.json version."),
            (
                r#"{"version":1,"dailyNewLimit":-1}"#,
                "settings.json has a negative dailyNewLimit.",
            ),
            (
                r#"{"version":1,"dailyReviewLimit":-1}"#,
                "settings.json has a negative dailyReviewLimit.",
            ),
            (
                r#"{"version":1,"openAiTimeoutMs":-1}"#,
                "settings.json has a negative openAiTimeoutMs.",
            ),
        ] {
            fs::write(file.file_path(), text).unwrap();
            assert_eq!(file.load().unwrap_err(), expected);
        }
    }

    #[test]
    fn store_round_trip_preserves_schema_and_unknown_timestamp_forms() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        let store = JsonStore::new(&path, 100, 100);
        let mut item = VocabItem::new("Cat", utc(2026, 1, 2));
        item.phone = "/kæt/".to_string();
        item.definitions = vec!["a small animal".to_string()];
        item.context = "the cat sat".to_string();
        store.upsert_and_save(&item).unwrap();

        let raw: Value = serde_json::from_str(&fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(raw["version"], 1);
        assert_eq!(raw["words"][0]["w"], "Cat");
        assert_eq!(raw["words"][0]["addedAt"], "2026-01-02T12:00:00.0000000Z");
        assert_eq!(raw["words"][0]["due"], "2026-01-02T12:00:00.0000000Z");

        let reloaded = JsonStore::new(&path, 100, 100);
        reloaded.load().unwrap();
        assert_eq!(reloaded.count(), 1);
        assert_eq!(reloaded.get("cat").unwrap().definitions, vec!["a small animal"]);
        assert_eq!(reloaded.get("CAT").unwrap().phone, "/kæt/");
    }

    #[test]
    fn store_rejects_bad_files_without_replacing_state() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        let store = JsonStore::new(&path, 100, 100);
        store.upsert(&VocabItem::new("keep", utc(2026, 1, 1))).unwrap();

        for (text, expected) in [
            ("{", "vocab.json is not valid JSON."),
            ("[]", "vocab.json root must be an object."),
            (r#"{"version":2,"words":[]}"#, "Unsupported vocab.json version."),
            (
                r#"{"version":1,"daily":5,"words":[]}"#,
                "vocab.json 'daily' must be an object.",
            ),
            (
                r#"{"version":1,"daily":{"day":"bad"},"words":[]}"#,
                "vocab.json 'daily.day' must be a yyyy-MM-dd date string.",
            ),
            (
                r#"{"version":1,"daily":{"new":-1},"words":[]}"#,
                "vocab.json 'daily.new' must be a non-negative integer.",
            ),
            (r#"{"version":1}"#, "vocab.json 'words' must be an array."),
            (
                r#"{"version":1,"words":[1]}"#,
                "vocab.json contains a non-object word entry.",
            ),
            (
                r#"{"version":1,"words":[{}]}"#,
                "vocab.json contains a word entry without 'w'.",
            ),
            (
                r#"{"version":1,"words":[{"w":"a","defs":[1]}]}"#,
                "vocab.json 'defs' entries must be strings.",
            ),
            (
                r#"{"version":1,"words":[{"w":"a","ease":1.2}]}"#,
                "vocab.json 'ease' must be a finite number >= 1.3.",
            ),
            (
                r#"{"version":1,"words":[{"w":"a","addedAt":"nope"}]}"#,
                "vocab.json 'addedAt' must be a valid timestamp string.",
            ),
        ] {
            fs::write(&path, text).unwrap();
            assert_eq!(store.load().unwrap_err(), expected, "input: {text}");
            assert_eq!(store.count(), 1);
            assert!(store.is_saved("keep"));
        }
    }

    #[test]
    fn store_rejects_punctuation_only_word_and_enters_read_only() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        let text = r#"{"version":1,"words":[{"w":"...","due":"2020-01-01"},{"w":"cat","due":"2021-01-01"}]}"#;
        fs::write(&path, text).unwrap();
        let store = JsonStore::new(&path, 100, 100);

        assert_eq!(
            store.load().unwrap_err(),
            "词库包含无效词条（归一化后为空）: \"...\""
        );
        assert!(store.is_read_only());
        assert!(store.save().is_err());
        assert!(store
            .upsert_and_save(&VocabItem::new("dog", Utc::now()))
            .is_err());
        assert_eq!(fs::read_to_string(&path).unwrap(), text);
    }

    #[test]
    fn store_deduplicates_loaded_words_and_accepts_legacy_timestamps() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        fs::write(
            &path,
            r#"{"version":1,"daily":{"day":"2026-01-02","new":3,"review":4},"words":[
                {"w":"Apple","addedAt":"2026-01-01 10:00:00","due":"2026-01-01 10:00:00","reps":0,"lapses":0},
                {"w":"apple","defs":["second"]},
                {"w":"Banana","defs":null,"hasBeenGraded":false}
            ]}"#,
        )
        .unwrap();
        let store = JsonStore::new(&path, 100, 100);
        store.load().unwrap();
        assert_eq!(store.count(), 2);
        assert_eq!(store.get("apple").unwrap().definitions.len(), 0);
        assert!(store.get("banana").unwrap().has_been_graded == false);
        assert_eq!(store.get_daily_used(utc(2026, 1, 2)), (3, 4));
    }

    #[test]
    fn upsert_updates_content_but_keeps_srs() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        let store = JsonStore::new(&path, 100, 100);
        let now = utc(2026, 2, 1);
        let mut first = VocabItem::new("word", now);
        first.phone = "old".to_string();
        first.definitions = vec!["old".to_string()];
        store.upsert(&first).unwrap();
        let receipt = store.grade_and_save("word", 3, now, true).unwrap();
        assert_eq!(receipt.after.reps, 1);

        let mut update = VocabItem::new("WORD", now);
        update.definitions = vec!["new".to_string()];
        update.context = "ctx".to_string();
        store.upsert(&update).unwrap();
        let item = store.get("word").unwrap();
        assert_eq!(item.definitions, vec!["new"]);
        assert_eq!(item.context, "ctx");
        assert_eq!(item.phone, "old");
        assert_eq!(item.reps, 1);
        assert_eq!(item.interval, 1);
        assert!(item.has_been_graded);

        assert!(store.upsert(&VocabItem::new("!!!", now)).is_err());
        assert!(!store.delete("missing"));
        assert!(store.delete("word"));
        assert_eq!(store.count(), 0);
    }

    #[test]
    fn due_applies_daily_quotas_and_order() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        let store = JsonStore::new(&path, 2, 1);
        let actual_now = Utc::now();
        let base = actual_now - Duration::days(1);
        let new1 = VocabItem::new("zeta", base);
        store.upsert(&new1).unwrap();
        let new2 = VocabItem::new("alpha", base + Duration::seconds(1));
        store.upsert(&new2).unwrap();
        let new3 = VocabItem::new("beta", base + Duration::seconds(2));
        store.upsert(&new3).unwrap();

        let review = VocabItem::new("review", base + Duration::seconds(3));
        store.upsert(&review).unwrap();
        // Force the loaded SRS flag and due time through a grade snapshot restore.
        let snap = GradeSnapshot {
            item: VocabItem {
                has_been_graded: true,
                ..review
            },
            usage: DailyUsage {
                day: actual_now
                    .with_timezone(&chrono::Local)
                    .format("%Y-%m-%d")
                    .to_string(),
                new_used: 0,
                review_used: 0,
            },
        };
        store.restore_snapshot(&snap).unwrap();

        let now = Utc::now();
        let due = store.due(now, 10);
        assert_eq!(due.len(), 3);
        assert_eq!(due[0].word, "zeta");
        assert_eq!(due[1].word, "alpha");
        assert_eq!(due[2].word, "review");
        assert_eq!(store.count_due(now), 4);
        assert_eq!(store.get_daily_used(now), (0, 0));
    }

    #[test]
    fn grade_quota_and_restore_snapshot() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        let store = JsonStore::new(&path, 100, 100);
        let now = Utc::now();
        store.upsert(&VocabItem::new("word", now)).unwrap();
        store.get_daily_used(now);
        let receipt = store.grade_and_save("word", 1, now, true).unwrap();
        assert_eq!(receipt.before.usage.new_used, 0);
        assert_eq!(receipt.after.lapses, 1);
        assert!(receipt.after.has_been_graded);
        assert_eq!(receipt.usage.new_used, 1);
        assert_eq!(receipt.usage.review_used, 0);

        let second = store.grade_and_save("WORD", 5, now, true).unwrap();
        assert_eq!(second.before.item.lapses, 1);
        assert_eq!(second.usage.new_used, 1);
        assert_eq!(second.usage.review_used, 1);

        store.restore_snapshot(&receipt.before).unwrap();
        let restored = store.get("word").unwrap();
        assert_eq!(restored.lapses, 0);
        assert_eq!(restored.reps, 0);
        assert!(!restored.has_been_graded);
        assert_eq!(store.get_daily_used(now), (0, 0));
        assert!(store.grade_and_save("missing", 3, now, true).is_err());
        assert!(store.grade_and_save("word", 2, now, true).is_err());
    }

    #[test]
    fn save_failure_rolls_back_state() {
        let dir = tempdir().unwrap();
        let blocked = dir.path().join("file");
        fs::write(&blocked, "not a directory").unwrap();
        let path = blocked.join("vocab.json");
        let store = JsonStore::new(&path, 100, 100);
        let item = VocabItem::new("cat", Utc::now());
        assert!(store.upsert_and_save(&item).is_err());
        assert_eq!(store.count(), 0);
    }

    #[test]
    fn settings_read_only_after_load_failure_blocks_save() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("settings.json");
        let file = SettingsFile::new(&path);
        fs::write(&path, "{").unwrap();
        assert!(file.load().is_err());
        assert!(file.is_read_only());
        assert!(file.save(&AppSettings::default()).is_err());
        assert_eq!(fs::read_to_string(&path).unwrap(), "{");

        let missing = SettingsFile::new(dir.path().join("missing.json"));
        assert_eq!(missing.load().unwrap(), AppSettings::default());
        assert!(!missing.is_read_only());
        missing.save(&AppSettings::default()).unwrap();

        let unreadable_path = dir.path().join("settings-dir");
        fs::create_dir(&unreadable_path).unwrap();
        let unreadable = SettingsFile::new(&unreadable_path);
        assert!(unreadable.load().is_err());
        assert!(unreadable.is_read_only());
        assert!(unreadable.save(&AppSettings::default()).is_err());
    }

    #[test]
    fn store_read_only_after_load_failure_blocks_saves_without_touching_disk() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        for (text, expected) in [
            ("{", "vocab.json is not valid JSON."),
            (
                r#"{"version":2,"words":[]}"#,
                "Unsupported vocab.json version.",
            ),
        ] {
            fs::write(&path, text).unwrap();
            let store = JsonStore::new(&path, 10, 10);
            assert_eq!(store.load().unwrap_err(), expected);
            assert!(store.is_read_only());
            assert!(store.save().is_err());
            assert!(store
                .upsert_and_save(&VocabItem::new("cat", Utc::now()))
                .is_err());
            assert!(store.delete_and_save("cat").is_err());
            assert!(store.grade_and_save("cat", 3, Utc::now(), true).is_err());
            let snapshot = GradeSnapshot {
                item: VocabItem::new("cat", Utc::now()),
                usage: DailyUsage {
                    day: String::new(),
                    new_used: 0,
                    review_used: 0,
                },
            };
            assert!(store.restore_snapshot(&snapshot).is_err());
            assert_eq!(fs::read_to_string(&path).unwrap(), text);
        }

        let unreadable_path = dir.path().join("vocab-dir");
        fs::create_dir(&unreadable_path).unwrap();
        let unreadable = JsonStore::new(&unreadable_path, 10, 10);
        assert!(unreadable.load().is_err());
        assert!(unreadable.is_read_only());
        assert!(unreadable.save().is_err());

        let missing = JsonStore::new(dir.path().join("missing.json"), 10, 10);
        missing.load().unwrap();
        assert!(!missing.is_read_only());
        missing
            .upsert_and_save(&VocabItem::new("cat", Utc::now()))
            .unwrap();
    }

    #[test]
    fn restore_snapshot_rejects_stale_undo_after_delete_and_readd() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        let store = JsonStore::new(&path, 100, 100);
        let now = Utc::now();
        store
            .upsert_and_save(&VocabItem::new("cat", now))
            .unwrap();
        store.get_daily_used(now);
        let receipt = store.grade_and_save("cat", 3, now, true).unwrap();
        assert!(store.delete_and_save("cat").unwrap());
        let readded_time = now + Duration::hours(1);
        store
            .upsert_and_save(&VocabItem::new("cat", readded_time))
            .unwrap();

        let err = store.restore_snapshot(&receipt.before).unwrap_err();
        assert!(err.contains("删除或重新添加"), "{err}");
        let item = store.get("cat").unwrap();
        assert_eq!(item.added_at, readded_time);
        assert_eq!(item.reps, 0);
        assert_eq!(item.lapses, 0);
        assert_eq!(store.get_daily_used(now), (1, 0));
    }

    #[test]
    fn restore_snapshot_rejects_cross_day_undo_without_touching_state_or_disk() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        let store = JsonStore::new(&path, 100, 100);
        let now = Utc::now();
        store
            .upsert_and_save(&VocabItem::new("cat", now))
            .unwrap();
        store.get_daily_used(now);
        let receipt = store.grade_and_save("cat", 3, now, true).unwrap();
        let disk_before = fs::read(&path).unwrap();
        let yesterday = Local::now()
            .date_naive()
            .pred_opt()
            .unwrap()
            .format("%Y-%m-%d")
            .to_string();
        let mut snapshot = receipt.before.clone();
        snapshot.usage.day = yesterday;

        let err = store.restore_snapshot(&snapshot).unwrap_err();
        assert_eq!(err, "无法撤销昨天的复习记录");
        assert_eq!(store.get("cat").unwrap().reps, 1);
        assert_eq!(store.get_daily_used(now), (1, 0));
        assert_eq!(fs::read(&path).unwrap(), disk_before);
    }

    #[test]
    fn store_rejects_unschedulable_interval_without_panicking() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        fs::write(
            &path,
            r#"{"version":1,"words":[{"w":"test","reps":2,"interval":40000000,"due":"2025-01-01"}]}"#,
        )
        .unwrap();
        let store = JsonStore::new(&path, 100, 100);
        let err = store.load().unwrap_err();
        assert!(err.contains("interval"), "{err}");
        assert!(store.is_read_only());
    }

    #[test]
    fn grade_and_save_enforces_daily_limits_unless_count_quota_false() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        let store = JsonStore::new(&path, 1, 1);
        let now = Utc::now();
        store
            .upsert_and_save(&VocabItem::new("new-one", now))
            .unwrap();
        store
            .upsert_and_save(&VocabItem::new("new-two", now))
            .unwrap();

        let today = now.with_timezone(&Local).format("%Y-%m-%d").to_string();
        for word in ["review-one", "review-two"] {
            let item = VocabItem::new(word, now);
            store.upsert(&item).unwrap();
            let graded = VocabItem {
                has_been_graded: true,
                ..item
            };
            store
                .restore_snapshot(&GradeSnapshot {
                    item: graded,
                    usage: DailyUsage {
                        day: today.clone(),
                        new_used: 0,
                        review_used: 0,
                    },
                })
                .unwrap();
        }

        let first_new = store.grade_and_save("new-one", 3, now, true).unwrap();
        assert_eq!(first_new.usage.new_used, 1);
        let err = store.grade_and_save("new-two", 3, now, true).unwrap_err();
        assert!(err.contains("新词额度"), "{err}");
        let item = store.get("new-two").unwrap();
        assert_eq!(item.reps, 0);
        assert_eq!(item.interval, 0);
        assert!(!item.has_been_graded);
        assert_eq!(store.get_daily_used(now), (1, 0));
        store.grade_and_save("new-two", 3, now, false).unwrap();
        assert_eq!(store.get_daily_used(now), (1, 0));

        store.grade_and_save("review-one", 3, now, true).unwrap();
        assert_eq!(store.get_daily_used(now), (1, 1));
        let err = store
            .grade_and_save("review-two", 3, now, true)
            .unwrap_err();
        assert!(err.contains("复习额度"), "{err}");
        let item = store.get("review-two").unwrap();
        assert_eq!(item.reps, 0);
        assert_eq!(item.interval, 0);
        assert_eq!(store.get_daily_used(now), (1, 1));
        store.grade_and_save("review-two", 3, now, false).unwrap();
        assert_eq!(store.get_daily_used(now), (1, 1));
    }

    #[test]
    fn grade_and_save_checked_rejects_stale_day_and_replaced_card() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("vocab.json");
        let store = JsonStore::new(&path, 10, 10);
        let day1 = Utc.with_ymd_and_hms(2026, 12, 28, 10, 0, 0).unwrap();
        let day2 = Utc.with_ymd_and_hms(2026, 12, 29, 10, 0, 0).unwrap();
        store.upsert_and_save(&VocabItem::new("alpha", day1)).unwrap();

        let day1_str = day1.with_timezone(&Local).format("%Y-%m-%d").to_string();
        let day2_str = day2.with_timezone(&Local).format("%Y-%m-%d").to_string();
        let added1 = day1.to_rfc3339();

        // Cross-day repractice submission with previous session_day is rejected without mutating state.
        let err = store
            .grade_and_save_checked("alpha", 3, day2, false, Some(&added1), Some(&day1_str))
            .unwrap_err();
        assert!(err.contains("日期"), "{err}");
        assert_eq!(store.get("alpha").unwrap().reps, 0);

        // Delete & re-add under same word with new addedAt; stale addedAt is rejected.
        store.delete_and_save("alpha").unwrap();
        store.upsert_and_save(&VocabItem::new("alpha", day2)).unwrap();
        let err = store
            .grade_and_save_checked("alpha", 3, day2, false, Some(&added1), Some(&day2_str))
            .unwrap_err();
        assert!(err.contains("变更"), "{err}");
        assert_eq!(store.get("alpha").unwrap().reps, 0);

        // Matching addedAt and local day succeeds.
        let added2 = day2.to_rfc3339();
        let receipt = store
            .grade_and_save_checked("alpha", 3, day2, true, Some(&added2), Some(&day2_str))
            .unwrap();
        assert_eq!(receipt.usage.new_used, 1);
    }
}
