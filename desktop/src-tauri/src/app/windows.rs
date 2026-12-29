use std::sync::atomic::Ordering;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use tauri::{
    AppHandle, Emitter, Manager, PhysicalPosition, PhysicalSize, WebviewUrl, WebviewWindow,
    WebviewWindowBuilder, WindowEvent,
};

use tokio_util::sync::CancellationToken;

use crate::app::state::{protocol_url, AppState, CapturedFrameState, CropState};
use crate::core::contracts::{CapturedFrame, InPlacePayload, LookupPayload, SelectionPayload};
use crate::platform::capture::{cursor_position, monitor_at_point, MonitorInfo};
use crate::platform::window::{
    activate_window, apply_no_activate, clamp_to_work_area, hide_no_activate, show_no_activate,
};

static QUICK_OPENED_AT: Mutex<Option<Instant>> = Mutex::new(None);

fn run_on_main_thread_sync<R: Send + 'static>(
    app: &AppHandle,
    f: impl FnOnce() -> Result<R, String> + Send + 'static,
) -> Result<R, String> {
    let (tx, rx) = std::sync::mpsc::sync_channel(1);
    app.run_on_main_thread(move || {
        let _ = tx.send(f());
    })
    .map_err(|e| format!("主线程调度失败: {e}"))?;
    match rx.recv() {
        Ok(Ok(value)) => Ok(value),
        Ok(Err(err)) => Err(err),
        Err(e) => Err(format!("主线程任务失败: {e}")),
    }
}

fn hides_without_tao(label: &str) -> bool {
    matches!(label, "popup" | "inplace")
}

/// `popup` and `inplace` are shown via raw Win32 `ShowWindow`, so they must be hidden the same
/// way; tao's `hide()` is a no-op for them because its cached visibility is still false.
pub fn hide_window(win: &WebviewWindow) -> Result<(), String> {
    if hides_without_tao(win.label()) {
        hide_no_activate(win)
    } else {
        win.hide().map_err(|e| e.to_string())
    }
}

fn hide_on_close(win: &WebviewWindow) {
    let w = win.clone();
    win.on_window_event(move |event| {
        if let WindowEvent::CloseRequested { api, .. } = event {
            api.prevent_close();
            let _ = hide_window(&w);
        }
    });
}

pub fn ensure_selection_window(app: &AppHandle) -> Result<WebviewWindow, String> {
    if let Some(win) = app.get_webview_window("selection") {
        return Ok(win);
    }
    let win = WebviewWindowBuilder::new(
        app,
        "selection",
        WebviewUrl::App("index.html?view=selection".into()),
    )
    .title("ScreenDict 框选")
    .decorations(false)
    .always_on_top(true)
    .skip_taskbar(true)
    .resizable(false)
    .shadow(false)
    .visible(false)
    .build()
    .map_err(|e| format!("创建框选窗口失败: {e}"))?;
    hide_on_close(&win);
    Ok(win)
}

fn ensure_popup_window_main(app: &AppHandle) -> Result<WebviewWindow, String> {
    if let Some(win) = app.get_webview_window("popup") {
        return Ok(win);
    }
    let win = WebviewWindowBuilder::new(
        app,
        "popup",
        WebviewUrl::App("index.html?view=popup".into()),
    )
    .title("ScreenDict")
    .decorations(false)
    .always_on_top(true)
    .skip_taskbar(true)
    .resizable(false)
    .shadow(true)
    .visible(false)
    .focused(false)
    .inner_size(380.0, 180.0)
    .build()
    .map_err(|e| format!("创建查词浮窗失败: {e}"))?;
    if let Err(err) = apply_no_activate(&win) {
        eprintln!("[ScreenDict] failed to apply no-activate to popup window: {err}");
    }
    hide_on_close(&win);
    Ok(win)
}

pub fn ensure_popup_window(app: &AppHandle) -> Result<WebviewWindow, String> {
    if let Some(win) = app.get_webview_window("popup") {
        return Ok(win);
    }
    let handle = app.clone();
    run_on_main_thread_sync(app, move || ensure_popup_window_main(&handle))
}

