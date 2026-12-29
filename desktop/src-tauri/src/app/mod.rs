pub mod commands;
pub mod state;
pub mod windows;

use std::sync::Arc;

use tauri::http::{header, Response, StatusCode};
use tauri::menu::{Menu, MenuItem, PredefinedMenuItem};
use tauri::tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent};
use tauri::{AppHandle, Manager, RunEvent};
use tauri_plugin_global_shortcut::{GlobalShortcutExt, ShortcutState};

use crate::app::state::{parse_data_dir_arg, AppState, RegisteredShortcuts};
use crate::app::windows::{
    open_quick_window, open_review_window, open_settings_window_with_options, start_capture_flow,
};
use crate::core::contracts::AppSettings;
use crate::platform::hotkey::{to_tauri_shortcut, MOD_SHIFT};
use crate::platform::window::acquire_legacy_instance_mutex;

#[derive(Clone, Copy)]
enum HotkeyAction {
    Capture,
    ForceInplace,
    Quick,
}

impl HotkeyAction {
    fn label(self) -> &'static str {
        match self {
            Self::Capture => "截屏翻译快捷键",
            Self::ForceInplace => "强制原位翻译快捷键",
            Self::Quick => "快捷查词快捷键",
        }
    }
}

/// Derives the Shift variant of the capture hotkey unless capture already uses Shift
/// or the derived chord would collide with the quick hotkey.
pub fn force_inplace_modifiers(settings: &AppSettings) -> Option<i32> {
    if settings.hotkey_modifiers & MOD_SHIFT != 0 {
        return None;
    }
    let force_modifiers = (settings.hotkey_modifiers | MOD_SHIFT) & !0x4000;
    let quick_modifiers = settings.quick_hotkey_modifiers & !0x4000;
    if force_modifiers == quick_modifiers && settings.hotkey_vk == settings.quick_hotkey_vk {
        return None;
    }
    Some(force_modifiers)
}

struct ShortcutPlan {
    capture: String,
    force_inplace: Option<String>,
    quick: String,
}

fn build_shortcut_plan(settings: &AppSettings) -> Result<ShortcutPlan, String> {
    let capture = to_tauri_shortcut(settings.hotkey_modifiers, settings.hotkey_vk)
        .map_err(|e| format!("截屏翻译快捷键无效: {e}"))?;
    let quick = to_tauri_shortcut(settings.quick_hotkey_modifiers, settings.quick_hotkey_vk)
        .map_err(|e| format!("快捷查词快捷键无效: {e}"))?;
    let force_inplace = match force_inplace_modifiers(settings) {
        Some(modifiers) => Some(
            to_tauri_shortcut(modifiers, settings.hotkey_vk)
                .map_err(|e| format!("强制原位翻译快捷键无效: {e}"))?,
        ),
        None => None,
    };
    Ok(ShortcutPlan {
        capture,
        force_inplace,
        quick,
    })
}

fn register_one_shortcut(
    app: &AppHandle,
    key: &str,
    action: HotkeyAction,
) -> Result<(), String> {
    let gs = app.global_shortcut();
    let app_handle = app.clone();
    gs.on_shortcut(key, move |_app, _shortcut, event| {
        if event.state != ShortcutState::Pressed {
            return;
        }
        let st = app_handle.state::<Arc<AppState>>();
        match action {
            HotkeyAction::Capture => {
                if let Err(err) = start_capture_flow(&app_handle, &st, false) {
                    eprintln!("[ScreenDict] capture hotkey failed: {err}");
                }
            }
            HotkeyAction::ForceInplace => {
                if let Err(err) = start_capture_flow(&app_handle, &st, true) {
                    eprintln!("[ScreenDict] force in-place hotkey failed: {err}");
                }
            }
            HotkeyAction::Quick => open_quick_window(&app_handle, &st),
        }
    })
    .map_err(|e| format!("注册{} ({key}) 失败: {e}", action.label()))
}

