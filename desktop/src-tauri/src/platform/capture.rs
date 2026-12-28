use crate::core::contracts::{CapturedFrame, Rect};
#[cfg(windows)]
use uuid::Uuid;

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct MonitorInfo {
    pub origin_x: i32,
    pub origin_y: i32,
    pub width: i32,
    pub height: i32,
    pub work_x: i32,
    pub work_y: i32,
    pub work_width: i32,
    pub work_height: i32,
    pub dpi_scale: f64,
}

impl MonitorInfo {
    #[cfg(not(windows))]
    fn fallback() -> Self {
        Self {
            origin_x: 0,
            origin_y: 0,
            width: 1920,
            height: 1080,
            work_x: 0,
            work_y: 0,
            work_width: 1920,
            work_height: 1080,
            dpi_scale: 1.0,
        }
    }
}

#[cfg(windows)]
pub fn cursor_position() -> (i32, i32) {
    use windows::Win32::Foundation::POINT;
    use windows::Win32::UI::WindowsAndMessaging::GetCursorPos;

    let mut point = POINT::default();
    if unsafe { GetCursorPos(&mut point) }.is_ok() {
        (point.x, point.y)
    } else {
        (0, 0)
    }
}

#[cfg(not(windows))]
pub fn cursor_position() -> (i32, i32) {
    (0, 0)
}

#[cfg(windows)]
pub fn monitor_at_point(x: i32, y: i32) -> MonitorInfo {
    use windows::Win32::Foundation::{POINT, RECT};
    use windows::Win32::Graphics::Gdi::{
        GetMonitorInfoW, MonitorFromPoint, MONITORINFO, MONITOR_DEFAULTTONEAREST,
    };
    use windows::Win32::UI::HiDpi::{GetDpiForMonitor, MDT_EFFECTIVE_DPI};

    unsafe {
        let monitor = MonitorFromPoint(POINT { x, y }, MONITOR_DEFAULTTONEAREST);
        if monitor.0.is_null() {
            return primary_fallback();
        }

        let mut info: MONITORINFO = core::mem::zeroed();
        info.cbSize = core::mem::size_of::<MONITORINFO>() as u32;
        if !GetMonitorInfoW(monitor, &mut info).as_bool() {
            return primary_fallback();
        }

        let mut dpi_x = 0u32;
        let mut dpi_y = 0u32;
        let dpi_scale = if GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &mut dpi_x, &mut dpi_y)
            .is_ok()
            && (48..=960).contains(&dpi_x)
        {
            dpi_x as f64 / 96.0
        } else {
            1.0
        };

        let RECT {
            left,
            top,
            right,
            bottom,
        } = info.rcMonitor;
        let work = info.rcWork;
        MonitorInfo {
            origin_x: left,
            origin_y: top,
            width: right - left,
            height: bottom - top,
            work_x: work.left,
            work_y: work.top,
            work_width: work.right - work.left,
            work_height: work.bottom - work.top,
            dpi_scale,
        }
    }
}

#[cfg(windows)]
fn primary_fallback() -> MonitorInfo {
    use windows::Win32::UI::WindowsAndMessaging::{
        GetSystemMetrics, SM_CXSCREEN, SM_CYSCREEN,
    };

    unsafe {
        let width = GetSystemMetrics(SM_CXSCREEN);
        let height = GetSystemMetrics(SM_CYSCREEN);
        MonitorInfo {
            origin_x: 0,
            origin_y: 0,
            width,
            height,
            work_x: 0,
            work_y: 0,
            work_width: width,
            work_height: height,
            dpi_scale: 1.0,
        }
    }
}

#[cfg(not(windows))]
pub fn monitor_at_point(_x: i32, _y: i32) -> MonitorInfo {
    MonitorInfo::fallback()
}

