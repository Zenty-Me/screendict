use std::sync::atomic::Ordering;
use std::sync::Arc;

use chrono::{Local, Utc};
use tauri::{AppHandle, Emitter, LogicalSize, Manager, PhysicalPosition, State};
use tauri_plugin_opener::OpenerExt;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

use crate::app::state::{
    protocol_url, selection_cancel_matches, AppState, CapturedFrameState, CropState,
    RegisteredShortcuts, RequestScope,
};
use crate::app::{apply_hotkeys_for_settings, force_inplace_modifiers, restore_registered_shortcuts};
use crate::app::windows::{
    commit_selection_crop_main, hide_window, publish_inplace_if_latest, publish_popup_if_latest,
};
use crate::core::contracts::{
    AppInfo, AppSettings, AudioProvider, AudioUrlResult, DailyUsage, ErrorCode, GradePreviewResult,
    GradeReceipt, GradeSnapshot, InPlaceBlockView, InPlacePayload, LookupIntent, LookupPayload,
    OpenAiTestResult, Rect, ReviewSessionPayload, SelectionPayload, UpdateCheckResult, VocabItem,
};
use crate::core::paragraph_layout::group_paragraphs;
use crate::core::review_schedule;
use crate::core::text_rules::{classify, clean_ocr_text, is_capture_dictionary_word, normalize_word_key};
use crate::net::{check_for_update, download_update, test_connection};
use crate::platform::capture::{crop_frame, monitor_at_point};
use crate::platform::hotkey::MOD_SHIFT;
use crate::platform::self_update::{launch_staged_update, stage_update_exe};
use crate::platform::startup::set_run_at_startup;
use crate::platform::window::clamp_to_work_area;

const APP_NAME: &str = "ScreenDict";
const DUE_SESSION_LIMIT: i32 = 200;

fn settings_read_only_error() -> String {
    "设置文件读取失败，当前为只读模式，无法保存设置".to_string()
}

fn vocab_read_only_error() -> String {
    "词库文件读取失败，当前为只读模式，无法修改词库".to_string()
}

fn ensure_vocab_writable(state: &AppState) -> Result<(), String> {
    if state.vocab_read_only.load(Ordering::SeqCst) {
        Err(vocab_read_only_error())
    } else {
        Ok(())
    }
}

#[tauri::command]
pub fn selection_get_payload(state: State<'_, Arc<AppState>>) -> Option<SelectionPayload> {
    state
        .selection_payload
        .read()
        .unwrap_or_else(|p| p.into_inner())
        .clone()
}

fn selection_cancel_targets_uncommitted(
    frame_id: Option<&str>,
    active_frame_id: Option<&str>,
    selection_payload_frame_id: Option<&str>,
) -> bool {
    let target_frame_id = active_frame_id.or(selection_payload_frame_id);
    target_frame_id.is_some() && selection_cancel_matches(frame_id, target_frame_id)
}

fn cancel_uncommitted_selection(state: &AppState, frame_id: Option<&str>) -> bool {
    let active_frame_id = {
        let frames = state
            .current_frame
            .read()
            .unwrap_or_else(|p| p.into_inner());
        frames
            .as_ref()
            .filter(|active| state.is_latest_capture(active.generation))
            .map(|active| active.frame.id.clone())
    };
    let selection_payload_frame_id = state
        .selection_payload
        .read()
        .unwrap_or_else(|p| p.into_inner())
        .as_ref()
        .map(|payload| payload.frame_id.clone());
    if !selection_cancel_targets_uncommitted(
        frame_id,
        active_frame_id.as_deref(),
        selection_payload_frame_id.as_deref(),
    ) {
        return false;
    }
    state.cancel_capture();
    *state
        .current_frame
        .write()
        .unwrap_or_else(|p| p.into_inner()) = None;
    *state
        .selection_payload
        .write()
        .unwrap_or_else(|p| p.into_inner()) = None;
    true
}

#[tauri::command]
pub fn selection_cancel(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    frame_id: Option<String>,
) -> Result<(), String> {
    if cancel_uncommitted_selection(state.inner(), frame_id.as_deref()) {
        if let Some(win) = app.get_webview_window("selection") {
            let _ = win.hide();
        }
    }
    Ok(())
}