fn ensure_inplace_window_main(app: &AppHandle) -> Result<WebviewWindow, String> {
    if let Some(win) = app.get_webview_window("inplace") {
        return Ok(win);
    }
    let win = WebviewWindowBuilder::new(
        app,
        "inplace",
        WebviewUrl::App("index.html?view=inplace".into()),
    )
    .title("ScreenDict 原位翻译")
    .decorations(false)
    .always_on_top(true)
    .skip_taskbar(true)
    .resizable(true)
    .shadow(true)
    .visible(false)
    .focused(false)
    .inner_size(480.0, 300.0)
    .min_inner_size(500.0, 160.0)
    .build()
    .map_err(|e| format!("创建原位翻译窗口失败: {e}"))?;
    hide_on_close(&win);
    Ok(win)
}

pub fn ensure_inplace_window(app: &AppHandle) -> Result<WebviewWindow, String> {
    if let Some(win) = app.get_webview_window("inplace") {
        return Ok(win);
    }
    let handle = app.clone();
    run_on_main_thread_sync(app, move || ensure_inplace_window_main(&handle))
}

pub fn ensure_quick_window(app: &AppHandle) -> Result<WebviewWindow, String> {
    if let Some(win) = app.get_webview_window("quick") {
        return Ok(win);
    }
    let win = WebviewWindowBuilder::new(
        app,
        "quick",
        WebviewUrl::App("index.html?view=quick".into()),
    )
    .title("ScreenDict 快捷查词")
    .decorations(false)
    .always_on_top(true)
    .skip_taskbar(true)
    .resizable(false)
    .shadow(true)
    .visible(false)
    .inner_size(560.0, 60.0)
    .build()
    .map_err(|e| format!("创建快捷查词窗口失败: {e}"))?;
    hide_on_close(&win);
    let win_for_blur = win.clone();
    win.on_window_event(move |event| {
        if let WindowEvent::Focused(false) = event {
            let within_grace = QUICK_OPENED_AT
                .lock()
                .unwrap_or_else(|p| p.into_inner())
                .is_some_and(|at| at.elapsed() < Duration::from_millis(350));
            if within_grace {
                return;
            }
            let _ = win_for_blur.hide();
            let _ = win_for_blur.emit("quick:hidden", ());
        }
    });
    Ok(win)
}

pub fn ensure_review_window(app: &AppHandle) -> Result<WebviewWindow, String> {
    if let Some(win) = app.get_webview_window("review") {
        return Ok(win);
    }
    let win = WebviewWindowBuilder::new(
        app,
        "review",
        WebviewUrl::App("index.html?view=review".into()),
    )
    .title("ScreenDict 复习与词库")
    .inner_size(700.0, 580.0)
    .min_inner_size(520.0, 440.0)
    .center()
    .visible(false)
    .build()
    .map_err(|e| format!("创建复习窗口失败: {e}"))?;
    hide_on_close(&win);
    Ok(win)
}

fn ensure_settings_window(
    app: &AppHandle,
    tab: &str,
    auto_check_update: bool,
) -> Result<WebviewWindow, String> {
    if let Some(win) = app.get_webview_window("settings") {
        return Ok(win);
    }
    let url = format!(
        "index.html?view=settings&tab={tab}&autoCheckUpdate={}",
        if auto_check_update { "1" } else { "0" }
    );
    let win = WebviewWindowBuilder::new(app, "settings", WebviewUrl::App(url.into()))
    .title("ScreenDict 设置")
    .inner_size(640.0, 580.0)
    .min_inner_size(520.0, 460.0)
    .center()
    .visible(false)
    .build()
    .map_err(|e| format!("创建设置窗口失败: {e}"))?;
    hide_on_close(&win);
    Ok(win)
}