/// Startup registration keeps every hotkey independent: one occupied chord must not
/// prevent the others from being registered.
pub fn register_hotkeys(
    app: &AppHandle,
    state: &AppState,
    settings: &AppSettings,
) -> Result<(), String> {
    let gs = app.global_shortcut();
    let _ = gs.unregister_all();
    let mut registered = RegisteredShortcuts::default();
    let mut errors = Vec::new();

    match to_tauri_shortcut(settings.hotkey_modifiers, settings.hotkey_vk) {
        Ok(key) => match register_one_shortcut(app, &key, HotkeyAction::Capture) {
            Ok(()) => registered.capture = Some(key),
            Err(err) => {
                eprintln!("[ScreenDict] {err}");
                errors.push(err);
            }
        },
        Err(err) => {
            let msg = format!("截屏翻译快捷键无效: {err}");
            eprintln!("[ScreenDict] {msg}");
            errors.push(msg);
        }
    }

    if let Some(modifiers) = force_inplace_modifiers(settings) {
        match to_tauri_shortcut(modifiers, settings.hotkey_vk) {
            Ok(key) => match register_one_shortcut(app, &key, HotkeyAction::ForceInplace) {
                Ok(()) => registered.force_inplace = Some(key),
                Err(err) => {
                    eprintln!("[ScreenDict] {err}");
                    errors.push(err);
                }
            },
            Err(err) => {
                let msg = format!("强制原位翻译快捷键无效: {err}");
                eprintln!("[ScreenDict] {msg}");
                errors.push(msg);
            }
        }
    }

    match to_tauri_shortcut(settings.quick_hotkey_modifiers, settings.quick_hotkey_vk) {
        Ok(key) => match register_one_shortcut(app, &key, HotkeyAction::Quick) {
            Ok(()) => registered.quick = Some(key),
            Err(err) => {
                eprintln!("[ScreenDict] {err}");
                errors.push(err);
            }
        },
        Err(err) => {
            let msg = format!("快捷查词快捷键无效: {err}");
            eprintln!("[ScreenDict] {msg}");
            errors.push(msg);
        }
    }

    *state
        .registered_shortcuts
        .lock()
        .unwrap_or_else(|p| p.into_inner()) = registered;
    if errors.is_empty() {
        Ok(())
    } else {
        Err(errors.join("; "))
    }
}

fn try_register_plan(app: &AppHandle, plan: &ShortcutPlan) -> Result<RegisteredShortcuts, String> {
    let mut registered = RegisteredShortcuts::default();
    register_one_shortcut(app, &plan.capture, HotkeyAction::Capture)?;
    registered.capture = Some(plan.capture.clone());
    if let Some(force_key) = &plan.force_inplace {
        match register_one_shortcut(app, force_key, HotkeyAction::ForceInplace) {
            Ok(()) => registered.force_inplace = Some(force_key.clone()),
            Err(err) => {
                eprintln!("[ScreenDict] {err}（已跳过派生快捷键，继续注册其它快捷键）")
            }
        }
    }
    register_one_shortcut(app, &plan.quick, HotkeyAction::Quick)?;
    registered.quick = Some(plan.quick.clone());
    Ok(registered)
}

pub(crate) fn restore_registered_shortcuts(
    app: &AppHandle,
    state: &AppState,
    previous: &RegisteredShortcuts,
) -> Vec<String> {
    let gs = app.global_shortcut();
    let _ = gs.unregister_all();
    let mut restored = RegisteredShortcuts::default();
    let mut errors = Vec::new();
    let entries = [
        (previous.capture.as_deref(), HotkeyAction::Capture),
        (previous.force_inplace.as_deref(), HotkeyAction::ForceInplace),
        (previous.quick.as_deref(), HotkeyAction::Quick),
    ];
    for (key, action) in entries {
        let Some(key) = key else {
            continue;
        };
        match register_one_shortcut(app, key, action) {
            Ok(()) => match action {
                HotkeyAction::Capture => restored.capture = Some(key.to_string()),
                HotkeyAction::ForceInplace => restored.force_inplace = Some(key.to_string()),
                HotkeyAction::Quick => restored.quick = Some(key.to_string()),
            },
            Err(err) => errors.push(err),
        }
    }
    *state
        .registered_shortcuts
        .lock()
        .unwrap_or_else(|p| p.into_inner()) = restored;
    errors
}

