pub mod commands;
pub mod state;
pub mod windows;

use std::sync::Arc;

use tauri::http::{header, Response, StatusCode};
use tauri::menu::{Menu, MenuItem, PredefinedMenuItem};
use tauri::tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent};
use tauri::{AppHandle, Manager, RunEvent};
use tauri_plugin_global_shortcut::{GlobalShortcutExt, ShortcutState};

use crate::app::state::{parse_data_dir_arg, AppState};
use crate::app::windows::{
    open_quick_window, open_review_window, open_settings_window, start_capture_flow,
};
use crate::core::contracts::AppSettings;
use crate::platform::hotkey::to_tauri_shortcut;

pub fn register_hotkeys(
    app: &AppHandle,
    state: &AppState,
    settings: &AppSettings,
) -> Result<(), String> {
    let capture_key = to_tauri_shortcut(settings.hotkey_modifiers, settings.hotkey_vk)?;
    let quick_key = to_tauri_shortcut(settings.quick_hotkey_modifiers, settings.quick_hotkey_vk)?;

    let gs = app.global_shortcut();
    let _ = gs.unregister_all();

    let app_cap = app.clone();
    gs.on_shortcut(capture_key.as_str(), move |_app, _shortcut, event| {
        if event.state == ShortcutState::Pressed {
            let st = app_cap.state::<Arc<AppState>>();
            if let Err(err) = start_capture_flow(&app_cap, &st) {
                eprintln!("[ScreenDict] capture hotkey failed: {err}");
            }
        }
    })
    .map_err(|e| format!("注册截屏翻译快捷键 ({capture_key}) 失败: {e}"))?;

    let app_quick = app.clone();
    gs.on_shortcut(quick_key.as_str(), move |_app, _shortcut, event| {
        if event.state == ShortcutState::Pressed {
            let st = app_quick.state::<Arc<AppState>>();
            open_quick_window(&app_quick, &st);
        }
    })
    .map_err(|e| format!("注册快捷查词快捷键 ({quick_key}) 失败: {e}"))?;

    *state
        .registered_shortcuts
        .lock()
        .unwrap_or_else(|p| p.into_inner()) = (Some(capture_key), Some(quick_key));
    Ok(())
}

fn setup_tray(app: &AppHandle) -> Result<(), Box<dyn std::error::Error>> {
    let capture = MenuItem::with_id(app, "capture", "截屏翻译", true, None::<&str>)?;
    let quick = MenuItem::with_id(app, "quick", "快捷查词", true, None::<&str>)?;
    let review = MenuItem::with_id(app, "review", "复习与词库", true, None::<&str>)?;
    let sep1 = PredefinedMenuItem::separator(app)?;
    let settings = MenuItem::with_id(app, "settings", "设置", true, None::<&str>)?;
    let update = MenuItem::with_id(app, "update", "检查更新", true, None::<&str>)?;
    let sep2 = PredefinedMenuItem::separator(app)?;
    let quit = MenuItem::with_id(app, "quit", "退出", true, None::<&str>)?;

    let menu = Menu::with_items(
        app,
        &[
            &capture, &quick, &review, &sep1, &settings, &update, &sep2, &quit,
        ],
    )?;

    let mut builder = TrayIconBuilder::with_id("main-tray")
        .menu(&menu)
        .tooltip("ScreenDict")
        .show_menu_on_left_click(false)
        .on_menu_event(|app, event| match event.id.as_ref() {
            "capture" => {
                let st = app.state::<Arc<AppState>>();
                if let Err(err) = start_capture_flow(app, &st) {
                    eprintln!("[ScreenDict] tray capture failed: {err}");
                }
            }
            "quick" => {
                let st = app.state::<Arc<AppState>>();
                open_quick_window(app, &st);
            }
            "review" => open_review_window(app),
            "settings" => open_settings_window(app, "general"),
            "update" => open_settings_window(app, "general"),
            "quit" => app.exit(0),
            _ => {}
        })
        .on_tray_icon_event(|tray, event| {
            if let TrayIconEvent::Click {
                button: MouseButton::Left,
                button_state: MouseButtonState::Up,
                ..
            } = event
            {
                let app = tray.app_handle();
                let st = app.state::<Arc<AppState>>();
                open_quick_window(app, &st);
            }
        });

    if let Some(icon) = app.default_window_icon() {
        builder = builder.icon(icon.clone());
    }
    builder.build(app)?;
    Ok(())
}