#[tauri::command]
pub async fn selection_submit(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    frame_id: String,
    rect: Rect,
) -> Result<(), String> {
    let active = {
        let mut guard = state
            .current_frame
            .write()
            .unwrap_or_else(|p| p.into_inner());
        if guard.is_none() {
            return Err("截图已失效，请重新框选".to_string());
        }
        if !guard
            .as_ref()
            .is_some_and(|active| active.frame.id == frame_id)
        {
            return Err("截图帧不匹配，请重新框选".to_string());
        }
        let is_latest = guard
            .as_ref()
            .is_some_and(|active| state.is_latest_capture(active.generation));
        let active = guard.take();
        if !is_latest {
            return Err("截图已失效，请重新框选".to_string());
        }
        active
    };
    let Some(active) = active else {
        return Err("截图已失效，请重新框选".to_string());
    };
    let frame_gen = active.generation;
    let frame_snapshot = active.frame.clone();
    let crop_result =
        tauri::async_runtime::spawn_blocking(move || crop_frame(&frame_snapshot, rect)).await;
    let crop = match crop_result {
        Ok(Ok(crop)) => crop,
        Ok(Err(err)) => {
            restore_active_frame_if_latest(&state, active, frame_gen);
            return Err(err);
        }
        Err(err) => {
            restore_active_frame_if_latest(&state, active, frame_gen);
            return Err(format!("选区裁剪失败: {err}"));
        }
    };

    let (bgra, crop_w, crop_h, png) = crop;
    let crop_id = Uuid::new_v4().to_string();
    let frame = &active.frame;
    let crop_origin_x = frame.origin_x + rect.x.max(0);
    let crop_origin_y = frame.origin_y + rect.y.max(0);
    let anchor = AppState::crop_rect_anchor(frame, rect);
    let dpi_scale = frame.dpi_scale;
    let force_sentence = active.force_sentence;

    let crop_state = CropState {
        id: crop_id.clone(),
        bgra: bgra.clone(),
        png,
        width: crop_w,
        height: crop_h,
        origin_x: crop_origin_x,
        origin_y: crop_origin_y,
        dpi_scale,
        layout: None,
        force_sentence,
    };

    // Atomically verify generation, hide selection window, and commit crop on the main thread
    // so an older crop cannot hide a newer capture's selection window.
    let Some(cancel) = commit_selection_crop_main(&app, state.inner(), frame_gen, crop_state)?
    else {
        return Ok(());
    };

    let req_id = frame_gen;
    let app_clone = app.clone();
    let state_arc = state.inner().clone();
    tauri::async_runtime::spawn(async move {
        run_ocr_and_translate(
            app_clone,
            state_arc,
            req_id,
            cancel,
            crop_id,
            bgra,
            crop_w,
            crop_h,
            crop_origin_x,
            crop_origin_y,
            anchor,
            dpi_scale,
            true,
            force_sentence,
            false,
        )
        .await;
    });
    Ok(())
}

fn should_lookup_word_popup(from_inplace: bool, force_sentence: bool, cleaned: &str) -> bool {
    !from_inplace && !force_sentence && is_capture_dictionary_word(cleaned, false)
}

fn restore_active_frame_if_latest(
    state: &AppState,
    active: CapturedFrameState,
    frame_gen: u64,
) {
    if !state.is_latest_capture(frame_gen) {
        return;
    }
    let mut guard = state
        .current_frame
        .write()
        .unwrap_or_else(|p| p.into_inner());
    if guard.is_none() && state.is_latest_capture(frame_gen) {
        *guard = Some(active);
    }
}