/// Settings-save registration is strict and atomic: any failure restores the previous shortcuts.
pub fn apply_hotkeys_for_settings(
    app: &AppHandle,
    state: &AppState,
    settings: &AppSettings,
) -> Result<(), String> {
    let plan = build_shortcut_plan(settings)?;
    let previous = state
        .registered_shortcuts
        .lock()
        .unwrap_or_else(|p| p.into_inner())
        .clone();
    let gs = app.global_shortcut();
    let _ = gs.unregister_all();
    match try_register_plan(app, &plan) {
        Ok(registered) => {
            *state
                .registered_shortcuts
                .lock()
                .unwrap_or_else(|p| p.into_inner()) = registered;
            Ok(())
        }
        Err(err) => {
            let restore_errors = restore_registered_shortcuts(app, state, &previous);
            if restore_errors.is_empty() {
                Err(err)
            } else {
                Err(format!(
                    "{err}; 恢复旧快捷键失败: {}",
                    restore_errors.join("; ")
                ))
            }
        }
    }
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
                if let Err(err) = start_capture_flow(app, &st, false) {
                    eprintln!("[ScreenDict] tray capture failed: {err}");
                }
            }
            "quick" => {
                let st = app.state::<Arc<AppState>>();
                open_quick_window(app, &st);
            }
            "review" => open_review_window(app),
            "settings" => open_settings_window_with_options(app, "general", false),
            "update" => open_settings_window_with_options(app, "general", true),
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
        if let Some(active) = guard.as_ref() {
            if active.frame.id == id {
                return ok_bytes("image/png", active.frame.png.clone());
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
    let updated_from = crate::platform::self_update::parse_startup_args(
        std::env::args_os()
            .skip(1)
            .map(|arg| arg.to_string_lossy().into_owned()),
    )
    .updated_from;

    let app = tauri::Builder::default()
        .plugin(tauri_plugin_opener::init())
        .plugin(tauri_plugin_global_shortcut::Builder::new().build())
        .plugin(tauri_plugin_single_instance::init(|app, _args, _cwd| {
            if let Some(st) = app.try_state::<Arc<AppState>>() {
                open_quick_window(app, &st);
            }
        }))
        .register_uri_scheme_protocol("screendict", |ctx, request| {
            let state = ctx.app_handle().state::<Arc<AppState>>();
            handle_protocol(&state, request.uri().path())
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
            commands::window_resize_quick,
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
            commands::update_install,
            commands::open_external_url,
        ])
        .setup(move |app| {
            let handle = app.handle();

            // Keep the legacy C# mutex check after single-instance plugin setup so a
            // second Tauri process wakes the first instead of exiting as legacy.
            match acquire_legacy_instance_mutex() {
                Ok(Some(guard)) => {
                    app.manage(guard);
                }
                Ok(None) => {
                    eprintln!("[ScreenDict] legacy ScreenDict instance is already running; exiting");
                    handle.exit(0);
                    return Ok(());
                }
                Err(err) => {
                    eprintln!("[ScreenDict] failed to acquire single-instance mutex: {err}");
                    handle.exit(1);
                    return Ok(());
                }
            }

            let state = Arc::new(AppState::init(custom_data_dir));
            app.manage(state.clone());
            setup_tray(handle)?;
            if let Some(previous) = updated_from {
                if let Some(tray) = handle.tray_by_id("main-tray") {
                    let tooltip = format!(
                        "ScreenDict v{}（已从 v{} 更新）",
                        env!("CARGO_PKG_VERSION"),
                        previous.trim()
                    );
                    let _ = tray.set_tooltip(Some(tooltip));
                }
            }
            crate::platform::self_update::maybe_spawn_update_cleanup();
            let settings = state.current_settings();
            if let Err(err) = register_hotkeys(handle, &state, &settings) {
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