fn handle_protocol(state: &AppState, path: &str) -> Response<Vec<u8>> {
    let trimmed = path.trim_start_matches('/');
    if let Some(id) = trimmed.strip_prefix("frame/") {
        let guard = state
            .current_frame
            .read()
            .unwrap_or_else(|p| p.into_inner());
        if let Some(frame) = guard.as_ref() {
            if frame.id == id {
                return ok_bytes("image/png", frame.png.clone());
            }
        }
    } else if let Some(id) = trimmed.strip_prefix("crop/") {
        let guard = state
            .current_crop
            .read()
            .unwrap_or_else(|p| p.into_inner());
        if let Some(crop) = guard.as_ref() {
            if crop.id == id {
                return ok_bytes("image/png", crop.png.clone());
            }
        }
    } else if let Some(key) = trimmed.strip_prefix("audio/") {
        let file_path = state
            .audio_files
            .read()
            .unwrap_or_else(|p| p.into_inner())
            .get(key)
            .cloned();
        if let Some(p) = file_path {
            if let Ok(bytes) = std::fs::read(p) {
                return ok_bytes("audio/mpeg", bytes);
            }
        }
    }

    Response::builder()
        .status(StatusCode::NOT_FOUND)
        .header(header::ACCESS_CONTROL_ALLOW_ORIGIN, "*")
        .body(Vec::new())
        .unwrap_or_else(|_| Response::new(Vec::new()))
}

fn ok_bytes(mime: &str, bytes: Vec<u8>) -> Response<Vec<u8>> {
    Response::builder()
        .status(StatusCode::OK)
        .header(header::CONTENT_TYPE, mime)
        .header(header::CACHE_CONTROL, "no-store")
        .header(header::ACCESS_CONTROL_ALLOW_ORIGIN, "*")
        .body(bytes)
        .unwrap_or_else(|_| Response::new(Vec::new()))
}

pub fn run() {
    let custom_data_dir = parse_data_dir_arg();
    let state = Arc::new(AppState::init(custom_data_dir));
    let protocol_state = state.clone();

    let app = tauri::Builder::default()
        .plugin(tauri_plugin_opener::init())
        .plugin(tauri_plugin_global_shortcut::Builder::new().build())
        .plugin(tauri_plugin_single_instance::init(|app, _args, _cwd| {
            let st = app.state::<Arc<AppState>>();
            open_quick_window(app, &st);
        }))
        .manage(state.clone())
        .register_uri_scheme_protocol("screendict", move |_ctx, request| {
            handle_protocol(&protocol_state, request.uri().path())
        })
        .invoke_handler(tauri::generate_handler![
            commands::selection_get_payload,
            commands::selection_submit,
            commands::selection_cancel,
            commands::popup_get_payload,
            commands::lookup_text,
            commands::lookup_cancel,
            commands::window_hide,
            commands::window_resize_popup,
            commands::quick_save_position,
            commands::inplace_get_payload,
            commands::inplace_retry,
            commands::audio_get_url,
            commands::vocab_save,
            commands::vocab_delete,
            commands::vocab_is_saved,
            commands::vocab_list,
            commands::review_get_session,
            commands::review_preview_grades,
            commands::review_grade,
            commands::review_undo,
            commands::settings_get,
            commands::settings_save,
            commands::settings_get_info,
            commands::settings_test_openai,
            commands::update_check,
            commands::open_external_url,
        ])
        .setup(move |app| {
            let handle = app.handle();
            setup_tray(handle)?;
            let st = handle.state::<Arc<AppState>>();
            let settings = st.current_settings();
            if let Err(err) = register_hotkeys(handle, &st, &settings) {
                eprintln!("[ScreenDict] initial hotkey registration warning: {err}");
            }
            Ok(())
        })
        .build(tauri::generate_context!())
        .expect("error while building ScreenDict");

    app.run(|_app_handle, event| {
        if let RunEvent::ExitRequested { api, code, .. } = event {
            // Keep tray app alive when all windows are hidden; allow explicit exit().
            if code.is_none() {
                api.prevent_exit();
            }
        }
    });
}
