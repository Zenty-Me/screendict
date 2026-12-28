use crate::core::contracts::{ErrorCode, LayoutOcrService, LookupResult, OcrLayout};
#[cfg(windows)]
use crate::core::contracts::{OcrTextRegion, Rect};
use async_trait::async_trait;
use tokio_util::sync::CancellationToken;
use unicode_normalization::UnicodeNormalization;

const PREFERRED_LANGUAGES: [&str; 2] = ["en-US", "zh-Hans-CN"];

pub struct PlatformOcrService {
    #[cfg(windows)]
    engine: Option<windows::Media::Ocr::OcrEngine>,
    #[cfg(windows)]
    current_language: String,
    available_languages: Vec<String>,
}

fn fail(source: &str, code: ErrorCode) -> LookupResult<OcrLayout> {
    LookupResult {
        error: code,
        value: None,
        source: source.to_string(),
        net_ms: 0.0,
        decode_ms: 0.0,
    }
}

#[cfg(windows)]
mod native {
    use super::*;
    use windows::core::HSTRING;
    use windows::Globalization::Language;
    use windows::Graphics::Imaging::{BitmapAlphaMode, BitmapPixelFormat, SoftwareBitmap};
    use windows::Media::Ocr::{OcrEngine, OcrResult};
    use windows::Storage::Streams::DataWriter;
    use windows::Win32::Foundation::RPC_E_CHANGED_MODE;
    use windows::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_MULTITHREADED};

    fn create_engine(language_tag: &str) -> Option<(OcrEngine, String)> {
        let language = Language::CreateLanguage(&HSTRING::from(language_tag)).ok()?;
        let engine = OcrEngine::TryCreateFromLanguage(&language).ok()?;
        let tag = recognizer_tag(&engine);
        Some((engine, tag))
    }

    fn recognizer_tag(engine: &OcrEngine) -> String {
        engine
            .RecognizerLanguage()
            .and_then(|lang| lang.LanguageTag())
            .map(|tag| tag.to_string())
            .unwrap_or_default()
    }

    pub fn enumerate_languages() -> Vec<String> {
        let Ok(languages) = OcrEngine::AvailableRecognizerLanguages() else {
            return Vec::new();
        };
        let count = languages.Size().unwrap_or(0);
        let mut tags = Vec::with_capacity(count as usize);
        for index in 0..count {
            let Ok(language) = languages.GetAt(index) else {
                continue;
            };
            if let Ok(tag) = language.LanguageTag() {
                let tag = tag.to_string();
                if !tag.is_empty() {
                    tags.push(tag);
                }
            }
        }
        tags
    }

    fn find_installed<'a>(installed: &'a [String], wanted: &str) -> Option<&'a str> {
        if let Some(exact) = installed
            .iter()
            .find(|tag| tag.eq_ignore_ascii_case(wanted))
        {
            return Some(exact);
        }
        installed
            .iter()
            .find(|tag| {
                tag.len() > wanted.len()
                    && tag.as_bytes()[..wanted.len()].eq_ignore_ascii_case(wanted.as_bytes())
                    && tag.as_bytes()[wanted.len()] == b'-'
            })
            .map(|tag| tag.as_str())
    }

    pub fn create_service() -> (Option<OcrEngine>, String, Vec<String>) {
        let available = enumerate_languages();
        let mut engine: Option<OcrEngine> = None;
        let mut current_language = String::new();

        for wanted in PREFERRED_LANGUAGES {
            let Some(tag) = find_installed(&available, wanted) else {
                continue;
            };
            if let Some((created, recognizer)) = create_engine(tag) {
                current_language = recognizer;
                engine = Some(created);
                break;
            }
        }

        if engine.is_none() {
            if let Ok(created) = OcrEngine::TryCreateFromUserProfileLanguages() {
                current_language = recognizer_tag(&created);
                engine = Some(created);
            }
        }

        (engine, current_language, available)
    }

    pub fn compute_target_size(width: i32, height: i32, max_dimension: i32) -> (i32, i32) {
        let max = if max_dimension > 0 {
            max_dimension as f64
        } else {
            10000.0
        };
        let mut dw = width as f64 * 2.0;
        let mut dh = height as f64 * 2.0;
        if dw > max || dh > max {
            let factor = (max / dw).min(max / dh);
            dw *= factor;
            dh *= factor;
        }
        let clamp = |v: f64| -> i32 { ((v + 0.5).floor() as i64).clamp(1, max as i64) as i32 };
        (clamp(dw), clamp(dh))
    }

    fn resize_bgra(src: &[u8], sw: i32, sh: i32, dw: i32, dh: i32) -> Vec<u8> {
        let mut out = vec![0u8; dw as usize * dh as usize * 4];
        if sw == dw && sh == dh {
            out.copy_from_slice(src);
            for px in out.chunks_exact_mut(4) {
                px[3] = 255;
            }
            return out;
        }

        let scale_x = sw as f64 / dw as f64;
        let scale_y = sh as f64 / dh as f64;
        let sample = |x: i32, y: i32, c: usize| -> f64 {
            src[(y as usize * sw as usize + x as usize) * 4 + c] as f64
        };
        for y in 0..dh {
            let fy = ((y as f64 + 0.5) * scale_y - 0.5).max(0.0);
            let y0 = (fy.floor() as i32).min(sh - 1);
            let y1 = (y0 + 1).min(sh - 1);
            let wy = (fy - y0 as f64).clamp(0.0, 1.0);
            for x in 0..dw {
                let fx = ((x as f64 + 0.5) * scale_x - 0.5).max(0.0);
                let x0 = (fx.floor() as i32).min(sw - 1);
                let x1 = (x0 + 1).min(sw - 1);
                let wx = (fx - x0 as f64).clamp(0.0, 1.0);
                let dst = (y as usize * dw as usize + x as usize) * 4;
                for c in 0..3 {
                    let top = sample(x0, y0, c) * (1.0 - wx) + sample(x1, y0, c) * wx;
                    let bottom = sample(x0, y1, c) * (1.0 - wx) + sample(x1, y1, c) * wx;
                    out[dst + c] = (top * (1.0 - wy) + bottom * wy).round() as u8;
                }
                out[dst + 3] = 255;
            }
        }
        out
    }

    fn clamp_to_pixels(value: f64, max: i32) -> i32 {
        if value <= 0.0 {
            0
        } else if value >= max as f64 {
            max
        } else {
            value as i32
        }
    }

    pub(super) fn map_to_crop(
        x: f32,
        y: f32,
        w: f32,
        h: f32,
        scaled_w: i32,
        scaled_h: i32,
        crop_w: i32,
        crop_h: i32,
    ) -> Rect {
        if scaled_w <= 0 || scaled_h <= 0 || crop_w <= 0 || crop_h <= 0 {
            return Rect::new(0, 0, 0, 0);
        }
        if !x.is_finite() || !y.is_finite() || !w.is_finite() || !h.is_finite() {
            return Rect::new(0, 0, 0, 0);
        }
        if w <= 0.0 || h <= 0.0 {
            return Rect::new(0, 0, 0, 0);
        }

        let scale_x = crop_w as f64 / scaled_w as f64;
        let scale_y = crop_h as f64 / scaled_h as f64;
        let left = clamp_to_pixels((x as f64 * scale_x).floor(), crop_w);
        let top = clamp_to_pixels((y as f64 * scale_y).floor(), crop_h);
        let right = clamp_to_pixels(((x as f64 + w as f64) * scale_x).ceil(), crop_w);
        let bottom = clamp_to_pixels(((y as f64 + h as f64) * scale_y).ceil(), crop_h);
        if right <= left || bottom <= top {
            Rect::new(0, 0, 0, 0)
        } else {
            Rect::new(left, top, right - left, bottom - top)
        }
    }

    struct ComGuard;
    impl Drop for ComGuard {
        fn drop(&mut self) {
            unsafe {
                CoUninitialize();
            }
        }
    }

    fn recognize_on_thread(
        engine: &OcrEngine,
        bgra: &[u8],
        width: i32,
        height: i32,
        target_w: i32,
        target_h: i32,
    ) -> Result<OcrLayout, ErrorCode> {
        let com = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
        let _com_guard = if com.is_ok() {
            Some(ComGuard)
        } else if com == RPC_E_CHANGED_MODE {
            None
        } else {
            return Err(ErrorCode::OcrUnavailable);
        };

        let pixels = resize_bgra(bgra, width, height, target_w, target_h);
        let writer = DataWriter::new().map_err(|_| ErrorCode::OcrUnavailable)?;
        writer
            .WriteBytes(&pixels)
            .map_err(|_| ErrorCode::OcrUnavailable)?;
        let buffer = writer.DetachBuffer().map_err(|_| ErrorCode::OcrUnavailable)?;
        let bitmap = SoftwareBitmap::CreateCopyWithAlphaFromBuffer(
            &buffer,
            BitmapPixelFormat::Bgra8,
            target_w,
            target_h,
            BitmapAlphaMode::Premultiplied,
        )
        .map_err(|_| ErrorCode::OcrUnavailable)?;

        let operation = engine
            .RecognizeAsync(&bitmap)
            .map_err(|_| ErrorCode::OcrUnavailable)?;
        let result = operation.get().map_err(|_| ErrorCode::OcrUnavailable)?;
        build_layout(&result, target_w, target_h, width, height)
    }

    fn build_layout(
        result: &OcrResult,
        scaled_w: i32,
        scaled_h: i32,
        crop_w: i32,
        crop_h: i32,
    ) -> Result<OcrLayout, ErrorCode> {
        struct RawLine {
            text: String,
            boxes: Vec<Rect>,
        }

        let lines = result.Lines().map_err(|_| ErrorCode::OcrUnavailable)?;
        let count = lines.Size().map_err(|_| ErrorCode::OcrUnavailable)?;
        let mut raw_lines = Vec::with_capacity(count as usize);
        for index in 0..count {
            let line = lines.GetAt(index).map_err(|_| ErrorCode::OcrUnavailable)?;
            let text = line
                .Text()
                .map(|t| t.to_string())
                .unwrap_or_default();
            let mut boxes = Vec::new();
            if let Ok(words) = line.Words() {
                let word_count = words.Size().unwrap_or(0);
                for word_index in 0..word_count {
                    let Ok(word) = words.GetAt(word_index) else {
                        continue;
                    };
                    let Ok(rect) = word.BoundingRect() else {
                        continue;
                    };
                    let mapped = map_to_crop(
                        rect.X, rect.Y, rect.Width, rect.Height, scaled_w, scaled_h, crop_w,
                        crop_h,
                    );
                    if !mapped.is_empty() {
                        boxes.push(mapped);
                    }
                }
            }
            raw_lines.push(RawLine { text, boxes });
        }

        let raw_text = if count > 0 {
            raw_lines
                .iter()
                .map(|line| line.text.as_str())
                .collect::<Vec<_>>()
                .join("\n")
        } else {
            result.Text().map(|t| t.to_string()).unwrap_or_default()
        };
        let normalized = normalize_text(&raw_text);
        if normalized.is_empty() {
            return Err(ErrorCode::OcrEmpty);
        }

        let mut regions: Vec<OcrTextRegion> = Vec::new();
        let mut fallback = false;
        for line in &raw_lines {
            if line.text.trim().is_empty() {
                continue;
            }
            let mut union: Option<Rect> = None;
            for bounds in &line.boxes {
                union = Some(match union {
                    Some(existing) => existing.union(*bounds),
                    None => *bounds,
                });
            }
            let Some(bounds) = union else {
                fallback = true;
                break;
            };
            regions.push(OcrTextRegion::new(line.text.clone(), bounds, bounds.height));
        }
        if fallback || regions.is_empty() {
            let bounds = Rect::new(0, 0, crop_w, crop_h);
            regions = vec![OcrTextRegion::new(normalized.clone(), bounds, bounds.height)];
        }

        Ok(OcrLayout {
            text: normalized,
            lines: regions,
        })
    }

    pub async fn recognize(
        service: &PlatformOcrService,
        bgra: &[u8],
        width: u32,
        height: u32,
        cancel: CancellationToken,
    ) -> LookupResult<OcrLayout> {
        let source = service.current_language.clone();
        let Some(engine) = service.engine.clone() else {
            return fail(&source, ErrorCode::OcrUnavailable);
        };
        if width == 0 || height == 0 || bgra.is_empty() {
            return fail(&source, ErrorCode::OcrEmpty);
        }
        let expected = (width as usize)
            .checked_mul(height as usize)
            .and_then(|n| n.checked_mul(4));
        let Some(expected) = expected else {
            return fail(&source, ErrorCode::OcrUnavailable);
        };
        if bgra.len() < expected {
            return fail(&source, ErrorCode::OcrUnavailable);
        }
        if cancel.is_cancelled() {
            return fail(&source, ErrorCode::OcrEmpty);
        }

        let max_dimension = OcrEngine::MaxImageDimension().unwrap_or(10000) as i32;
        let (target_w, target_h) =
            compute_target_size(width as i32, height as i32, max_dimension);
        let input = bgra[..expected].to_vec();
        let crop_w = width as i32;
        let crop_h = height as i32;

        let outcome = tokio::task::spawn_blocking(move || {
            recognize_on_thread(&engine, &input, crop_w, crop_h, target_w, target_h)
        })
        .await;

        match outcome {
            Ok(Ok(layout)) => {
                if cancel.is_cancelled() {
                    return fail(&source, ErrorCode::OcrEmpty);
                }
                LookupResult::ok(layout, source, 0.0, 0.0)
            }
            Ok(Err(code)) => fail(&source, code),
            Err(_) => fail(&source, ErrorCode::OcrUnavailable),
        }
    }
}

