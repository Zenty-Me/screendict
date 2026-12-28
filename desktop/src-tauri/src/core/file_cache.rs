use chrono::{DateTime, Duration, Utc};
use serde_json::{json, Map, Value};
use std::collections::HashMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

use super::contracts::{TextPair, WordEntry};
use super::storage::{atomic_write_text, default_data_dir, format_utc, parse_utc};

const TTL: Duration = Duration::hours(24);

#[derive(Clone)]
enum CacheNode {
    Word(WordEntry),
    Sentence(String),
}

struct CacheEntry {
    stored_utc: DateTime<Utc>,
    node: CacheNode,
}

struct Inner {
    loaded: bool,
    entries: HashMap<String, CacheEntry>,
}

pub struct FileLookupCache {
    file_path: PathBuf,
    inner: Mutex<Inner>,
}

fn is_fresh(stored_utc: DateTime<Utc>, now: DateTime<Utc>) -> bool {
    let age = now - stored_utc;
    age >= Duration::zero() && age < TTL
}

fn get_string_field(node: &Map<String, Value>, pascal: &str, camel: &str) -> String {
    node.get(pascal)
        .or_else(|| node.get(camel))
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string()
}

fn read_pairs(node: &Map<String, Value>, pascal: &str, camel: &str) -> Vec<TextPair> {
    let Some(values) = node
        .get(pascal)
        .or_else(|| node.get(camel))
        .and_then(Value::as_array)
    else {
        return Vec::new();
    };
    let mut pairs = Vec::new();
    for value in values {
        let Some(obj) = value.as_object() else {
            continue;
        };
        let text = get_string_field(obj, "Text", "text");
        let meaning = get_string_field(obj, "Meaning", "meaning");
        pairs.push(TextPair { text, meaning });
    }
    pairs
}

fn read_string_list(node: &Map<String, Value>, pascal: &str, camel: &str) -> Vec<String> {
    let Some(values) = node
        .get(pascal)
        .or_else(|| node.get(camel))
        .and_then(Value::as_array)
    else {
        return Vec::new();
    };
    values
        .iter()
        .filter_map(|value| value.as_str().map(str::to_string))
        .collect()
}

fn parse_word_entry(value: &Value) -> Option<WordEntry> {
    let node = value.as_object()?;
    Some(WordEntry {
        word: get_string_field(node, "Word", "word"),
        us_phone: get_string_field(node, "UsPhone", "usPhone"),
        uk_phone: get_string_field(node, "UkPhone", "ukPhone"),
        definitions: read_string_list(node, "Definitions", "definitions"),
        forms: read_pairs(node, "Forms", "forms"),
        examples: read_pairs(node, "Examples", "examples"),
        synonyms: read_string_list(node, "Synonyms", "synonyms"),
        phrases: read_pairs(node, "Phrases", "phrases"),
    })
}

fn pairs_to_json(pairs: &[TextPair]) -> Value {
    Value::Array(
        pairs
            .iter()
            .map(|pair| json!({ "Text": pair.text, "Meaning": pair.meaning }))
            .collect(),
    )
}

fn word_entry_to_json(entry: &WordEntry) -> Value {
    json!({
        "Word": entry.word,
        "UsPhone": entry.us_phone,
        "UkPhone": entry.uk_phone,
        "Definitions": entry.definitions,
        "Forms": pairs_to_json(&entry.forms),
        "Examples": pairs_to_json(&entry.examples),
        "Synonyms": entry.synonyms,
        "Phrases": pairs_to_json(&entry.phrases)
    })
}

impl FileLookupCache {
    pub fn new(file_path: impl Into<PathBuf>) -> Self {
        Self {
            file_path: file_path.into(),
            inner: Mutex::new(Inner {
                loaded: false,
                entries: HashMap::new(),
            }),
        }
    }

    pub fn default_path() -> PathBuf {
        default_data_dir().join("lookup-cache.json")
    }

    pub fn file_path(&self) -> &Path {
        &self.file_path
    }

