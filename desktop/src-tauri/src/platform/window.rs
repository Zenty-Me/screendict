use crate::platform::capture::MonitorInfo;
use tauri::WebviewWindow;

/// Computes the top-left position that keeps a `width` x `height` window fully inside
/// the monitor's work area, preferring the requested anchor when it already fits.
pub fn clamp_to_work_area(
    anchor_x: i32,
    anchor_y: i32,
    width: i32,
    height: i32,
    monitor: &MonitorInfo,
) -> (i32, i32) {
    let max_x = (monitor.work_x as i64 + monitor.work_width as i64 - width as i64)
        .max(monitor.work_x as i64) as i32;
    let max_y = (monitor.work_y as i64 + monitor.work_height as i64 - height as i64)
        .max(monitor.work_y as i64) as i32;
    (
        anchor_x.clamp(monitor.work_x, max_x),
        anchor_y.clamp(monitor.work_y, max_y),
    )
}

#[cfg(windows)]
pub struct LegacyInstanceGuard {
    handle: windows::Win32::Foundation::HANDLE,
}

#[cfg(windows)]
unsafe impl Send for LegacyInstanceGuard {}
#[cfg(windows)]
unsafe impl Sync for LegacyInstanceGuard {}

#[cfg(windows)]
impl Drop for LegacyInstanceGuard {
    fn drop(&mut self) {
        unsafe {
            let _ = windows::Win32::Foundation::CloseHandle(self.handle);
        }
    }
}

#[cfg(windows)]
#[link(name = "kernel32")]
extern "system" {
    fn CreateMutexW(
        lp_mutex_attributes: *const core::ffi::c_void,
        b_initial_owner: i32,
        lp_name: *const u16,
    ) -> windows::Win32::Foundation::HANDLE;
}

#[cfg(windows)]
fn acquire_named_mutex(name: &str) -> Result<Option<LegacyInstanceGuard>, String> {
    use windows::Win32::Foundation::{CloseHandle, GetLastError, ERROR_ALREADY_EXISTS};

    let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
    let handle = unsafe { CreateMutexW(std::ptr::null(), 0, wide.as_ptr()) };
    if handle.0.is_null() {
        let err = unsafe { GetLastError() };
        return Err(format!("CreateMutexW failed: {}", err.0));
    }
    let last_error = unsafe { GetLastError() };
    if last_error == ERROR_ALREADY_EXISTS {
        unsafe {
            let _ = CloseHandle(handle);
        }
        return Ok(None);
    }
    Ok(Some(LegacyInstanceGuard { handle }))
}

#[cfg(windows)]
pub fn acquire_legacy_instance_mutex() -> Result<Option<LegacyInstanceGuard>, String> {
    acquire_named_mutex("Local\\ScreenDict")
}

#[cfg(not(windows))]
pub struct LegacyInstanceGuard;

#[cfg(not(windows))]
pub fn acquire_legacy_instance_mutex() -> Result<Option<LegacyInstanceGuard>, String> {
    Ok(Some(LegacyInstanceGuard))
}

#[cfg(windows)]
pub fn activate_window(window: &WebviewWindow) {
    use windows::Win32::Foundation::HWND;
    use windows::Win32::System::Threading::{AttachThreadInput, GetCurrentThreadId};
    use windows::Win32::UI::Input::KeyboardAndMouse::SetFocus;
    use windows::Win32::UI::WindowsAndMessaging::{
        BringWindowToTop, GetForegroundWindow, GetWindowThreadProcessId, SetForegroundWindow,
    };

    if let Ok(raw) = window.hwnd() {
        let hwnd = HWND(raw.0);
        unsafe {
            let fg = GetForegroundWindow();
            let fg_thread = GetWindowThreadProcessId(fg, None);
            let cur_thread = GetCurrentThreadId();
            let attached = fg_thread != 0
                && fg_thread != cur_thread
                && AttachThreadInput(cur_thread, fg_thread, true).as_bool();
            let _ = BringWindowToTop(hwnd);
            let _ = SetForegroundWindow(hwnd);
            let _ = SetFocus(Some(hwnd));
            if attached {
                let _ = AttachThreadInput(cur_thread, fg_thread, false);
            }
        }
    }
    let _ = window.set_focus();
}

#[cfg(not(windows))]
pub fn activate_window(window: &WebviewWindow) {
    let _ = window.set_focus();
}