#[allow(clippy::too_many_arguments)]
async fn run_ocr_and_translate(
    app: AppHandle,
    state: Arc<AppState>,
    req_id: u64,
    cancel: CancellationToken,
    crop_id: String,
    bgra: Vec<u8>,
    crop_w: u32,
    crop_h: u32,
    origin_x: i32,
    origin_y: i32,
    anchor: (i32, i32),
    dpi_scale: f64,
    use_cache: bool,
    force_sentence: bool,
    from_inplace: bool,
) {
    let settings = state.current_settings();
    let ocr_res = state
        .ocr
        .recognize_layout(&bgra, crop_w, crop_h, cancel.clone())
        .await;
    if cancel.is_cancelled() || !state.is_latest_capture(req_id) {
        return;
    }
    if !ocr_res.error.is_ok() {
        if from_inplace {
            let payload = InPlacePayload {
                request_id: req_id,
                crop_id: crop_id.clone(),
                crop_url: protocol_url(&format!("crop/{crop_id}")),
                crop_width: crop_w,
                crop_height: crop_h,
                dpi_scale,
                loading: false,
                blocks: Vec::new(),
                source_text: String::new(),
                translated_text: String::new(),
                source: String::new(),
                error: ocr_res.error,
                error_message: ocr_res.error.user_message_zh().to_string(),
            };
            publish_inplace_if_latest(&app, &state, req_id, payload, None, from_inplace);
        } else {
            let payload = LookupPayload {
                request_id: req_id,
                query: String::new(),
                intent: LookupIntent::Empty,
                loading: false,
                word: None,
                translation: None,
                saved_in_vocab: false,
                error: ocr_res.error,
                error_message: ocr_res.error.user_message_zh().to_string(),
                source: String::new(),
                us_audio: settings.us_audio,
            };
            publish_popup_if_latest(&app, &state, req_id, payload, Some(anchor));
        }
        return;
    }

    let layout = ocr_res.value.unwrap_or_default();
    {
        let mut guard = state
            .current_crop
            .write()
            .unwrap_or_else(|p| p.into_inner());
        if let Some(crop) = guard.as_mut() {
            if crop.id == crop_id {
                crop.layout = Some(layout.clone());
            }
        }
    }

    let cleaned = clean_ocr_text(&layout.text);
    if cleaned.is_empty() {
        if from_inplace {
            let payload = InPlacePayload {
                request_id: req_id,
                crop_id: crop_id.clone(),
                crop_url: protocol_url(&format!("crop/{crop_id}")),
                crop_width: crop_w,
                crop_height: crop_h,
                dpi_scale,
                loading: false,
                blocks: Vec::new(),
                source_text: String::new(),
                translated_text: String::new(),
                source: String::new(),
                error: ErrorCode::OcrEmpty,
                error_message: ErrorCode::OcrEmpty.user_message_zh().to_string(),
            };
            publish_inplace_if_latest(&app, &state, req_id, payload, None, from_inplace);
        } else {
            let payload = LookupPayload {
                request_id: req_id,
                query: String::new(),
                intent: LookupIntent::Empty,
                loading: false,
                word: None,
                translation: None,
                saved_in_vocab: false,
                error: ErrorCode::OcrEmpty,
                error_message: ErrorCode::OcrEmpty.user_message_zh().to_string(),
                source: String::new(),
                us_audio: settings.us_audio,
            };
            publish_popup_if_latest(&app, &state, req_id, payload, Some(anchor));
        }
        return;
    }

    if should_lookup_word_popup(from_inplace, force_sentence, &cleaned) {
        let loading = LookupPayload {
            request_id: req_id,
            query: cleaned.clone(),
            intent: LookupIntent::Word,
            loading: true,
            word: None,
            translation: None,
            saved_in_vocab: state.store.is_saved(&cleaned),
            error: ErrorCode::None,
            error_message: String::new(),
            source: String::new(),
            us_audio: settings.us_audio,
        };
        publish_popup_if_latest(&app, &state, req_id, loading, Some(anchor));

        let res = state
            .coordinator
            .lookup_word(&cleaned, cancel.clone(), use_cache)
            .await;
        if cancel.is_cancelled() || !state.is_latest_capture(req_id) {
            return;
        }
        if res.error == ErrorCode::NotFound {
            let fallback = state
                .coordinator
                .translate_sentence(&cleaned, cancel.clone(), use_cache)
                .await;
            if cancel.is_cancelled() || !state.is_latest_capture(req_id) {
                return;
            }
            let done = LookupPayload {
                request_id: req_id,
                query: cleaned,
                intent: LookupIntent::Sentence,
                loading: false,
                word: None,
                translation: fallback.value,
                saved_in_vocab: false,
                error: fallback.error,
                error_message: fallback.error.user_message_zh().to_string(),
                source: fallback.source,
                us_audio: settings.us_audio,
            };
            publish_popup_if_latest(&app, &state, req_id, done, None);
            return;
        }
        let word = res.value;
        let saved_in_vocab = {
            let saved_key = word
                .as_ref()
                .map(|w| w.word.as_str())
                .unwrap_or(cleaned.as_str());
            state.store.is_saved(saved_key)
        };
        let done = LookupPayload {
            request_id: req_id,
            query: cleaned,
            intent: LookupIntent::Word,
            loading: false,
            saved_in_vocab,
            word,
            translation: None,
            error: res.error,
            error_message: res.error.user_message_zh().to_string(),
            source: res.source,
            us_audio: settings.us_audio,
        };
        publish_popup_if_latest(&app, &state, req_id, done, None);
        return;
    }

    // Multi-word / paragraph capture -> in-place overlay
    let blocks = group_paragraphs(&layout.lines, &bgra, crop_w, crop_h);
    let crop_url = protocol_url(&format!("crop/{crop_id}"));
    let loading = InPlacePayload {
        request_id: req_id,
        crop_id: crop_id.clone(),
        crop_url: crop_url.clone(),
        crop_width: crop_w,
        crop_height: crop_h,
        dpi_scale,
        loading: true,
        blocks: blocks
            .iter()
            .map(|b| InPlaceBlockView {
                src: b.text.clone(),
                translation: String::new(),
                bounds: b.bounds,
                line_height: b.line_height,
                background_rgba: b.background_rgba,
                foreground_rgba: b.foreground_rgba,
            })
            .collect(),
        source_text: cleaned.clone(),
        translated_text: String::new(),
        error: ErrorCode::None,
        error_message: String::new(),
        source: String::new(),
    };
    publish_inplace_if_latest(
        &app,
        &state,
        req_id,
        loading,
        Some((origin_x, origin_y, crop_w, crop_h, dpi_scale)),
        from_inplace,
    );

    if blocks.is_empty() {
        let res = state
            .coordinator
            .translate_sentence(&cleaned, cancel.clone(), use_cache)
            .await;
        if cancel.is_cancelled() || !state.is_latest_capture(req_id) {
            return;
        }
        let translated = res.value.unwrap_or_default();
        let done = InPlacePayload {
            request_id: req_id,
            crop_id,
            crop_url,
            crop_width: crop_w,
            crop_height: crop_h,
            dpi_scale,
            loading: false,
            blocks: Vec::new(),
            source_text: cleaned,
            translated_text: translated,
            error: res.error,
            error_message: res.error.user_message_zh().to_string(),
            source: res.source,
        };
        publish_inplace_if_latest(&app, &state, req_id, done, None, from_inplace);
        return;
    }

    let sources: Vec<String> = blocks.iter().map(|b| b.text.clone()).collect();
    let res = state
        .coordinator
        .translate_blocks(&sources, cancel.clone(), use_cache)
        .await;
    if cancel.is_cancelled() || !state.is_latest_capture(req_id) {
        return;
    }
    let translations = res.value.unwrap_or_default();
    let block_views: Vec<InPlaceBlockView> = blocks
        .into_iter()
        .enumerate()
        .map(|(i, b)| InPlaceBlockView {
            src: b.text,
            translation: translations.get(i).cloned().unwrap_or_default(),
            bounds: b.bounds,
            line_height: b.line_height,
            background_rgba: b.background_rgba,
            foreground_rgba: b.foreground_rgba,
        })
        .collect();
    let translated_text = block_views
        .iter()
        .map(|b| b.translation.as_str())
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join("\n\n");
    let done = InPlacePayload {
        request_id: req_id,
        crop_id,
        crop_url,
        crop_width: crop_w,
        crop_height: crop_h,
        dpi_scale,
        loading: false,
        blocks: block_views,
        source_text: cleaned,
        translated_text,
        error: res.error,
        error_message: res.error.user_message_zh().to_string(),
        source: res.source,
    };
    publish_inplace_if_latest(&app, &state, req_id, done, None, from_inplace);
}