#[cfg(windows)]
pub fn capture_cursor_monitor() -> Result<CapturedFrame, String> {
    use core::ffi::c_void;
    use windows::Win32::Foundation::HANDLE;
    use windows::Win32::Graphics::Gdi::{
        BitBlt, CreateCompatibleDC, CreateDIBSection, DeleteDC, DeleteObject, GetDC,
        ReleaseDC, SelectObject, BITMAPINFO, BITMAPINFOHEADER, BI_RGB, DIB_RGB_COLORS,
        HBITMAP, HDC, HGDIOBJ, SRCCOPY,
    };

    struct ReleaseDcGuard(HDC);
    impl Drop for ReleaseDcGuard {
        fn drop(&mut self) {
            unsafe {
                ReleaseDC(None, self.0);
            }
        }
    }
    struct MemDcGuard(HDC);
    impl Drop for MemDcGuard {
        fn drop(&mut self) {
            unsafe {
                let _ = DeleteDC(self.0);
            }
        }
    }
    struct BitmapGuard(HBITMAP);
    impl Drop for BitmapGuard {
        fn drop(&mut self) {
            unsafe {
                let _ = DeleteObject(HGDIOBJ(self.0 .0));
            }
        }
    }
    struct SelectGuard {
        dc: HDC,
        old: HGDIOBJ,
    }
    impl Drop for SelectGuard {
        fn drop(&mut self) {
            unsafe {
                SelectObject(self.dc, self.old);
            }
        }
    }

    let (cursor_x, cursor_y) = cursor_position();
    let monitor = monitor_at_point(cursor_x, cursor_y);
    if monitor.width <= 0 || monitor.height <= 0 {
        return Err("monitor has invalid bounds".to_string());
    }
    let width = monitor.width;
    let height = monitor.height;
    let byte_len = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(4))
        .ok_or_else(|| "monitor dimensions are too large".to_string())?;

    let bgra = unsafe {
        let screen_dc = GetDC(None);
        if screen_dc.0.is_null() {
            return Err("GetDC failed".to_string());
        }
        let _screen_guard = ReleaseDcGuard(screen_dc);

        let mem_dc = CreateCompatibleDC(Some(screen_dc));
        if mem_dc.0.is_null() {
            return Err("CreateCompatibleDC failed".to_string());
        }
        let _mem_guard = MemDcGuard(mem_dc);

        let mut bmi: BITMAPINFO = core::mem::zeroed();
        bmi.bmiHeader = BITMAPINFOHEADER {
            biSize: core::mem::size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: width,
            biHeight: -height, // negative height: top-down DIB
            biPlanes: 1,
            biBitCount: 32,
            biCompression: BI_RGB.0,
            ..Default::default()
        };

        let mut bits: *mut c_void = core::ptr::null_mut();
        let hbitmap = CreateDIBSection(
            Some(screen_dc),
            &bmi,
            DIB_RGB_COLORS,
            &mut bits,
            None::<HANDLE>,
            0,
        )
        .map_err(|e| format!("CreateDIBSection failed: {e}"))?;
        if bits.is_null() {
            let _ = DeleteObject(HGDIOBJ(hbitmap.0));
            return Err("CreateDIBSection returned no pixels".to_string());
        }
        let _bitmap_guard = BitmapGuard(hbitmap);

        let old = SelectObject(mem_dc, HGDIOBJ(hbitmap.0));
        if old.0.is_null() {
            return Err("SelectObject failed".to_string());
        }
        let _select_guard = SelectGuard { dc: mem_dc, old };

        BitBlt(
            mem_dc,
            0,
            0,
            width,
            height,
            Some(screen_dc),
            monitor.origin_x,
            monitor.origin_y,
            SRCCOPY,
        )
        .map_err(|e| format!("BitBlt failed: {e}"))?;

        core::slice::from_raw_parts(bits as *const u8, byte_len).to_vec()
    };

    let png = encode_bgra_to_png(&bgra, width as u32, height as u32)?;
    Ok(CapturedFrame {
        id: Uuid::new_v4().to_string(),
        width: width as u32,
        height: height as u32,
        origin_x: monitor.origin_x,
        origin_y: monitor.origin_y,
        dpi_scale: monitor.dpi_scale,
        bgra,
        png,
    })
}

#[cfg(not(windows))]
pub fn capture_cursor_monitor() -> Result<CapturedFrame, String> {
    Err("screen capture is only supported on Windows".to_string())
}

/// Clamps `rect` inside the frame, extracts the overlapping BGRA rows and encodes a PNG.
/// Returns `(bgra, width, height, png)`.
pub fn crop_frame(
    frame: &CapturedFrame,
    rect: Rect,
) -> Result<(Vec<u8>, u32, u32, Vec<u8>), String> {
    let frame_width = frame.width as i32;
    let frame_height = frame.height as i32;
    if frame_width <= 0 || frame_height <= 0 {
        return Err("frame has zero dimensions".to_string());
    }
    let frame_len = (frame.width as usize)
        .checked_mul(frame.height as usize)
        .and_then(|n| n.checked_mul(4))
        .ok_or_else(|| "frame dimensions are too large".to_string())?;
    if frame.bgra.len() < frame_len {
        return Err("frame pixel buffer is smaller than its dimensions".to_string());
    }

    let left = rect.x.clamp(0, frame_width);
    let top = rect.y.clamp(0, frame_height);
    let right = (rect.x as i64 + rect.width as i64).clamp(0, frame_width as i64) as i32;
    let bottom = (rect.y as i64 + rect.height as i64).clamp(0, frame_height as i64) as i32;
    if right <= left || bottom <= top {
        return Err("crop rectangle does not intersect the frame".to_string());
    }

    let crop_width = (right - left) as u32;
    let crop_height = (bottom - top) as u32;
    let row_bytes = crop_width as usize * 4;
    let stride = frame.width as usize * 4;
    let mut bgra = Vec::with_capacity(row_bytes * crop_height as usize);
    for y in top..bottom {
        let start = y as usize * stride + left as usize * 4;
        bgra.extend_from_slice(&frame.bgra[start..start + row_bytes]);
    }

    let png = encode_bgra_to_png(&bgra, crop_width, crop_height)?;
    Ok((bgra, crop_width, crop_height, png))
}