    fn ensure_loaded(&self, inner: &mut Inner) {
        if inner.loaded {
            return;
        }
        inner.loaded = true;
        inner.entries.clear();

        let Ok(text) = fs::read_to_string(&self.file_path) else {
            return;
        };
        let Ok(root) = serde_json::from_str::<Value>(&text) else {
            return;
        };
        let Some(obj) = root.as_object() else {
            return;
        };
        if obj.get("version").and_then(Value::as_i64) != Some(1) {
            return;
        }
        let Some(entries) = obj
            .get("entries")
            .and_then(Value::as_object)
        else {
            return;
        };

        let now = Utc::now();
        for (key, raw) in entries {
            if key.is_empty() {
                continue;
            }
            let Some(entry) = raw.as_object() else {
                continue;
            };
            let Some(stored_text) = entry.get("storedUtc").and_then(Value::as_str) else {
                continue;
            };
            let Some(stored_utc) = parse_utc(stored_text) else {
                continue;
            };
            if !is_fresh(stored_utc, now) {
                continue;
            }
            let Some(value) = entry.get("value") else {
                continue;
            };
            let node = match value {
                Value::String(sentence) if !sentence.is_empty() => {
                    CacheNode::Sentence(sentence.clone())
                }
                Value::Object(_) => match parse_word_entry(value) {
                    Some(word) => CacheNode::Word(word),
                    None => continue,
                },
                _ => continue,
            };
            inner.entries.insert(
                key.clone(),
                CacheEntry {
                    stored_utc,
                    node,
                },
            );
        }
    }

    pub fn read_word(&self, key: &str, now: DateTime<Utc>) -> Option<WordEntry> {
        if key.is_empty() {
            return None;
        }
        let mut inner = self
            .inner
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        self.ensure_loaded(&mut inner);
        let entry = inner.entries.get(key)?;
        if !is_fresh(entry.stored_utc, now) {
            return None;
        }
        match &entry.node {
            CacheNode::Word(word) => Some(word.clone()),
            CacheNode::Sentence(_) => None,
        }
    }

    pub fn read_sentence(&self, key: &str, now: DateTime<Utc>) -> Option<String> {
        if key.is_empty() {
            return None;
        }
        let mut inner = self
            .inner
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        self.ensure_loaded(&mut inner);
        let entry = inner.entries.get(key)?;
        if !is_fresh(entry.stored_utc, now) {
            return None;
        }
        match &entry.node {
            CacheNode::Sentence(sentence) if !sentence.is_empty() => Some(sentence.clone()),
            _ => None,
        }
    }

    pub fn remember_word(&self, key: &str, value: &WordEntry, stored_utc: DateTime<Utc>) {
        if key.is_empty() {
            return;
        }
        let mut inner = self
            .inner
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        self.ensure_loaded(&mut inner);
        inner.entries.insert(
            key.to_string(),
            CacheEntry {
                stored_utc,
                node: CacheNode::Word(value.clone()),
            },
        );
        let _ = self.save_locked(&mut inner);
    }

    pub fn remember_sentence(&self, key: &str, value: &str, stored_utc: DateTime<Utc>) {
        if key.is_empty() || value.is_empty() {
            return;
        }
        let mut inner = self
            .inner
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        self.ensure_loaded(&mut inner);
        inner.entries.insert(
            key.to_string(),
            CacheEntry {
                stored_utc,
                node: CacheNode::Sentence(value.to_string()),
            },
        );
        let _ = self.save_locked(&mut inner);
    }

    pub fn save(&self) -> std::io::Result<()> {
        let mut inner = self
            .inner
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        self.ensure_loaded(&mut inner);
        self.save_locked(&mut inner)
    }