#[tauri::command]
pub fn popup_get_payload(state: State<'_, Arc<AppState>>) -> Option<LookupPayload> {
    state
        .popup_payload
        .read()
        .unwrap_or_else(|p| p.into_inner())
        .clone()
}

#[tauri::command]
pub async fn lookup_text(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    text: String,
    force_sentence: bool,
    target_window: String,
    use_cache: Option<bool>,
    expected_request_id: Option<u64>,
) -> Result<LookupPayload, String> {
    let settings = state.current_settings();
    let cleaned = clean_ocr_text(&text);
    let intent = classify(&cleaned, force_sentence);
    let use_capture_channel = target_window == "popup";
    let (req_id, cancel) = if use_capture_channel {
        if let Some(expected) = expected_request_id {
            match state.begin_capture_if_current(expected) {
                Some(pair) => pair,
                None => return Err("查词请求已过期，已忽略".to_string()),
            }
        } else {
            state.begin_capture_cancelable()
        }
    } else {
        state.begin_quick_cancelable()
    };
    let use_cache = use_cache.unwrap_or(true);

    if intent == LookupIntent::Empty {
        return Ok(LookupPayload {
            request_id: req_id,
            query: cleaned,
            intent,
            loading: false,
            word: None,
            translation: None,
            saved_in_vocab: false,
            error: ErrorCode::None,
            error_message: String::new(),
            source: String::new(),
            us_audio: settings.us_audio,
        });
    }

    let payload = if intent == LookupIntent::Word {
        let res = state
            .coordinator
            .lookup_word(&cleaned, cancel.clone(), use_cache)
            .await;
        if res.error == ErrorCode::NotFound && !cancel.is_cancelled() {
            let fallback = state
                .coordinator
                .translate_sentence(&cleaned, cancel.clone(), use_cache)
                .await;
            LookupPayload {
                request_id: req_id,
                query: cleaned,
                intent: LookupIntent::Sentence,
                loading: false,
                word: None,
                translation: fallback.value,
                saved_in_vocab: false,
                error: fallback.error,
                error_message: fallback.error.user_message_zh().to_string(),
                source: fallback.source,
                us_audio: settings.us_audio,
            }
        } else {
            let word = res.value;
            let saved_in_vocab = {
                let saved_key = word
                    .as_ref()
                    .map(|w| w.word.as_str())
                    .unwrap_or(cleaned.as_str());
                state.store.is_saved(saved_key)
            };
            LookupPayload {
                request_id: req_id,
                query: cleaned,
                intent,
                loading: false,
                saved_in_vocab,
                word,
                translation: None,
                error: res.error,
                error_message: res.error.user_message_zh().to_string(),
                source: res.source,
                us_audio: settings.us_audio,
            }
        }
    } else {
        let res = state
            .coordinator
            .translate_sentence(&cleaned, cancel.clone(), use_cache)
            .await;
        LookupPayload {
            request_id: req_id,
            query: cleaned,
            intent,
            loading: false,
            word: None,
            translation: res.value,
            saved_in_vocab: false,
            error: res.error,
            error_message: res.error.user_message_zh().to_string(),
            source: res.source,
            us_audio: settings.us_audio,
        }
    };

    if target_window == "popup" {
        let is_current = !cancel.is_cancelled() && state.is_latest_capture(req_id);
        if is_current {
            publish_popup_if_latest(&app, state.inner(), req_id, payload.clone(), None);
        }
    }
    Ok(payload)
}

#[tauri::command]
pub fn lookup_cancel(state: State<'_, Arc<AppState>>, scope: Option<String>) {
    let scope = match scope.as_deref() {
        Some("capture") => RequestScope::Capture,
        Some("all") => RequestScope::All,
        _ => RequestScope::Quick,
    };
    state.cancel_scope(scope);
}