pub fn start_capture_flow(
    app: &AppHandle,
    state: &AppState,
    force_sentence: bool,
) -> Result<(), String> {
    let (capture_gen, _) = state.begin_capture_cancelable();
    // Hide any existing overlays so they do not appear inside the captured frame.
    for label in ["selection", "popup", "inplace", "quick"] {
        if let Some(w) = app.get_webview_window(label) {
            let _ = hide_window(&w);
            if label == "quick" {
                let _ = w.emit("quick:hidden", ());
            }
        }
    }
    let frame: CapturedFrame = crate::platform::capture::capture_cursor_monitor()?;
    let payload = SelectionPayload {
        frame_id: frame.id.clone(),
        frame_url: protocol_url(&format!("frame/{}", frame.id)),
        width: frame.width,
        height: frame.height,
        origin_x: frame.origin_x,
        origin_y: frame.origin_y,
        dpi_scale: frame.dpi_scale,
    };
    *state
        .current_frame
        .write()
        .unwrap_or_else(|p| p.into_inner()) = Some(CapturedFrameState {
        frame,
        generation: capture_gen,
        force_sentence,
    });
    *state
        .selection_payload
        .write()
        .unwrap_or_else(|p| p.into_inner()) = Some(payload.clone());

    let win = ensure_selection_window(app)?;
    let _ = win.set_position(PhysicalPosition::new(payload.origin_x, payload.origin_y));
    let _ = win.set_size(PhysicalSize::new(payload.width, payload.height));
    let _ = win.emit("selection:updated", &payload);
    let _ = win.show();
    activate_window(&win);
    Ok(())
}

/// Runs on the main thread so selection hide + crop commit serialize strictly with
/// `start_capture_flow` and `selection_cancel`: a stale crop can never hide a newer selection.
pub fn commit_selection_crop_main(
    app: &AppHandle,
    state: &Arc<AppState>,
    frame_gen: u64,
    crop_state: CropState,
) -> Result<Option<CancellationToken>, String> {
    let app_handle = app.clone();
    let state_arc = state.clone();
    run_on_main_thread_sync(app, move || {
        let Some(cancel) = state_arc.take_capture_token_if_current(frame_gen) else {
            return Ok(None);
        };
        if cancel.is_cancelled() {
            return Ok(None);
        }
        if let Some(win) = app_handle.get_webview_window("selection") {
            let _ = win.hide();
        }
        *state_arc
            .selection_payload
            .write()
            .unwrap_or_else(|p| p.into_inner()) = None;
        *state_arc
            .current_crop
            .write()
            .unwrap_or_else(|p| p.into_inner()) = Some(crop_state);
        Ok(Some(cancel))
    })
}

fn inplace_window_geometry(
    origin_x: i32,
    origin_y: i32,
    crop_width: u32,
    crop_height: u32,
    dpi_scale: f64,
    monitor: &MonitorInfo,
) -> (i32, i32, i32, i32) {
    let scale = dpi_scale.max(1.0);
    let toolbar_px = (60.0 * scale).round() as i32;
    let pad_x = (16.0 * scale).round() as i32;
    let min_w = (500.0 * scale).round() as i32;
    let min_h = (160.0 * scale).round() as i32;
    let max_w = (monitor.work_width - 32).max(min_w);
    let max_h = (monitor.work_height - 32).max(min_h);
    let w = (crop_width as i32 + pad_x * 2).clamp(min_w, max_w);
    let h = (crop_height as i32 + toolbar_px + pad_x).clamp(min_h, max_h);
    let (x, y) = clamp_to_work_area(
        origin_x - pad_x,
        origin_y - toolbar_px,
        w,
        h,
        monitor,
    );
    (x, y, w, h)
}

fn show_popup_window_main(
    app: &AppHandle,
    state: &AppState,
    anchor_x: i32,
    anchor_y: i32,
) -> Result<(), String> {
    state.set_popup_anchor(anchor_x, anchor_y);
    let win = ensure_popup_window_main(app)?;
    let monitor = monitor_at_point(anchor_x, anchor_y);
    let size = win.outer_size().unwrap_or(PhysicalSize::new(380, 180));
    let (x, y) = clamp_to_work_area(
        anchor_x,
        anchor_y,
        size.width as i32,
        size.height as i32,
        &monitor,
    );
    win.set_position(PhysicalPosition::new(x, y))
        .map_err(|e| format!("设置查词浮窗位置失败: {e}"))?;
    show_no_activate(&win)?;
    Ok(())
}

