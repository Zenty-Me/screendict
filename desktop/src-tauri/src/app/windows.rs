use tauri::{
    AppHandle, Emitter, Manager, PhysicalPosition, PhysicalSize, WebviewUrl, WebviewWindow,
    WebviewWindowBuilder, WindowEvent,
};

use crate::app::state::{protocol_url, AppState};
use crate::core::contracts::{CapturedFrame, SelectionPayload};
use crate::platform::capture::{cursor_position, monitor_at_point};
use crate::platform::window::{apply_no_activate, clamp_to_work_area, show_no_activate};

fn hide_on_close(win: &WebviewWindow) {
    let w = win.clone();
    win.on_window_event(move |event| {
        if let WindowEvent::CloseRequested { api, .. } = event {
            api.prevent_close();
            let _ = w.hide();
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

pub fn ensure_popup_window(app: &AppHandle) -> Result<WebviewWindow, String> {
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
    .inner_size(380.0, 180.0)
    .build()
    .map_err(|e| format!("创建查词浮窗失败: {e}"))?;
    let _ = apply_no_activate(&win);
    hide_on_close(&win);
    Ok(win)
}

pub fn ensure_inplace_window(app: &AppHandle) -> Result<WebviewWindow, String> {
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
    .inner_size(480.0, 300.0)
    .build()
    .map_err(|e| format!("创建原位翻译窗口失败: {e}"))?;
    hide_on_close(&win);
    Ok(win)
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
    .inner_size(560.0, 440.0)
    .build()
    .map_err(|e| format!("创建快捷查词窗口失败: {e}"))?;
    hide_on_close(&win);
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

pub fn ensure_settings_window(app: &AppHandle) -> Result<WebviewWindow, String> {
    if let Some(win) = app.get_webview_window("settings") {
        return Ok(win);
    }
    let win = WebviewWindowBuilder::new(
        app,
        "settings",
        WebviewUrl::App("index.html?view=settings".into()),
    )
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

pub fn start_capture_flow(app: &AppHandle, state: &AppState) -> Result<(), String> {
    // Hide any existing overlays so they do not appear inside the captured frame.
    for label in ["selection", "popup", "inplace"] {
        if let Some(w) = app.get_webview_window(label) {
            let _ = w.hide();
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
        .unwrap_or_else(|p| p.into_inner()) = Some(frame);
    *state
        .selection_payload
        .write()
        .unwrap_or_else(|p| p.into_inner()) = Some(payload.clone());

    let win = ensure_selection_window(app)?;
    let _ = win.set_position(PhysicalPosition::new(payload.origin_x, payload.origin_y));
    let _ = win.set_size(PhysicalSize::new(payload.width, payload.height));
    let _ = win.emit("selection:updated", &payload);
    let _ = win.show();
    let _ = win.set_focus();
    Ok(())
}

pub fn show_popup_at_anchor(app: &AppHandle, state: &AppState, anchor_x: i32, anchor_y: i32) {
    state.set_popup_anchor(anchor_x, anchor_y);
    let Ok(win) = ensure_popup_window(app) else {
        return;
    };
    let monitor = monitor_at_point(anchor_x, anchor_y);
    let size = win
        .outer_size()
        .unwrap_or(PhysicalSize::new(380, 180));
    let (x, y) = clamp_to_work_area(
        anchor_x,
        anchor_y,
        size.width as i32,
        size.height as i32,
        &monitor,
    );
    let _ = win.set_position(PhysicalPosition::new(x, y));
    let _ = show_no_activate(&win);
}

pub fn show_inplace_at_rect(
    app: &AppHandle,
    origin_x: i32,
    origin_y: i32,
    crop_width: u32,
    crop_height: u32,
    dpi_scale: f64,
) {
    let Ok(win) = ensure_inplace_window(app) else {
        return;
    };
    let toolbar_px = (46.0 * dpi_scale.max(1.0)).round() as i32;
    let min_w = (440.0 * dpi_scale.max(1.0)).round() as i32;
    let min_h = (160.0 * dpi_scale.max(1.0)).round() as i32;
    let monitor = monitor_at_point(origin_x, origin_y);
    let max_w = (monitor.work_width - 32).max(min_w);
    let max_h = (monitor.work_height - 32).max(min_h);
    let w = (crop_width as i32 + 4).clamp(min_w, max_w);
    let h = (crop_height as i32 + toolbar_px + 4).clamp(min_h, max_h);
    let (x, y) = clamp_to_work_area(origin_x, (origin_y - toolbar_px).max(monitor.work_y), w, h, &monitor);
    let _ = win.set_size(PhysicalSize::new(w as u32, h as u32));
    let _ = win.set_position(PhysicalPosition::new(x, y));
    let _ = show_no_activate(&win);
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
    let _ = win.show();
    let _ = win.set_focus();
    let _ = win.emit(
        "quick:opened",
        serde_json::json!({ "usAudio": settings.us_audio }),
    );
}

pub fn open_review_window(app: &AppHandle) {
    let Ok(win) = ensure_review_window(app) else {
        return;
    };
    let _ = win.show();
    let _ = win.unminimize();
    let _ = win.set_focus();
    let _ = win.emit("review:refresh", ());
}

pub fn open_settings_window(app: &AppHandle, tab: &str) {
    let Ok(win) = ensure_settings_window(app) else {
        return;
    };
    let _ = win.show();
    let _ = win.unminimize();
    let _ = win.set_focus();
    let _ = win.emit("settings:tab", serde_json::json!({ "tab": tab }));
}