#[tauri::command]
pub fn window_hide(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    label: String,
    request_id: Option<u64>,
) -> Result<(), String> {
    if label == "inplace" {
        if let Some(request_id) = request_id {
            state.cancel_capture_if_generation(request_id);
        }
    }
    if let Some(win) = app.get_webview_window(&label) {
        hide_window(&win)?;
    }
    Ok(())
}

#[tauri::command]
pub fn window_resize_popup(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    width: f64,
    height: f64,
) -> Result<(), String> {
    let Some(win) = app.get_webview_window("popup") else {
        return Ok(());
    };
    let w = width.clamp(320.0, 440.0);
    let h = height.clamp(100.0, 520.0);
    let _ = win.set_size(LogicalSize::new(w, h));
    let (ax, ay) = state.get_popup_anchor();
    let monitor = monitor_at_point(ax, ay);
    let phys_w = (w * monitor.dpi_scale.max(1.0)).round() as i32;
    let phys_h = (h * monitor.dpi_scale.max(1.0)).round() as i32;
    let (x, y) = clamp_to_work_area(ax, ay, phys_w, phys_h, &monitor);
    let _ = win.set_position(PhysicalPosition::new(x, y));
    Ok(())
}

#[tauri::command]
pub fn window_resize_quick(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    height: f64,
) -> Result<(), String> {
    let Some(win) = app.get_webview_window("quick") else {
        return Ok(());
    };
    let h = height.clamp(58.0, 480.0);
    win.set_size(LogicalSize::new(560.0, h))
        .map_err(|e| format!("设置快捷查词窗口大小失败: {e}"))?;
    let scale = win.scale_factor().unwrap_or(1.0);
    let phys_w = (560.0 * scale).round() as i32;
    let phys_h = (h * scale).round() as i32;
    if let Ok(pos) = win.outer_position() {
        let monitor = monitor_at_point(pos.x, pos.y);
        let (x, y) = clamp_to_work_area(pos.x, pos.y, phys_w, phys_h, &monitor);
        if x != pos.x || y != pos.y {
            state.mark_quick_auto_reposition();
            let _ = win.set_position(PhysicalPosition::new(x, y));
        }
    }
    Ok(())
}

#[tauri::command]
pub fn quick_save_position(
    state: State<'_, Arc<AppState>>,
    x: i32,
    y: i32,
) -> Result<(), String> {
    if state.settings_read_only.load(Ordering::SeqCst) {
        return Err(settings_read_only_error());
    }
    if state.is_quick_auto_repositioning() {
        return Ok(());
    }
    let _write_guard = state
        .settings_write_lock
        .lock()
        .unwrap_or_else(|p| p.into_inner());
    let mut updated = state.current_settings();
    updated.quick_launcher_x = Some(x);
    updated.quick_launcher_y = Some(y);
    state.settings_file.save(&updated)?;
    *state.settings.write().unwrap_or_else(|p| p.into_inner()) = updated;
    Ok(())
}

#[tauri::command]
pub fn inplace_get_payload(state: State<'_, Arc<AppState>>) -> Option<InPlacePayload> {
    state
        .inplace_payload
        .read()
        .unwrap_or_else(|p| p.into_inner())
        .clone()
}

#[tauri::command]
pub async fn inplace_retry(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    expected_request_id: u64,
    crop_id: String,
) -> Result<(), String> {
    let crop = state
        .current_crop
        .read()
        .unwrap_or_else(|p| p.into_inner())
        .clone();
    let Some(crop) = crop else {
        return Err("没有可重试的截图翻译".to_string());
    };
    if crop.id != crop_id {
        return Err("截图已失效，请重新框选".to_string());
    }
    let Some((req_id, cancel)) = state.begin_capture_if_current(expected_request_id) else {
        return Err("翻译请求已过期，请重试".to_string());
    };
    let app_clone = app.clone();
    let state_arc = state.inner().clone();
    let anchor = (crop.origin_x, crop.origin_y + crop.height as i32 + 8);
    let force_sentence = crop.force_sentence;
    tauri::async_runtime::spawn(async move {
        run_ocr_and_translate(
            app_clone,
            state_arc,
            req_id,
            cancel,
            crop.id,
            crop.bgra,
            crop.width,
            crop.height,
            crop.origin_x,
            crop.origin_y,
            anchor,
            crop.dpi_scale,
            false,
            force_sentence,
            true,
        )
        .await;
    });
    Ok(())
}

#[tauri::command]
pub async fn audio_get_url(
    state: State<'_, Arc<AppState>>,
    word: String,
    us: Option<bool>,
) -> Result<AudioUrlResult, String> {
    let us = us.unwrap_or_else(|| state.current_settings().us_audio);
    let res = state
        .audio
        .fetch(&word, us, CancellationToken::new())
        .await;
    if !res.error.is_ok() {
        return Ok(AudioUrlResult {
            url: None,
            error: res.error,
            error_message: res.error.user_message_zh().to_string(),
        });
    }
    let Some(path) = res.value else {
        return Ok(AudioUrlResult {
            url: None,
            error: ErrorCode::AudioUnavailable,
            error_message: ErrorCode::AudioUnavailable.user_message_zh().to_string(),
        });
    };
    let key = path
        .file_name()
        .map(|s| s.to_string_lossy().to_string())
        .unwrap_or_else(|| format!("{}.mp3", Uuid::new_v4()));
    state
        .audio_files
        .write()
        .unwrap_or_else(|p| p.into_inner())
        .insert(key.clone(), path);
    Ok(AudioUrlResult {
        url: Some(protocol_url(&format!("audio/{key}"))),
        error: ErrorCode::None,
        error_message: String::new(),
    })
}