#[cfg(windows)]
pub fn apply_no_activate(window: &WebviewWindow) -> Result<(), String> {
    use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
    use windows::Win32::UI::Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass};
    use windows::Win32::UI::WindowsAndMessaging::{
        GetWindowLongW, SetWindowLongW, GWL_EXSTYLE, MA_NOACTIVATE, WM_MOUSEACTIVATE, WM_NCDESTROY,
        WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW,
    };

    const SUBCLASS_ID: usize = 0x5344; // "SD"

    unsafe extern "system" fn subclass_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
        _id: usize,
        _data: usize,
    ) -> LRESULT {
        if msg == WM_MOUSEACTIVATE {
            return LRESULT(MA_NOACTIVATE as isize);
        }
        if msg == WM_NCDESTROY {
            let _ = RemoveWindowSubclass(hwnd, Some(subclass_proc), SUBCLASS_ID);
        }
        DefSubclassProc(hwnd, msg, wparam, lparam)
    }

    let raw = window.hwnd().map_err(|e| format!("window has no HWND: {e}"))?;
    let hwnd = HWND(raw.0);

    unsafe {
        let ex_style = GetWindowLongW(hwnd, GWL_EXSTYLE);
        let new_style =
            ex_style | WS_EX_NOACTIVATE.0 as i32 | WS_EX_TOOLWINDOW.0 as i32;
        SetWindowLongW(hwnd, GWL_EXSTYLE, new_style);
        if !SetWindowSubclass(hwnd, Some(subclass_proc), SUBCLASS_ID, 0).as_bool() {
            return Err("SetWindowSubclass failed".to_string());
        }
    }
    Ok(())
}

#[cfg(not(windows))]
pub fn apply_no_activate(_window: &WebviewWindow) -> Result<(), String> {
    Ok(())
}

#[cfg(windows)]
pub fn show_no_activate(window: &WebviewWindow) -> Result<(), String> {
    use windows::Win32::Foundation::HWND;
    use windows::Win32::UI::WindowsAndMessaging::{
        SetWindowPos, ShowWindow, HWND_TOPMOST, SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOSIZE,
        SWP_SHOWWINDOW, SW_SHOWNOACTIVATE,
    };

    let raw = window.hwnd().map_err(|e| format!("window has no HWND: {e}"))?;
    let hwnd = HWND(raw.0);

    unsafe {
        let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        SetWindowPos(
            hwnd,
            Some(HWND_TOPMOST),
            0,
            0,
            0,
            0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW,
        )
        .map_err(|e| format!("SetWindowPos failed: {e}"))?;
    }
    Ok(())
}

#[cfg(not(windows))]
pub fn show_no_activate(window: &WebviewWindow) -> Result<(), String> {
    window.show().map_err(|e| e.to_string())
}

/// Counterpart to `show_no_activate`: windows shown through raw Win32 never update tao's
/// cached visibility flag, so `WebviewWindow::hide()` sees no change and does nothing.
#[cfg(windows)]
pub fn hide_no_activate(window: &WebviewWindow) -> Result<(), String> {
    use windows::Win32::Foundation::HWND;
    use windows::Win32::UI::WindowsAndMessaging::{ShowWindow, SW_HIDE};

    let raw = window.hwnd().map_err(|e| format!("window has no HWND: {e}"))?;
    unsafe {
        let _ = ShowWindow(HWND(raw.0), SW_HIDE);
    }
    Ok(())
}

#[cfg(not(windows))]
pub fn hide_no_activate(window: &WebviewWindow) -> Result<(), String> {
    window.hide().map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn monitor() -> MonitorInfo {
        MonitorInfo {
            origin_x: -1920,
            origin_y: 0,
            width: 1920,
            height: 1080,
            work_x: -1920,
            work_y: 0,
            work_width: 1920,
            work_height: 1040,
            dpi_scale: 1.0,
        }
    }

    #[test]
    fn clamp_keeps_window_inside_work_area() {
        let m = monitor();
        assert_eq!(clamp_to_work_area(-1500, 100, 400, 300, &m), (-1500, 100));
        // Off the right/bottom edge clamps to work area minus window size.
        assert_eq!(clamp_to_work_area(500, 2000, 400, 300, &m), (-400, 740));
        // Off the left/top edge clamps to the work area origin.
        assert_eq!(clamp_to_work_area(-5000, -50, 400, 300, &m), (-1920, 0));
    }

    #[test]
    fn clamp_pins_oversized_window_to_work_origin() {
        let m = monitor();
        assert_eq!(clamp_to_work_area(-1000, 300, 2500, 2000, &m), (-1920, 0));
    }

    #[cfg(windows)]
    #[test]
    fn legacy_mutex_is_exclusive_until_guard_drops() {
        let name = format!("Local\\ScreenDictTest-{}", std::process::id());
        let first = acquire_named_mutex(&name).expect("first acquire");
        assert!(first.is_some());
        let second = acquire_named_mutex(&name).expect("second acquire");
        assert!(second.is_none());
        drop(first);
        let third = acquire_named_mutex(&name).expect("third acquire");
        assert!(third.is_some());
    }
}