fn show_inplace_window_main(
    app: &AppHandle,
    origin_x: i32,
    origin_y: i32,
    crop_width: u32,
    crop_height: u32,
    dpi_scale: f64,
) -> Result<(), String> {
    let win = ensure_inplace_window_main(app)?;
    let monitor = monitor_at_point(origin_x, origin_y);
    let (x, y, w, h) = inplace_window_geometry(
        origin_x,
        origin_y,
        crop_width,
        crop_height,
        dpi_scale,
        &monitor,
    );
    win.set_size(PhysicalSize::new(w as u32, h as u32))
        .map_err(|e| format!("设置原位翻译窗口大小失败: {e}"))?;
    win.set_position(PhysicalPosition::new(x, y))
        .map_err(|e| format!("设置原位翻译窗口位置失败: {e}"))?;
    show_no_activate(&win)?;
    Ok(())
}

pub fn publish_popup_if_latest(
    app: &AppHandle,
    state: &Arc<AppState>,
    req_id: u64,
    payload: LookupPayload,
    show_anchor: Option<(i32, i32)>,
) {
    let app_handle = app.clone();
    let state_arc = state.clone();
    let result = app.run_on_main_thread(move || {
        if !state_arc.is_latest_capture(req_id) {
            return;
        }
        *state_arc
            .popup_payload
            .write()
            .unwrap_or_else(|p| p.into_inner()) = Some(payload.clone());
        if let Some(win) = app_handle.get_webview_window("popup") {
            let _ = win.emit("popup:updated", &payload);
        }
        if let Some((anchor_x, anchor_y)) = show_anchor {
            if let Err(err) = show_popup_window_main(&app_handle, &state_arc, anchor_x, anchor_y) {
                eprintln!("[ScreenDict] show popup failed: {err}");
            }
        }
    });
    if let Err(err) = result {
        eprintln!("[ScreenDict] publish popup failed: {err}");
    }
}

pub fn publish_inplace_if_latest(
    app: &AppHandle,
    state: &Arc<AppState>,
    req_id: u64,
    payload: InPlacePayload,
    show_rect: Option<(i32, i32, u32, u32, f64)>,
    from_inplace: bool,
) {
    let app_handle = app.clone();
    let state_arc = state.clone();
    let result = app.run_on_main_thread(move || {
        if !state_arc.is_latest_capture(req_id) {
            return;
        }
        *state_arc
            .inplace_payload
            .write()
            .unwrap_or_else(|p| p.into_inner()) = Some(payload.clone());
        if let Some(win) = app_handle.get_webview_window("inplace") {
            let _ = win.emit("inplace:updated", &payload);
        }
        if let Some((origin_x, origin_y, crop_w, crop_h, dpi_scale)) = show_rect {
            let still_visible = app_handle
                .get_webview_window("inplace")
                .is_some_and(|win| matches!(win.is_visible(), Ok(true)));
            if !from_inplace || still_visible {
                if let Err(err) = show_inplace_window_main(
                    &app_handle,
                    origin_x,
                    origin_y,
                    crop_w,
                    crop_h,
                    dpi_scale,
                ) {
                    eprintln!("[ScreenDict] show inplace failed: {err}");
                }
            }
        }
    });
    if let Err(err) = result {
        eprintln!("[ScreenDict] publish inplace failed: {err}");
    }
}