#[tauri::command]
pub fn vocab_save(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    word: String,
    phone: String,
    definitions: Vec<String>,
    context: String,
) -> Result<bool, String> {
    ensure_vocab_writable(&state)?;
    let key = normalize_word_key(&word);
    if key.is_empty() {
        return Err("单词不能为空".to_string());
    }
    let mut item = VocabItem::new(word.trim(), Utc::now());
    item.phone = phone;
    item.definitions = definitions;
    item.context = context;
    state.store.upsert_and_save(&item)?;
    if let Some(win) = app.get_webview_window("review") {
        let _ = win.emit("review:refresh", ());
    }
    Ok(true)
}

#[tauri::command]
pub fn vocab_delete(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    word: String,
) -> Result<bool, String> {
    ensure_vocab_writable(&state)?;
    let removed = state.store.delete_and_save(&word)?;
    if removed {
        if let Some(win) = app.get_webview_window("review") {
            let _ = win.emit("review:refresh", ());
        }
    }
    Ok(removed)
}

#[tauri::command]
pub fn vocab_is_saved(state: State<'_, Arc<AppState>>, word: String) -> bool {
    state.store.is_saved(&word)
}

#[tauri::command]
pub fn vocab_list(state: State<'_, Arc<AppState>>, query: Option<String>) -> Vec<VocabItem> {
    let mut items = state.store.all();
    if let Some(q) = query {
        let needle = q.trim().to_ascii_lowercase();
        if !needle.is_empty() {
            items.retain(|item| {
                item.word.to_ascii_lowercase().contains(&needle)
                    || item
                        .definitions
                        .iter()
                        .any(|d| d.to_ascii_lowercase().contains(&needle))
                    || item.context.to_ascii_lowercase().contains(&needle)
            });
        }
    }
    items.sort_by(|a, b| b.added_at.cmp(&a.added_at));
    items
}

fn build_review_session(state: &AppState) -> ReviewSessionPayload {
    let now = Utc::now();
    let settings = state.current_settings();
    let (new_used, review_used) = state.store.get_daily_used(now);
    let due_items = state.store.due(now, DUE_SESSION_LIMIT);
    let read_only = state.vocab_read_only.load(Ordering::SeqCst);
    let load_error = if read_only {
        state
            .vocab_load_error
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .clone()
    } else {
        String::new()
    };
    ReviewSessionPayload {
        total_due: state.store.count_due(now),
        due_items,
        total_vocab: state.store.count(),
        usage: DailyUsage {
            day: Local::now().format("%Y-%m-%d").to_string(),
            new_used,
            review_used,
        },
        daily_new_limit: settings.daily_new_limit,
        daily_review_limit: settings.daily_review_limit,
        review_auto_audio: settings.review_auto_audio,
        us_audio: settings.us_audio,
        read_only,
        load_error,
    }
}

#[tauri::command]
pub fn review_get_session(state: State<'_, Arc<AppState>>) -> ReviewSessionPayload {
    build_review_session(&state)
}

#[tauri::command]
pub fn review_preview_grades(
    state: State<'_, Arc<AppState>>,
    word: String,
) -> Result<GradePreviewResult, String> {
    let item = state
        .store
        .get(&word)
        .ok_or_else(|| format!("词库中未找到单词: {word}"))?;
    review_schedule::preview_grades(&item, Utc::now())
}

#[tauri::command]
pub fn review_grade(
    state: State<'_, Arc<AppState>>,
    word: String,
    q: i32,
    count_quota: bool,
    expected_added_at: Option<String>,
    session_day: Option<String>,
) -> Result<GradeReceipt, String> {
    ensure_vocab_writable(&state)?;
    state.store.grade_and_save_checked(
        &word,
        q,
        Utc::now(),
        count_quota,
        expected_added_at.as_deref(),
        session_day.as_deref(),
    )
}

#[tauri::command]
pub fn review_undo(
    state: State<'_, Arc<AppState>>,
    snapshot: GradeSnapshot,
) -> Result<ReviewSessionPayload, String> {
    ensure_vocab_writable(&state)?;
    state.store.restore_snapshot(&snapshot)?;
    Ok(build_review_session(&state))
}

#[tauri::command]
pub fn settings_get(state: State<'_, Arc<AppState>>) -> AppSettings {
    state.current_settings()
}

fn rollback_hotkeys(
    app: &AppHandle,
    state: &AppState,
    previous: &RegisteredShortcuts,
) -> Vec<String> {
    let errors = restore_registered_shortcuts(app, state, previous);
    for err in &errors {
        eprintln!("[ScreenDict] 恢复旧快捷键失败: {err}");
    }
    errors
}