fn hyphen_break_regex() -> &'static regex::Regex {
    static REGEX: std::sync::OnceLock<regex::Regex> = std::sync::OnceLock::new();
    REGEX.get_or_init(|| {
        regex::Regex::new(r"([A-Za-z])-\s*\n\s*([A-Za-z])").expect("valid hyphen break regex")
    })
}

fn normalize_text(raw: &str) -> String {
    if raw.is_empty() {
        return String::new();
    }
    let normalized: String = raw.nfc().collect();
    let joined = hyphen_break_regex().replace_all(&normalized, "${1}${2}");
    joined
        .split('\n')
        .map(str::trim)
        .filter(|line| !line.is_empty())
        .collect::<Vec<_>>()
        .join(" ")
}

#[cfg(windows)]
impl PlatformOcrService {
    pub fn new() -> Self {
        let (engine, current_language, available_languages) = native::create_service();
        Self {
            engine,
            current_language,
            available_languages,
        }
    }
}

#[cfg(not(windows))]
impl PlatformOcrService {
    pub fn new() -> Self {
        Self {
            available_languages: Vec::new(),
        }
    }
}

impl Default for PlatformOcrService {
    fn default() -> Self {
        Self::new()
    }
}

impl PlatformOcrService {
    pub fn current_language(&self) -> &str {
        <Self as LayoutOcrService>::current_language(self)
    }

