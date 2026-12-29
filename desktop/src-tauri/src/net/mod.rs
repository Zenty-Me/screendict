pub mod fallback;
pub mod google_translate;
pub mod http;
pub mod openai;
pub mod updater;
pub mod youdao_audio;
pub mod youdao_sentence;
pub mod youdao_word;

use std::sync::Arc;

use crate::core::contracts::{AppSettings, SentenceProvider};

pub use fallback::FallbackSentenceProvider;
pub use google_translate::GoogleTranslateProvider;
pub use http::HttpTransport;
pub use openai::{test_connection, OpenAiSentenceProvider};
pub use updater::{check_for_update, download_update, parse_latest_release, parse_version};
pub use youdao_audio::YoudaoAudioProvider;
pub use youdao_sentence::{GetUserId, SetUserId, YoudaoSentenceProvider};
pub use youdao_word::YoudaoWordProvider;

pub fn normalize_provider(value: &str) -> String {
    match value.trim().to_ascii_lowercase().as_str() {
        "youdao" => "youdao".to_string(),
        "openai" => "openai".to_string(),
        "google" => "google".to_string(),
        _ => "google".to_string(),
    }
}

pub fn build_sentence_provider(
    http: Arc<HttpTransport>,
    settings: &AppSettings,
    get_user_id: Option<GetUserId>,
    set_user_id: Option<SetUserId>,
) -> Arc<dyn SentenceProvider> {
    let provider = normalize_provider(&settings.translation_provider);
    if provider == "openai" {
        return Arc::new(OpenAiSentenceProvider::new(
            http,
            &settings.open_ai_base_url,
            &settings.open_ai_api_key,
            &settings.open_ai_model,
            settings.open_ai_timeout_ms as i64,
        ));
    }

    let youdao = Arc::new(YoudaoSentenceProvider::new(
        http.clone(),
        get_user_id,
        set_user_id,
    ));
    if provider == "youdao" {
        return youdao;
    }
    Arc::new(FallbackSentenceProvider::new(
        Arc::new(GoogleTranslateProvider::new(http)),
        youdao,
        "google",
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::core::contracts::ErrorCode;

    #[test]
    fn normalize_provider_falls_back_to_google() {
        assert_eq!(normalize_provider("youdao"), "youdao");
        assert_eq!(normalize_provider(" OpenAi "), "openai");
        assert_eq!(normalize_provider("GOOGLE"), "google");
        assert_eq!(normalize_provider(""), "google");
        assert_eq!(normalize_provider("bing"), "google");
    }

    #[test]
    fn build_sentence_provider_selects_expected_cache_ids_and_budgets() {
        let http = Arc::new(HttpTransport::new());

        let mut settings = AppSettings::default();
        assert_eq!(settings.translation_provider, "google");
        let p = build_sentence_provider(http.clone(), &settings, None, None);
        assert_eq!(p.cache_id(), "google");
        assert_eq!(p.total_budget_ms(), 5000);

        settings.translation_provider = "youdao".to_string();
        let p = build_sentence_provider(http.clone(), &settings, None, None);
        assert_eq!(p.cache_id(), "youdao");
        assert_eq!(p.total_budget_ms(), 4000);

        settings.translation_provider = "openai".to_string();
        settings.open_ai_base_url = "https://api.example.com/v1".to_string();
        settings.open_ai_model = "model-x".to_string();
        settings.open_ai_timeout_ms = 20000;
        let p = build_sentence_provider(http.clone(), &settings, None, None);
        assert!(p.cache_id().starts_with("openai:"));
        assert_eq!(p.total_budget_ms(), 20000);

        // Unknown provider names normalize to the Google + Youdao fallback chain.
        settings.translation_provider = "unknown".to_string();
        let p = build_sentence_provider(http, &settings, None, None);
        assert_eq!(p.cache_id(), "google");
        assert_eq!(p.total_budget_ms(), 5000);
    }

    #[tokio::test]
    async fn openai_provider_via_builder_rejects_remote_empty_key() {
        let http = Arc::new(HttpTransport::new());
        let mut settings = AppSettings::default();
        settings.translation_provider = "openai".to_string();
        settings.open_ai_base_url = "https://api.example.com/v1".to_string();
        settings.open_ai_model = "m".to_string();
        let p = build_sentence_provider(http, &settings, None, None);
        let result = p.translate("hello", tokio_util::sync::CancellationToken::new()).await;
        assert_eq!(result.error, ErrorCode::ConfigInvalid);
    }

    fn has_cjk(text: &str) -> bool {
        text.chars()
            .any(|c| ('\u{4E00}'..='\u{9FFF}').contains(&c))
    }

    #[tokio::test]
    #[ignore = "live network: hits translate.googleapis.com through the system proxy"]
    async fn live_google_translate_uses_system_proxy() {
        let provider = GoogleTranslateProvider::new(Arc::new(HttpTransport::new()));
        let result = provider
            .translate(
                "The quick brown fox jumps over the lazy dog.",
                tokio_util::sync::CancellationToken::new(),
            )
            .await;
        eprintln!(
            "google live: error={:?} net_ms={:.0} decode_ms={:.0} value={:?}",
            result.error, result.net_ms, result.decode_ms, result.value
        );
        assert_eq!(result.error, ErrorCode::None);
        let translated = result.value.expect("google returned no translation");
        assert!(has_cjk(&translated), "unexpected translation: {translated}");
    }

    #[tokio::test]
    #[ignore = "live network: hits dict.youdao.com through the system proxy"]
    async fn live_youdao_sentence_uses_system_proxy() {
        let provider = YoudaoSentenceProvider::new(Arc::new(HttpTransport::new()), None, None);
        let result = provider
            .translate(
                "The quick brown fox jumps over the lazy dog.",
                tokio_util::sync::CancellationToken::new(),
            )
            .await;
        eprintln!(
            "youdao live: error={:?} net_ms={:.0} decode_ms={:.0} value={:?}",
            result.error, result.net_ms, result.decode_ms, result.value
        );
        assert_eq!(result.error, ErrorCode::None);
        let translated = result.value.expect("youdao returned no translation");
        assert!(!translated.trim().is_empty());
        assert!(has_cjk(&translated), "unexpected translation: {translated}");
    }
}