fn append_rollback_errors(base: String, rollback_errors: Vec<String>) -> String {
    if rollback_errors.is_empty() {
        base
    } else {
        format!("{base}；且恢复旧快捷键失败: {}", rollback_errors.join("; "))
    }
}

#[tauri::command]
pub fn settings_save(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    settings: AppSettings,
) -> Result<AppSettings, String> {
    if state.settings_read_only.load(Ordering::SeqCst) {
        return Err(settings_read_only_error());
    }
    // Validate hotkeys before persisting so users cannot lock themselves out.
    crate::platform::hotkey::to_tauri_shortcut(settings.hotkey_modifiers, settings.hotkey_vk)
        .map_err(|e| format!("截屏翻译快捷键无效: {e}"))?;
    crate::platform::hotkey::to_tauri_shortcut(
        settings.quick_hotkey_modifiers,
        settings.quick_hotkey_vk,
    )
    .map_err(|e| format!("快捷查词快捷键无效: {e}"))?;
    if settings.hotkey_modifiers == settings.quick_hotkey_modifiers
        && settings.hotkey_vk == settings.quick_hotkey_vk
    {
        return Err("截屏翻译和快捷查词不能使用相同的快捷键".to_string());
    }

    let _write_guard = state
        .settings_write_lock
        .lock()
        .unwrap_or_else(|p| p.into_inner());
    let prev = state.current_settings();
    let mut normalized = settings;
    normalized.translation_provider = crate::core::storage::normalize_provider(&normalized.translation_provider);
    // Backend-owned fields always come from the latest in-memory state.
    normalized.outfox_search_user_id = prev.outfox_search_user_id.clone();
    normalized.quick_launcher_x = prev.quick_launcher_x;
    normalized.quick_launcher_y = prev.quick_launcher_y;
    if normalized.hotkey_modifiers & MOD_SHIFT == 0
        && force_inplace_modifiers(&normalized).is_none()
    {
        eprintln!("[ScreenDict] 强制原位翻译快捷键与快捷查词冲突，已跳过派生");
    }

    let startup_changed = prev.run_at_startup != normalized.run_at_startup;
    let startup_attempted = startup_changed || normalized.run_at_startup;
    let exe = if startup_attempted {
        Some(std::env::current_exe().map_err(|e| format!("获取程序路径失败: {e}"))?)
    } else {
        None
    };

    let shortcuts_incomplete = !state
        .registered_shortcuts
        .lock()
        .unwrap_or_else(|p| p.into_inner())
        .has_capture_and_quick();
    let user_changed_hotkeys = prev.hotkey_modifiers != normalized.hotkey_modifiers
        || prev.hotkey_vk != normalized.hotkey_vk
        || prev.quick_hotkey_modifiers != normalized.quick_hotkey_modifiers
        || prev.quick_hotkey_vk != normalized.quick_hotkey_vk;
    let retry_missing_hotkeys = !user_changed_hotkeys && shortcuts_incomplete;
    let previous_shortcuts = if user_changed_hotkeys || retry_missing_hotkeys {
        let previous = state
            .registered_shortcuts
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .clone();
        match apply_hotkeys_for_settings(&app, &state, &normalized) {
            Ok(()) => Some(previous),
            Err(err) if user_changed_hotkeys => return Err(err),
            Err(err) => {
                eprintln!("[ScreenDict] 重试注册原有快捷键失败，继续保存其它设置: {err}");
                None
            }
        }
    } else {
        None
    };

    if startup_attempted {
        let exe = exe
            .as_ref()
            .expect("current_exe resolved before startup registry update");
        if let Err(err) = set_run_at_startup(
            APP_NAME,
            exe,
            state.custom_data_dir.as_deref(),
            normalized.run_at_startup,
        ) {
            let rollback_errors = previous_shortcuts
                .as_ref()
                .map(|previous| rollback_hotkeys(&app, &state, previous))
                .unwrap_or_default();
            return Err(append_rollback_errors(err, rollback_errors));
        }
    }

    if let Err(err) = state.settings_file.save(&normalized) {
        let rollback_errors = previous_shortcuts
            .as_ref()
            .map(|previous| rollback_hotkeys(&app, &state, previous))
            .unwrap_or_default();
        if startup_changed {
            if let Some(exe) = &exe {
                let _ = set_run_at_startup(
                    APP_NAME,
                    exe,
                    state.custom_data_dir.as_deref(),
                    prev.run_at_startup,
                );
            }
        }
        return Err(append_rollback_errors(err, rollback_errors));
    }

    *state.settings.write().unwrap_or_else(|p| p.into_inner()) = normalized.clone();
    let limits_changed = prev.daily_new_limit != normalized.daily_new_limit
        || prev.daily_review_limit != normalized.daily_review_limit;
    state
        .store
        .update_limits(normalized.daily_new_limit, normalized.daily_review_limit);
    state.rebuild_sentence_provider(&normalized);
    if limits_changed {
        if let Some(win) = app.get_webview_window("review") {
            let _ = win.emit("review:refresh", ());
        }
    }
    let audio_prefs_changed = prev.review_auto_audio != normalized.review_auto_audio
        || prev.us_audio != normalized.us_audio;
    if audio_prefs_changed {
        if let Some(win) = app.get_webview_window("review") {
            let _ = win.emit(
                "review:prefs-updated",
                serde_json::json!({
                    "reviewAutoAudio": normalized.review_auto_audio,
                    "usAudio": normalized.us_audio,
                }),
            );
        }
    }

    Ok(normalized)
}