    fn save_locked(&self, inner: &mut Inner) -> std::io::Result<()> {
        let now = Utc::now();
        inner
            .entries
            .retain(|_, entry| is_fresh(entry.stored_utc, now));

        let mut entries = Map::new();
        for (key, entry) in &inner.entries {
            let value = match &entry.node {
                CacheNode::Word(word) => word_entry_to_json(word),
                CacheNode::Sentence(sentence) => Value::String(sentence.clone()),
            };
            entries.insert(
                key.clone(),
                json!({
                    "storedUtc": format_utc(entry.stored_utc),
                    "value": value
                }),
            );
        }
        let root = json!({
            "version": 1,
            "entries": entries
        });
        atomic_write_text(&self.file_path, &root.to_string())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use chrono::Timelike;
    use tempfile::tempdir;

    fn now_seconds() -> DateTime<Utc> {
        Utc::now().with_nanosecond(0).unwrap()
    }

    fn sample_word() -> WordEntry {
        WordEntry {
            word: "example".to_string(),
            us_phone: "/ɪɡˈzæmpəl/".to_string(),
            uk_phone: "/ɪɡˈzɑːmpəl/".to_string(),
            definitions: vec!["a thing".to_string()],
            forms: vec![TextPair {
                text: "examples".to_string(),
                meaning: "plural".to_string(),
            }],
            examples: vec![TextPair {
                text: "An example.".to_string(),
                meaning: "一个例子。".to_string(),
            }],
            synonyms: vec!["sample".to_string()],
            phrases: vec![TextPair {
                text: "for example".to_string(),
                meaning: "例如".to_string(),
            }],
        }
    }

    #[test]
    fn word_cache_round_trip_is_pascal_case_and_lazy_loaded() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("lookup-cache.json");
        let now = now_seconds();
        let cache = FileLookupCache::new(&path);
        assert!(!path.exists());
        cache.remember_word("W:example", &sample_word(), now);
        assert!(path.exists());

        let raw: Value = serde_json::from_str(&fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(raw["version"], 1);
        assert_eq!(raw["entries"]["W:example"]["storedUtc"], format_utc(now));
        assert_eq!(raw["entries"]["W:example"]["value"]["Word"], "example");
        assert_eq!(raw["entries"]["W:example"]["value"]["Forms"][0]["Text"], "examples");

        let reloaded = FileLookupCache::new(&path);
        let word = reloaded.read_word("W:example", now + Duration::hours(23)).unwrap();
        assert_eq!(word, sample_word());
        assert!(reloaded.read_word("W:example", now + Duration::hours(24)).is_none());
        assert!(reloaded.read_sentence("W:example", now).is_none());
        assert!(reloaded.read_word("W:example", now - Duration::seconds(1)).is_none());
    }

    #[test]
    fn sentence_cache_round_trip_and_ttl() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("lookup-cache.json");
        let now = now_seconds();
        let cache = FileLookupCache::new(&path);
        cache.remember_sentence("S:hello world", "你好，世界", now);
        assert_eq!(cache.read_sentence("S:hello world", now).as_deref(), Some("你好，世界"));
        assert!(cache.read_word("S:hello world", now).is_none());
        assert!(cache.remember_sentence("S:empty", "", now) == ());
        assert!(cache.read_sentence("S:empty", now).is_none());
    }

    #[test]
    fn accepts_camel_case_and_ignores_invalid_entries() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("lookup-cache.json");
        let now = now_seconds();
        let stored = format_utc(now);
        let text = json!({
            "version": 1,
            "entries": {
                "W:dog": {
                    "storedUtc": stored,
                    "value": {
                        "word": "dog",
                        "usPhone": "/dɔɡ/",
                        "definitions": ["an animal"],
                        "forms": [{"text": "dogs", "meaning": "plural"}],
                        "synonyms": ["hound"],
                        "examples": [{"text": "A dog.", "meaning": "一只狗。"}],
                        "phrases": []
                    }
                },
                "S:hi": {"storedUtc": stored, "value": "嗨"},
                "W:bad-time": {"storedUtc": "not-a-date", "value": {"word": "x"}},
                "W:bad-node": {"storedUtc": stored, "value": 3},
                "S:empty": {"storedUtc": stored, "value": ""},
                "W:expired": {"storedUtc": format_utc(now - Duration::hours(25)), "value": {"word": "old"}}
            }
        })
        .to_string();
        fs::write(&path, text).unwrap();
        let cache = FileLookupCache::new(&path);
        let dog = cache.read_word("W:dog", now).unwrap();
        assert_eq!(dog.word, "dog");
        assert_eq!(dog.us_phone, "/dɔɡ/");
        assert_eq!(dog.forms[0].meaning, "plural");
        assert_eq!(cache.read_sentence("S:hi", now).as_deref(), Some("嗨"));
        assert!(cache.read_word("W:expired", now).is_none());
        assert!(cache.read_word("W:bad-node", now).is_none());
        assert!(cache.read_sentence("S:empty", now).is_none());
    }

    #[test]
    fn corrupt_files_degrade_to_misses_and_saves_cleanly() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("lookup-cache.json");
        let now = now_seconds();
        for text in ["{", "[]", r#"{"version":2,"entries":{}}"#, r#"{"version":1,"entries":[]}"#] {
            fs::write(&path, text).unwrap();
            let cache = FileLookupCache::new(&path);
            assert!(cache.read_word("W:cat", now).is_none());
            cache.remember_word("W:cat", &sample_word(), now);
            let reloaded = FileLookupCache::new(&path);
            assert!(reloaded.read_word("W:cat", now).is_some());
        }
    }

    #[test]
    fn remember_save_prunes_expired_entries() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("lookup-cache.json");
        let old = Utc::now() - Duration::hours(25);
        let fresh = Utc::now();
        let cache = FileLookupCache::new(&path);
        cache.remember_sentence("S:old", "旧", old);
        cache.remember_sentence("S:fresh", "新", fresh);
        let raw: Value = serde_json::from_str(&fs::read_to_string(&path).unwrap()).unwrap();
        assert!(raw["entries"].get("S:old").is_none());
        assert!(raw["entries"].get("S:fresh").is_some());
    }
}