    pub fn available_languages(&self) -> Vec<String> {
        <Self as LayoutOcrService>::available_languages(self)
    }

    pub async fn recognize_layout(
        &self,
        bgra: &[u8],
        width: u32,
        height: u32,
        cancel: CancellationToken,
    ) -> LookupResult<OcrLayout> {
        <Self as LayoutOcrService>::recognize_layout(self, bgra, width, height, cancel).await
    }
}

#[async_trait]
impl LayoutOcrService for PlatformOcrService {
    fn current_language(&self) -> &str {
        #[cfg(windows)]
        {
            &self.current_language
        }
        #[cfg(not(windows))]
        {
            ""
        }
    }

    fn available_languages(&self) -> Vec<String> {
        self.available_languages.clone()
    }

    async fn recognize_layout(
        &self,
        bgra: &[u8],
        width: u32,
        height: u32,
        cancel: CancellationToken,
    ) -> LookupResult<OcrLayout> {
        #[cfg(windows)]
        {
            native::recognize(self, bgra, width, height, cancel).await
        }
        #[cfg(not(windows))]
        {
            let _ = (bgra, width, height, cancel);
            fail("", ErrorCode::OcrUnavailable)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalizes_hyphenated_line_breaks_and_whitespace() {
        assert_eq!(normalize_text("multi-\nline  word"), "multiline  word");
        assert_eq!(
            normalize_text("  Hello \r\n  world  \n\n  foo-bar  "),
            "Hello world foo-bar"
        );
        assert_eq!(normalize_text("   \n\t"), "");
        // NFC: decomposed "é" (e + combining acute) becomes one scalar.
        assert_eq!(normalize_text("e\u{301}") .chars().count(), 1);
    }

    #[cfg(windows)]
    #[test]
    fn target_size_matches_csharp_clamping() {
        assert_eq!(native::compute_target_size(100, 50, 10000), (200, 100));
        assert_eq!(native::compute_target_size(6000, 3000, 10000), (10000, 5000));
        assert_eq!(native::compute_target_size(1, 1, 10000), (2, 2));
        assert_eq!(native::compute_target_size(6000, 6000, 100), (100, 100));
    }

    #[cfg(windows)]
    #[test]
    fn map_to_crop_rounds_outward_and_clamps() {
        let r = native::map_to_crop(1.2, 2.7, 10.1, 5.2, 20, 10, 10, 5);
        assert_eq!(r, Rect::new(0, 1, 6, 3));
        let clamped = native::map_to_crop(-5.0, -5.0, 100.0, 100.0, 20, 10, 10, 5);
        assert_eq!(clamped, Rect::new(0, 0, 10, 5));
        assert!(native::map_to_crop(0.0, 0.0, 0.0, 0.0, 20, 10, 10, 5).is_empty());
    }

    #[cfg(windows)]
    #[tokio::test]
    async fn winrt_ocr_initializes_and_recognizes_synthetic_buffer() {
        let service = PlatformOcrService::new();
        let languages = service.available_languages();
        assert!(
            !service.current_language().is_empty(),
            "no WinRT OCR engine initialized; available languages: {languages:?}"
        );
        // 64x32 opaque white BGRA: exercise the whole WinRT pipeline without expecting text.
        let bgra = vec![255u8; 64 * 32 * 4];
        let result = service
            .recognize_layout(&bgra, 64, 32, CancellationToken::new())
            .await;
        assert!(
            matches!(result.error, ErrorCode::OcrEmpty | ErrorCode::None),
            "unexpected OCR result error: {:?} (source={})",
            result.error,
            result.source
        );
    }
}