#[tauri::command]
pub fn settings_get_info(state: State<'_, Arc<AppState>>) -> AppInfo {
    AppInfo {
        version: env!("CARGO_PKG_VERSION").to_string(),
        ocr_language: state.ocr.current_language().to_string(),
        ocr_languages: state.ocr.available_languages(),
        data_dir: state.data_dir.to_string_lossy().to_string(),
    }
}

#[tauri::command]
pub async fn settings_test_openai(
    state: State<'_, Arc<AppState>>,
    base_url: String,
    api_key: String,
    model: String,
    timeout_ms: i32,
) -> Result<OpenAiTestResult, String> {
    Ok(test_connection(
        state.http.clone(),
        &base_url,
        &api_key,
        &model,
        timeout_ms as i64,
    )
    .await)
}

#[tauri::command]
pub async fn update_check(state: State<'_, Arc<AppState>>) -> Result<UpdateCheckResult, String> {
    check_for_update(&state.http, env!("CARGO_PKG_VERSION"), CancellationToken::new())
        .await
        .map_err(|code| code.user_message_zh().to_string())
}

#[tauri::command]
pub async fn update_install(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<(), String> {
    if state.update_in_progress.swap(true, Ordering::SeqCst) {
        return Err("正在更新中，请稍候".to_string());
    }
    match install_update(&app, state.inner()).await {
        Ok(()) => Ok(()),
        Err(error) => {
            state.update_in_progress.store(false, Ordering::SeqCst);
            Err(error)
        }
    }
}

async fn install_update(app: &AppHandle, state: &Arc<AppState>) -> Result<(), String> {
    let http = state.http.clone();
    let custom_data_dir = state.custom_data_dir.clone();
    let bytes = download_update(&http, env!("CARGO_PKG_VERSION"), CancellationToken::new()).await?;

    let current_exe = std::env::current_exe().map_err(|e| format!("获取程序路径失败: {e}"))?;
    let target_exe = std::path::absolute(&current_exe).unwrap_or(current_exe);
    let staged = stage_update_exe(&target_exe, &bytes)?;
    launch_staged_update(
        &staged,
        &target_exe,
        std::process::id(),
        custom_data_dir.as_deref(),
    )?;

    let app_handle = app.clone();
    let scheduled = std::thread::Builder::new()
        .name("screendict-update-exit".to_string())
        .spawn(move || {
            std::thread::sleep(std::time::Duration::from_millis(300));
            app_handle.exit(0);
        })
        .is_ok();
    if !scheduled {
        app.exit(0);
    }
    Ok(())
}

#[tauri::command]
pub fn open_external_url(app: AppHandle, url: String) -> Result<(), String> {
    let trimmed = url.trim();
    if !trimmed.starts_with("https://") && !trimmed.starts_with("http://") {
        return Err("仅允许打开 http(s) 链接".to_string());
    }
    app.opener()
        .open_url(trimmed, None::<&str>)
        .map_err(|e| format!("打开链接失败: {e}"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn inplace_retry_never_takes_popup_word_branch() {
        assert!(!should_lookup_word_popup(true, false, "apple"));
        assert!(!should_lookup_word_popup(true, false, "hello world"));
        assert!(should_lookup_word_popup(false, false, "apple"));
        assert!(!should_lookup_word_popup(false, true, "apple"));
    }

    #[test]
    fn stale_selection_cancel_after_commit_keeps_capture_generation() {
        let dir = tempfile::tempdir().unwrap();
        let state = AppState::init(Some(dir.path().to_path_buf()));
        let (gen, token) = state.begin_capture_cancelable();
        *state.current_crop.write().unwrap() = Some(CropState {
            id: "crop-1".to_string(),
            bgra: Vec::new(),
            png: Vec::new(),
            width: 10,
            height: 10,
            origin_x: 0,
            origin_y: 0,
            dpi_scale: 1.0,
            layout: None,
            force_sentence: true,
        });
        // selection_submit took current_frame and commit_selection_crop_main
        // cleared selection_payload; a delayed cancel must not cancel inplace work.
        assert!(!cancel_uncommitted_selection(&state, Some("frame-a")));
        assert!(!cancel_uncommitted_selection(&state, None));
        assert!(state.is_latest_capture(gen));
        assert!(!token.is_cancelled());

        // An uncommitted selection_payload for the same frame still cancels.
        *state.selection_payload.write().unwrap() = Some(SelectionPayload {
            frame_id: "frame-a".to_string(),
            frame_url: String::new(),
            width: 10,
            height: 10,
            origin_x: 0,
            origin_y: 0,
            dpi_scale: 1.0,
        });
        assert!(cancel_uncommitted_selection(&state, Some("frame-a")));
        assert!(!state.is_latest_capture(gen));
        assert!(token.is_cancelled());
        assert!(state.selection_payload.read().unwrap().is_none());
    }
}