pub fn open_quick_window(app: &AppHandle, state: &AppState) {
    let Ok(win) = ensure_quick_window(app) else {
        return;
    };
    let settings = state.current_settings();
    let size = win.outer_size().unwrap_or(PhysicalSize::new(560, 440));
    let (x, y) = match (settings.quick_launcher_x, settings.quick_launcher_y) {
        (Some(sx), Some(sy)) => {
            let mon = monitor_at_point(sx, sy);
            clamp_to_work_area(sx, sy, size.width as i32, size.height as i32, &mon)
        }
        _ => {
            let (cx, cy) = cursor_position();
            let mon = monitor_at_point(cx, cy);
            let centered_x = mon.work_x + (mon.work_width - size.width as i32) / 2;
            let top_y = mon.work_y + (mon.work_height / 6);
            clamp_to_work_area(centered_x, top_y, size.width as i32, size.height as i32, &mon)
        }
    };
    let _ = win.set_position(PhysicalPosition::new(x, y));
    let seq = state.quick_open_seq.fetch_add(1, Ordering::SeqCst) + 1;
    *QUICK_OPENED_AT.lock().unwrap_or_else(|p| p.into_inner()) = Some(Instant::now());
    let _ = win.show();
    activate_window(&win);
    let _ = win.emit(
        "quick:opened",
        serde_json::json!({ "usAudio": settings.us_audio }),
    );
    let app_for_task = app.clone();
    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(Duration::from_millis(380)).await;
        if app_for_task
            .state::<Arc<AppState>>()
            .quick_open_seq
            .load(Ordering::SeqCst)
            != seq
        {
            return;
        }
        let app_for_main = app_for_task.clone();
        let _ = app_for_task.run_on_main_thread(move || {
            let state = app_for_main.state::<Arc<AppState>>();
            if state.quick_open_seq.load(Ordering::SeqCst) != seq {
                return;
            }
            let Some(win) = app_for_main.get_webview_window("quick") else {
                return;
            };
            if matches!(win.is_visible(), Ok(true)) && matches!(win.is_focused(), Ok(false)) {
                let _ = win.hide();
                let _ = win.emit("quick:hidden", ());
            }
        });
    });
}

pub fn open_review_window(app: &AppHandle) {
    let Ok(win) = ensure_review_window(app) else {
        return;
    };
    let _ = win.show();
    let _ = win.unminimize();
    activate_window(&win);
    let _ = win.emit("review:refresh", ());
}

pub fn open_settings_window_with_options(
    app: &AppHandle,
    tab: &str,
    auto_check_update: bool,
) {
    let existed = app.get_webview_window("settings").is_some();
    let Ok(win) = ensure_settings_window(app, tab, auto_check_update) else {
        return;
    };
    let _ = win.show();
    let _ = win.unminimize();
    activate_window(&win);
    if existed {
        let _ = win.emit(
            "settings:tab",
            serde_json::json!({ "tab": tab, "autoCheckUpdate": auto_check_update }),
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn monitor() -> MonitorInfo {
        MonitorInfo {
            origin_x: 0,
            origin_y: 0,
            width: 1920,
            height: 1080,
            work_x: 0,
            work_y: 0,
            work_width: 1920,
            work_height: 1040,
            dpi_scale: 1.0,
        }
    }

    #[test]
    fn inplace_geometry_uses_css_padding_and_toolbar_height() {
        let m = monitor();
        let (x, y, w, h) = inplace_window_geometry(200, 200, 300, 120, 1.0, &m);
        assert_eq!((x, y), (184, 140));
        assert_eq!((w, h), (500, 196));
    }

    #[test]
    fn inplace_geometry_scales_with_dpi() {
        let m = monitor();
        let (x, y, w, h) = inplace_window_geometry(500, 500, 300, 120, 2.0, &m);
        assert_eq!((x, y), (468, 380));
        assert_eq!((w, h), (1000, 320));
    }

    #[test]
    fn raw_shown_windows_bypass_tao_hide() {
        assert!(hides_without_tao("popup"));
        assert!(hides_without_tao("inplace"));
        assert!(!hides_without_tao("selection"));
        assert!(!hides_without_tao("quick"));
        assert!(!hides_without_tao("review"));
        assert!(!hides_without_tao("settings"));
    }
}