/// Converts top-down BGRA pixels to opaque RGBA and encodes them as PNG.
pub fn encode_bgra_to_png(bgra: &[u8], width: u32, height: u32) -> Result<Vec<u8>, String> {
    if width == 0 || height == 0 {
        return Err("image dimensions must be positive".to_string());
    }
    let len = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(4))
        .ok_or_else(|| "image dimensions are too large".to_string())?;
    if bgra.len() < len {
        return Err("pixel buffer is smaller than the image dimensions".to_string());
    }

    let mut rgba = vec![0u8; len];
    for (src, dst) in bgra[..len].chunks_exact(4).zip(rgba.chunks_exact_mut(4)) {
        dst[0] = src[2];
        dst[1] = src[1];
        dst[2] = src[0];
        dst[3] = 255; // capture pixels are opaque; GDI leaves the alpha byte zero
    }

    let mut png = Vec::new();
    {
        let mut encoder = png::Encoder::new(&mut png, width, height);
        encoder.set_color(png::ColorType::Rgba);
        encoder.set_depth(png::BitDepth::Eight);
        encoder.set_compression(png::Compression::Fast);
        let mut writer = encoder
            .write_header()
            .map_err(|e| format!("PNG header failed: {e}"))?;
        writer
            .write_image_data(&rgba)
            .map_err(|e| format!("PNG encode failed: {e}"))?;
    }
    Ok(png)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_frame() -> CapturedFrame {
        CapturedFrame {
            id: "frame".to_string(),
            width: 3,
            height: 2,
            origin_x: 10,
            origin_y: 20,
            dpi_scale: 1.0,
            // BGRA: (B,G,R,A)
            bgra: vec![
                1, 2, 3, 0, 4, 5, 6, 0, 7, 8, 9, 0, // row 0
                10, 11, 12, 0, 13, 14, 15, 0, 16, 17, 18, 0, // row 1
            ],
            png: Vec::new(),
        }
    }

    #[test]
    fn encode_swaps_channels_and_forces_opaque_alpha() {
        let pixels = [10u8, 20, 30, 0, 40, 50, 60, 0];
        let bytes = encode_bgra_to_png(&pixels, 2, 1).expect("png encode");
        assert_eq!(&bytes[..8], b"\x89PNG\r\n\x1a\n");

        let decoder = png::Decoder::new(bytes.as_slice());
        let mut reader = decoder.read_info().expect("read png info");
        let mut buf = vec![0u8; reader.output_buffer_size()];
        let info = reader.next_frame(&mut buf).expect("decode png");
        assert_eq!((info.width, info.height), (2, 1));
        assert_eq!(
            &buf[..8],
            &[30, 20, 10, 255, 60, 50, 40, 255]
        );
    }

    #[test]
    fn encode_rejects_bad_dimensions_and_short_buffers() {
        assert!(encode_bgra_to_png(&[], 0, 1).is_err());
        assert!(encode_bgra_to_png(&[0; 3], 1, 1).is_err());
    }

    #[test]
    fn crop_clamps_to_frame_and_extracts_rows() {
        let frame = sample_frame();
        let (bgra, width, height, png) =
            crop_frame(&frame, Rect::new(1, 0, 10, 10)).expect("crop");
        assert_eq!((width, height), (2, 2));
        assert_eq!(
            bgra,
            vec![4, 5, 6, 0, 7, 8, 9, 0, 13, 14, 15, 0, 16, 17, 18, 0]
        );
        assert!(png.starts_with(b"\x89PNG\r\n\x1a\n"));
    }

    #[test]
    fn crop_handles_negative_origin_and_rejects_no_overlap() {
        let frame = sample_frame();
        let (bgra, width, height, _) =
            crop_frame(&frame, Rect::new(-5, -5, 7, 7)).expect("clamped crop");
        assert_eq!((width, height), (2, 2));
        // frame-local (0,0)..(2,2): pixels (1,2,3,0),(4,5,6,0),(10,11,12,0),(13,14,15,0)
        assert_eq!(bgra, vec![1, 2, 3, 0, 4, 5, 6, 0, 10, 11, 12, 0, 13, 14, 15, 0]);

        assert!(crop_frame(&frame, Rect::new(5, 0, 2, 2)).is_err());
        assert!(crop_frame(&frame, Rect::new(0, 0, 0, 2)).is_err());
    }
}
