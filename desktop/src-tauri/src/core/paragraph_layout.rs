use std::cmp::Ordering;

use super::contracts::{OcrTextRegion, ParagraphBlock, Rect};
use super::text_rules::clean_ocr_text;

const MIN_OVERLAP_FRACTION: f64 = 0.5;
const MIN_HEIGHT_RATIO: f64 = 0.6;
const MAX_HEIGHT_RATIO: f64 = 1.7;
const MIN_GAP_FACTOR: f64 = -0.25;
const MAX_GAP_FACTOR: f64 = 1.0;
const MIN_SAME_ROW_VERTICAL_OVERLAP: f64 = 0.5;
const MIN_SAME_ROW_HEIGHT_RATIO: f64 = 0.45;
const MAX_SAME_ROW_HEIGHT_RATIO: f64 = 2.2;
const MIN_HORIZONTAL_GAP_FACTOR: f64 = -0.5;
const MAX_HORIZONTAL_GAP_FACTOR: f64 = 2.5;

fn intersect(a: Rect, b: Rect) -> Rect {
    let left = a.x.max(b.x);
    let top = a.y.max(b.y);
    let right = a.right().min(b.right());
    let bottom = a.bottom().min(b.bottom());
    if right <= left || bottom <= top {
        Rect::default()
    } else {
        Rect::new(left, top, right - left, bottom - top)
    }
}

fn clamp_bounds(bounds: Rect, crop_width: i32, crop_height: i32) -> Rect {
    if crop_width <= 0 || crop_height <= 0 {
        return bounds;
    }
    let left = bounds.x.clamp(0, crop_width);
    let top = bounds.y.clamp(0, crop_height);
    let right = bounds.right().clamp(0, crop_width);
    let bottom = bounds.bottom().clamp(0, crop_height);
    if right <= left || bottom <= top {
        Rect::default()
    } else {
        Rect::new(left, top, right - left, bottom - top)
    }
}

fn compare_reading_order(left: &OcrTextRegion, right: &OcrTextRegion) -> Ordering {
    left.bounds
        .y
        .cmp(&right.bounds.y)
        .then_with(|| left.bounds.x.cmp(&right.bounds.x))
        .then_with(|| left.bounds.right().cmp(&right.bounds.right()))
        .then_with(|| left.bounds.bottom().cmp(&right.bounds.bottom()))
        .then_with(|| left.text.cmp(&right.text))
}

fn compare_left_to_right(left: &OcrTextRegion, right: &OcrTextRegion) -> Ordering {
    left.bounds
        .x
        .cmp(&right.bounds.x)
        .then_with(|| left.bounds.y.cmp(&right.bounds.y))
        .then_with(|| left.bounds.right().cmp(&right.bounds.right()))
        .then_with(|| left.bounds.bottom().cmp(&right.bounds.bottom()))
        .then_with(|| left.text.cmp(&right.text))
}

pub fn group_paragraphs(
    lines: &[OcrTextRegion],
    bgra: &[u8],
    width: u32,
    height: u32,
) -> Vec<ParagraphBlock> {
    let crop_width = i32::try_from(width).unwrap_or(i32::MAX);
    let crop_height = i32::try_from(height).unwrap_or(i32::MAX);
    if crop_width <= 0 || crop_height <= 0 {
        return Vec::new();
    }

    let crop = Rect::new(0, 0, crop_width, crop_height);
    let mut valid_lines = Vec::new();
    let mut invalid_line = false;
    let mut has_text = false;
    for line in lines {
        if line.text.trim().is_empty() {
            continue;
        }
        has_text = true;
        if intersect(crop, line.bounds).is_empty() {
            invalid_line = true;
            break;
        }
        valid_lines.push(line.clone());
    }

    if invalid_line {
        let joined = lines
            .iter()
            .map(|line| line.text.as_str())
            .collect::<Vec<_>>()
            .join("\n");
        let text = clean_ocr_text(&joined);
        if text.is_empty() {
            return Vec::new();
        }
        let fallback = OcrTextRegion::new(text, crop, crop_height);
        return region_to_block(&fallback, bgra, width, height);
    }
    if valid_lines.is_empty() {
        if !has_text {
            return Vec::new();
        }
        let joined = lines
            .iter()
            .map(|line| line.text.as_str())
            .collect::<Vec<_>>()
            .join("\n");
        let text = clean_ocr_text(&joined);
        if text.is_empty() {
            return Vec::new();
        }
        let fallback = OcrTextRegion::new(text, crop, crop_height);
        return region_to_block(&fallback, bgra, width, height);
    }

    valid_lines.sort_by(compare_reading_order);
    let lines = merge_same_row_lines(valid_lines, crop_width, crop_height);
    let visual_markers = detect_visual_markers(&lines, bgra, width, height);

    let mut blocks: Vec<Vec<OcrTextRegion>> = Vec::new();
    let mut block_bounds: Vec<Rect> = Vec::new();
    for index in 0..lines.len() {
        let line = lines[index].clone();
        let best = find_best_block(&blocks, &block_bounds, &lines, &visual_markers, index);
        if best < 0 {
            blocks.push(vec![line.clone()]);
            block_bounds.push(line.bounds);
        } else {
            let best = best as usize;
            blocks[best].push(line.clone());
            block_bounds[best] = block_bounds[best].union(line.bounds);
        }
    }

    let mut result: Vec<OcrTextRegion> = blocks
        .iter()
        .map(|members| build_region(members, crop_width, crop_height))
        .collect();
    result.sort_by(compare_reading_order);

    result
        .iter()
        .flat_map(|region| region_to_block(region, bgra, width, height))
        .collect()
}

fn region_to_block(
    region: &OcrTextRegion,
    bgra: &[u8],
    width: u32,
    height: u32,
) -> Vec<ParagraphBlock> {
    let background = sample_background(bgra, width, height, region.bounds);
    let foreground = sample_foreground(bgra, width, height, region.bounds, background);
    vec![ParagraphBlock {
        text: region.text.clone(),
        bounds: region.bounds,
        line_height: region.line_height,
        background_rgba: background,
        foreground_rgba: foreground,
    }]
}

fn merge_same_row_lines(lines: Vec<OcrTextRegion>, crop_width: i32, crop_height: i32) -> Vec<OcrTextRegion> {
    if lines.len() <= 1 {
        return lines;
    }
    let mut by_left = lines;
    by_left.sort_by(compare_left_to_right);

    let mut chains: Vec<Vec<OcrTextRegion>> = Vec::new();
    for segment in by_left {
        let mut best: Option<usize> = None;
        let mut best_gap = 0.0;
        let mut best_overlap_y = 0.0;
        for (chain_index, chain) in chains.iter().enumerate() {
            let previous = chain.last().expect("chains are non-empty");
            let Some((gap_x, overlap_y)) = can_merge_horizontally(previous, &segment) else {
                continue;
            };
            if best.is_none()
                || gap_x < best_gap - 1e-9
                || ((gap_x - best_gap).abs() <= 1e-9 && overlap_y > best_overlap_y)
            {
                best = Some(chain_index);
                best_gap = gap_x;
                best_overlap_y = overlap_y;
            }
        }
        match best {
            Some(index) => chains[index].push(segment),
            None => chains.push(vec![segment]),
        }
    }

    let mut merged = Vec::with_capacity(chains.len());
    for chain in chains {
        if chain.len() == 1 {
            merged.push(chain.into_iter().next().expect("chain has one item"));
            continue;
        }
        let mut text = String::new();
        let mut bounds = Rect::default();
        for (index, member) in chain.iter().enumerate() {
            if !text.is_empty() {
                text.push(' ');
            }
            text.push_str(member.text.trim());
            bounds = if index == 0 {
                member.bounds
            } else {
                bounds.union(member.bounds)
            };
        }
        let clamped = clamp_bounds(bounds, crop_width, crop_height);
        merged.push(OcrTextRegion::new(text, clamped, clamped.height));
    }
    merged.sort_by(compare_reading_order);
    merged
}

fn can_merge_horizontally(left: &OcrTextRegion, right: &OcrTextRegion) -> Option<(f64, f64)> {
    let a = left.bounds;
    let b = right.bounds;
    let overlap_pixels = a.bottom().min(b.bottom()) - a.y.max(b.y);
    if overlap_pixels <= 0 {
        return None;
    }
    let shorter_height = a.height.min(b.height);
    if shorter_height <= 0 {
        return None;
    }
    let overlap_y = overlap_pixels as f64 / shorter_height as f64;
    if overlap_y < MIN_SAME_ROW_VERTICAL_OVERLAP {
        return None;
    }
    let height_ratio = b.height as f64 / a.height as f64;
    if !(MIN_SAME_ROW_HEIGHT_RATIO..=MAX_SAME_ROW_HEIGHT_RATIO).contains(&height_ratio) {
        return None;
    }
    let max_height = a.height.max(b.height) as f64;
    let gap_x = (b.x - a.right()) as f64;
    if gap_x < MIN_HORIZONTAL_GAP_FACTOR * max_height
        || gap_x > MAX_HORIZONTAL_GAP_FACTOR * max_height
    {
        return None;
    }
    Some((gap_x, overlap_y))
}

fn bitmap_dims(bgra: &[u8], width: u32, height: u32) -> Option<(usize, usize)> {
    let w = usize::try_from(width).ok()?;
    let h = usize::try_from(height).ok()?;
    if w == 0 || h == 0 {
        return None;
    }
    let bytes = w.checked_mul(h)?.checked_mul(4)?;
    if bgra.len() < bytes {
        return None;
    }
    Some((w, h))
}

fn detect_visual_markers(
    lines: &[OcrTextRegion],
    bgra: &[u8],
    width: u32,
    height: u32,
) -> Vec<bool> {
    let mut markers = vec![false; lines.len()];
    let Some((w, h)) = bitmap_dims(bgra, width, height) else {
        return markers;
    };
    if lines.len() <= 1 {
        return markers;
    }
    for (index, line) in lines.iter().enumerate() {
        if starts_with_list_marker(&line.text) {
            continue;
        }
        markers[index] = has_left_margin_marker(lines, index, bgra, w, h);
    }
    markers
}

fn has_left_margin_marker(
    lines: &[OcrTextRegion],
    index: usize,
    pixels: &[u8],
    width: usize,
    height: usize,
) -> bool {
    let r = lines[index].bounds;
    let h = r.height;
    if h < 6 || r.x < 4 {
        return false;
    }
    let max_search_w = 14.max((h as f64 * 2.2).ceil() as i32);
    let min_gap = 2.max(h / 10);
    let mut left_limit = 0.max(r.x - max_search_w);
    let right_limit = (width as i32 - 1).min(r.x - min_gap);

    for (j, other_line) in lines.iter().enumerate() {
        if j == index {
            continue;
        }
        let other = other_line.bounds;
        if other.bottom() <= r.y || other.y >= r.bottom() {
            continue;
        }
        if other.right() <= r.x && other.right() + 2 > left_limit {
            left_limit = other.right() + 2;
        }
    }

    let top = 0.max(r.y);
    let bottom = (height as i32).min(r.bottom());
    if right_limit - left_limit < 3 || bottom - top < 4 {
        return false;
    }

    let (bg_b, bg_g, bg_r) =
        sample_strip_background(pixels, width, height, left_limit, right_limit, top, bottom);

    let mut ink_count = 0;
    let mut min_x = width as i32;
    let mut max_x = -1;
    let mut min_y = height as i32;
    let mut max_y = -1;
    for y in top..bottom {
        let row_offset = y as usize * width * 4;
        for x in left_limit..right_limit {
            let p = row_offset + x as usize * 4;
            if !is_ink(pixels[p], pixels[p + 1], pixels[p + 2], bg_b, bg_g, bg_r) {
                continue;
            }
            ink_count += 1;
            min_x = min_x.min(x);
            max_x = max_x.max(x);
            min_y = min_y.min(y);
            max_y = max_y.max(y);
        }
    }

    if ink_count < 4 {
        return false;
    }
    let ink_w = max_x - min_x + 1;
    let ink_h = max_y - min_y + 1;
    if ink_w < 2 || ink_h < 2 {
        return false;
    }
    if ink_w as f64 > 24.0f64.max(h as f64 * 1.4) {
        return false;
    }
    if ink_h as f64 > h as f64 * 0.92 {
        return false;
    }

    if max_x >= right_limit - 1
        && has_ink_in_column(
            pixels, width, right_limit, min_y, max_y, bg_b, bg_g, bg_r,
        )
    {
        return false;
    }

    if min_y <= top + 1
        && max_y >= bottom - 2
        && has_ink_in_row(
            pixels,
            width,
            height,
            min_x,
            max_x,
            top - 2,
            bg_b,
            bg_g,
            bg_r,
        )
        && has_ink_in_row(
            pixels,
            width,
            height,
            min_x,
            max_x,
            bottom + 1,
            bg_b,
            bg_g,
            bg_r,
        )
    {
        return false;
    }

    true
}

#[allow(clippy::too_many_arguments)]
fn sample_strip_background(
    pixels: &[u8],
    width: usize,
    height: usize,
    left: i32,
    right: i32,
    top: i32,
    bottom: i32,
) -> (u8, u8, u8) {
    let mut bs = Vec::new();
    let mut gs = Vec::new();
    let mut rs = Vec::new();
    let row_top = if top > 0 { top - 1 } else { top };
    let row_bottom = if bottom < height as i32 {
        bottom
    } else {
        bottom - 1
    };
    let col_right = if right < width as i32 {
        right
    } else {
        width as i32 - 1
    };

    for x in left..right {
        let p1 = (row_top as usize * width + x as usize) * 4;
        bs.push(pixels[p1]);
        gs.push(pixels[p1 + 1]);
        rs.push(pixels[p1 + 2]);
        let p2 = (row_bottom as usize * width + x as usize) * 4;
        bs.push(pixels[p2]);
        gs.push(pixels[p2 + 1]);
        rs.push(pixels[p2 + 2]);
    }
    for y in top..bottom {
        let p = (y as usize * width + col_right as usize) * 4;
        bs.push(pixels[p]);
        gs.push(pixels[p + 1]);
        rs.push(pixels[p + 2]);
    }

    if bs.is_empty() {
        return (128, 128, 128);
    }
    bs.sort_unstable();
    gs.sort_unstable();
    rs.sort_unstable();
    let mid = bs.len() / 2;
    (bs[mid], gs[mid], rs[mid])
}

fn is_ink(b: u8, g: u8, r: u8, bg_b: u8, bg_g: u8, bg_r: u8) -> bool {
    let db = b as i32 - bg_b as i32;
    let dg = g as i32 - bg_g as i32;
    let dr = r as i32 - bg_r as i32;
    db * db + dg * dg + dr * dr > 2500
}

fn has_ink_in_column(
    pixels: &[u8],
    width: usize,
    x: i32,
    min_y: i32,
    max_y: i32,
    bg_b: u8,
    bg_g: u8,
    bg_r: u8,
) -> bool {
    if x < 0 || x as usize >= width {
        return false;
    }
    for y in min_y..=max_y {
        let p = (y as usize * width + x as usize) * 4;
        if is_ink(pixels[p], pixels[p + 1], pixels[p + 2], bg_b, bg_g, bg_r) {
            return true;
        }
    }
    false
}

#[allow(clippy::too_many_arguments)]
fn has_ink_in_row(
    pixels: &[u8],
    width: usize,
    height: usize,
    min_x: i32,
    max_x: i32,
    y: i32,
    bg_b: u8,
    bg_g: u8,
    bg_r: u8,
) -> bool {
    if y < 0 || y as usize >= height {
        return false;
    }
    let row_offset = y as usize * width * 4;
    for x in min_x..=max_x {
        let p = row_offset + x as usize * 4;
        if is_ink(pixels[p], pixels[p + 1], pixels[p + 2], bg_b, bg_g, bg_r) {
            return true;
        }
    }
    false
}

fn find_best_block(
    blocks: &[Vec<OcrTextRegion>],
    block_bounds: &[Rect],
    lines: &[OcrTextRegion],
    visual_markers: &[bool],
    line_index: usize,
) -> i32 {
    if visual_markers[line_index] {
        return -1;
    }
    let line = &lines[line_index];
    let mut best: i32 = -1;
    let mut best_gap = 0.0;
    let mut best_overlap = 0.0;

    for (index, block) in blocks.iter().enumerate() {
        let previous = block.last().expect("blocks are non-empty");
        let Some((gap, overlap)) = can_join(previous, line, lines) else {
            continue;
        };
        let candidate_bounds = block_bounds[index].union(line.bounds);
        if swallows_peer(candidate_bounds, index, block_bounds, lines, line_index) {
            continue;
        }
        if best < 0
            || gap < best_gap - 1e-9
            || ((gap - best_gap).abs() <= 1e-9 && overlap > best_overlap)
        {
            best = index as i32;
            best_gap = gap;
            best_overlap = overlap;
        }
    }
    best
}

fn swallows_peer(
    candidate_bounds: Rect,
    self_index: usize,
    block_bounds: &[Rect],
    lines: &[OcrTextRegion],
    line_index: usize,
) -> bool {
    for (j, bounds) in block_bounds.iter().enumerate() {
        if j == self_index {
            continue;
        }
        if overlaps_substantially(candidate_bounds, *bounds) {
            return true;
        }
    }
    for line in lines.iter().skip(line_index + 1) {
        if line.bounds.y >= candidate_bounds.bottom() {
            break;
        }
        if overlaps_substantially(candidate_bounds, line.bounds) {
            return true;
        }
    }
    false
}

fn overlaps_substantially(a: Rect, b: Rect) -> bool {
    let inter = intersect(a, b);
    if inter.width <= 0 || inter.height <= 0 {
        return false;
    }
    let min_h = a.height.min(b.height);
    inter.height as f64 > min_h as f64 * 0.25
}

fn can_join(
    previous: &OcrTextRegion,
    current: &OcrTextRegion,
    lines: &[OcrTextRegion],
) -> Option<(f64, f64)> {
    if starts_with_list_marker(&current.text) || ends_with_heading_colon(&previous.text) {
        return None;
    }
    let prev = previous.bounds;
    let cur = current.bounds;
    let overlap_pixels = prev.right().min(cur.right()) - prev.x.max(cur.x);
    if overlap_pixels <= 0 {
        return None;
    }
    let shorter_width = prev.width.min(cur.width);
    let overlap = overlap_pixels as f64 / shorter_width as f64;
    if overlap < MIN_OVERLAP_FRACTION {
        return None;
    }
    let height_ratio = cur.height as f64 / prev.height as f64;
    if !(MIN_HEIGHT_RATIO..=MAX_HEIGHT_RATIO).contains(&height_ratio) {
        return None;
    }
    if (prev.height - cur.height).abs() >= 6 && (height_ratio <= 0.74 || height_ratio >= 1.35) {
        return None;
    }
    let max_height = cur.height.max(prev.height) as f64;
    let gap = (cur.y - prev.bottom()) as f64;
    if gap < MIN_GAP_FACTOR * max_height || gap > MAX_GAP_FACTOR * max_height {
        return None;
    }
    let prev_center_y = prev.y as f64 + prev.height as f64 / 2.0;
    let cur_center_y = cur.y as f64 + cur.height as f64 / 2.0;
    if cur_center_y <= prev_center_y {
        return None;
    }
    if is_short_sentence_end(previous, current, lines, max_height) {
        return None;
    }
    Some((gap, overlap))
}

fn is_short_sentence_end(
    previous: &OcrTextRegion,
    current: &OcrTextRegion,
    lines: &[OcrTextRegion],
    max_height: f64,
) -> bool {
    if !ends_with_sentence_punctuation(&previous.text) {
        return false;
    }
    let col_right = estimate_column_right(lines, previous, current);
    let trailing_space = col_right - previous.bounds.right();
    if trailing_space <= 0 {
        return false;
    }
    let min_margin = estimate_first_token_width(current).max(max_height * 1.5);
    trailing_space as f64 >= min_margin
}

fn ends_with_sentence_punctuation(text: &str) -> bool {
    let chars: Vec<char> = text.chars().collect();
    let mut index = chars.len();
    while index > 0 && chars[index - 1].is_whitespace() {
        index -= 1;
    }
    while index > 0 && is_closing_quote_or_bracket(chars[index - 1]) {
        index -= 1;
    }
    if index == 0 {
        return false;
    }
    matches!(chars[index - 1], '.' | '!' | '?' | '。' | '！' | '？')
}

fn is_closing_quote_or_bracket(c: char) -> bool {
    matches!(
        c,
        '"' | '\'' | '”' | '’' | ')' | ']' | '）' | '」' | '》'
    )
}

fn estimate_column_right(
    lines: &[OcrTextRegion],
    previous: &OcrTextRegion,
    current: &OcrTextRegion,
) -> i32 {
    let col_left = previous.bounds.x.min(current.bounds.x);
    let max_h = previous.bounds.height.max(current.bounds.height);
    let left_tolerance = 20.max(max_h * 2);
    let mut col_right = previous.bounds.right().max(current.bounds.right());
    for line in lines {
        let bounds = line.bounds;
        if (bounds.x - col_left).abs() <= left_tolerance && bounds.right() > col_right {
            col_right = bounds.right();
        }
    }
    col_right
}

fn estimate_first_token_width(line: &OcrTextRegion) -> f64 {
    let trimmed = line.text.trim_start();
    if trimmed.is_empty() {
        return 0.0;
    }
    let chars: Vec<char> = trimmed.chars().collect();
    let avg_char_width = line.bounds.width as f64 / chars.len().max(1) as f64;
    if chars[0] > '\u{7F}' {
        return (line.bounds.height as f64 * 1.5).max(avg_char_width * 2.0);
    }
    let mut len = 0;
    while len < chars.len() && !chars[len].is_whitespace() {
        len += 1;
    }
    (len + 1) as f64 * avg_char_width * 1.25
}

fn starts_with_list_marker(text: &str) -> bool {
    let trimmed = text.trim_start();
    if trimmed.is_empty() {
        return false;
    }
    let chars: Vec<char> = trimmed.chars().collect();
    let first = chars[0];
    if is_bullet_symbol(first) {
        return true;
    }
    if matches!(first, '-' | '*' | '+' | '–' | '—')
        && chars.len() >= 2
        && chars[1].is_whitespace()
    {
        return true;
    }
    if first == '['
        && chars.len() >= 4
        && chars[2] == ']'
        && matches!(chars[1], ' ' | 'x' | 'X')
        && chars[3].is_whitespace()
    {
        return true;
    }
    if matches!(first, '(' | '[' | '（') {
        let close = match first {
            '(' => ')',
            '[' => ']',
            _ => '）',
        };
        let mut i = 1;
        while i < chars.len() && i <= 3 && chars[i].is_ascii_digit() {
            i += 1;
        }
        if i > 1 && i < chars.len() && chars[i] == close {
            return true;
        }
    }
    if first.is_ascii_digit() {
        let mut i = 0;
        while i < chars.len() && i < 3 && chars[i].is_ascii_digit() {
            i += 1;
        }
        if i < chars.len() {
            let sep = chars[i];
            if sep == '、' || sep == '）' {
                return true;
            }
            if (sep == '.' || sep == ')')
                && i + 1 < chars.len()
                && (chars[i + 1].is_whitespace() || chars[i + 1] > '\u{7F}')
            {
                return true;
            }
        }
    }
    false
}

fn is_bullet_symbol(c: char) -> bool {
    if ('①'..='⑳').contains(&c) {
        return true;
    }
    matches!(
        c,
        '•' | '·' | '▪' | '▫' | '◦' | '●' | '○' | '‣' | '⁃' | '■' | '□' | '▸'
            | '▹' | '►' | '➢' | '➤' | '✓' | '✔' | '✕' | '✗' | '▍' | '▎' | '▏'
    )
}

fn ends_with_heading_colon(text: &str) -> bool {
    let trimmed = text.trim();
    if trimmed.is_empty() || trimmed.chars().count() > 80 {
        return false;
    }
    matches!(trimmed.chars().last(), Some(':') | Some('：'))
}

fn build_region(members: &[OcrTextRegion], crop_width: i32, crop_height: i32) -> OcrTextRegion {
    let mut text = String::new();
    let mut bounds = Rect::default();
    let mut has_bounds = false;
    let mut heights = Vec::with_capacity(members.len());
    for member in members {
        if !text.is_empty() {
            text.push('\n');
        }
        text.push_str(&member.text);
        bounds = if has_bounds {
            bounds.union(member.bounds)
        } else {
            member.bounds
        };
        heights.push(if member.line_height > 0 {
            member.line_height
        } else {
            member.bounds.height
        });
        has_bounds = true;
    }
    heights.sort_unstable();
    let line_height = if heights.is_empty() {
        0
    } else {
        heights[heights.len() / 2]
    };
    OcrTextRegion::new(
        clean_ocr_text(&text),
        clamp_bounds(bounds, crop_width, crop_height),
        line_height,
    )
}

fn relative_luminance(rgba: [u8; 4]) -> f64 {
    fn linear(channel: f64) -> f64 {
        if channel <= 0.03928 {
            channel / 12.92
        } else {
            ((channel + 0.055) / 1.055).powf(2.4)
        }
    }
    let r = linear(rgba[0] as f64 / 255.0);
    let g = linear(rgba[1] as f64 / 255.0);
    let b = linear(rgba[2] as f64 / 255.0);
    let luminance = 0.2126 * r + 0.7152 * g + 0.0722 * b;
    luminance.clamp(0.0, 1.0)
}

fn contrast_text(background: [u8; 4]) -> [u8; 4] {
    if relative_luminance(background) > 0.42 {
        [20, 24, 28, 255]
    } else {
        [255, 255, 255, 255]
    }
}

fn sample_background(bgra: &[u8], width: u32, height: u32, block: Rect) -> [u8; 4] {
    let fallback = [128, 128, 128, 255];
    let Some((w, h)) = bitmap_dims(bgra, width, height) else {
        return fallback;
    };
    let w_i = w as i32;
    let h_i = h as i32;
    let left = 0.max(block.x);
    let right = (w_i - 1).min(block.right() - 1);
    let top = 0.max(block.y);
    let bottom = (h_i - 1).min(block.bottom() - 1);
    if right < left || bottom < top {
        return fallback;
    }

    let columns_left = if block.x >= 2 {
        [block.x - 1, block.x - 2]
    } else {
        [left, (w_i - 1).min(left + 1)]
    };
    let columns_right = if block.right() <= w_i - 2 {
        [block.right(), block.right() + 1]
    } else {
        [right, 0.max(right - 1)]
    };
    let rows_top = if block.y >= 2 {
        [block.y - 1, block.y - 2]
    } else {
        [top, (h_i - 1).min(top + 1)]
    };
    let rows_bottom = if block.bottom() <= h_i - 2 {
        [block.bottom(), block.bottom() + 1]
    } else {
        [bottom, 0.max(bottom - 1)]
    };

    let mut reds = Vec::new();
    let mut greens = Vec::new();
    let mut blues = Vec::new();
    let mut add_pixel = |x: i32, y: i32| {
        if x < 0 || y < 0 || x >= w_i || y >= h_i {
            return;
        }
        let p = (y as usize * w + x as usize) * 4;
        blues.push(bgra[p]);
        greens.push(bgra[p + 1]);
        reds.push(bgra[p + 2]);
    };

    for x in columns_left {
        for y in top..=bottom {
            add_pixel(x, y);
        }
    }
    for x in columns_right {
        for y in top..=bottom {
            add_pixel(x, y);
        }
    }
    for y in rows_top {
        for x in left..=right {
            add_pixel(x, y);
        }
    }
    for y in rows_bottom {
        for x in left..=right {
            add_pixel(x, y);
        }
    }
    if reds.is_empty() {
        return fallback;
    }
    reds.sort_unstable();
    greens.sort_unstable();
    blues.sort_unstable();
    let mid = reds.len() / 2;
    [reds[mid], greens[mid], blues[mid], 255]
}

fn sample_foreground(
    bgra: &[u8],
    width: u32,
    height: u32,
    block: Rect,
    background: [u8; 4],
) -> [u8; 4] {
    let fallback = contrast_text(background);
    let Some((w, h)) = bitmap_dims(bgra, width, height) else {
        return fallback;
    };
    if block.width < 4 || block.height < 4 {
        return fallback;
    }
    let w_i = w as i32;
    let h_i = h as i32;
    let bg_lum = relative_luminance(background);
    let step_x = 1.max(block.width / 24);
    let step_y = 1.max(block.height / 16);
    let mut reds = Vec::new();
    let mut greens = Vec::new();
    let mut blues = Vec::new();

    let mut y = block.y;
    while y < block.bottom() {
        let mut x = block.x;
        while x < block.right() {
            if x >= 0 && y >= 0 && x < w_i && y < h_i {
                let p = (y as usize * w + x as usize) * 4;
                let b = bgra[p] as i32;
                let g = bgra[p + 1] as i32;
                let r = bgra[p + 2] as i32;
                let dr = r - background[0] as i32;
                let dg = g - background[1] as i32;
                let db = b - background[2] as i32;
                if dr * dr + dg * dg + db * db >= 3600 {
                    blues.push(bgra[p]);
                    greens.push(bgra[p + 1]);
                    reds.push(bgra[p + 2]);
                }
            }
            match x.checked_add(step_x) {
                Some(next) if next > x => x = next,
                _ => break,
            }
        }
        match y.checked_add(step_y) {
            Some(next) if next > y => y = next,
            _ => break,
        }
    }

    if reds.len() < 4 {
        return fallback;
    }
    reds.sort_unstable();
    greens.sort_unstable();
    blues.sort_unstable();
    let mid = reds.len() / 2;
    let candidate = [reds[mid], greens[mid], blues[mid], 255];
    let max_c = candidate[0].max(candidate[1]).max(candidate[2]);
    let min_c = candidate[0].min(candidate[1]).min(candidate[2]);
    if max_c - min_c < 45 {
        return fallback;
    }
    let fg_lum = relative_luminance(candidate);
    let contrast = (bg_lum.max(fg_lum) + 0.05) / (bg_lum.min(fg_lum) + 0.05);
    if contrast >= 3.0 {
        candidate
    } else {
        fallback
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use super::super::contracts::Rect;

    fn line(text: &str, x: i32, y: i32, w: i32, h: i32) -> OcrTextRegion {
        OcrTextRegion::new(text, Rect::new(x, y, w, h), h)
    }

    fn white_image(w: u32, h: u32) -> Vec<u8> {
        vec![255; (w * h * 4) as usize]
    }

    #[test]
    fn empty_and_invalid_crop_return_no_blocks() {
        let lines = vec![line("hello", 10, 10, 80, 20)];
        assert!(group_paragraphs(&[], &[], 0, 100).is_empty());
        assert!(group_paragraphs(&[], &[], 100, 0).is_empty());
        assert!(group_paragraphs(&lines, &[], 100, 100).len() == 1);
    }

    #[test]
    fn groups_vertically_aligned_lines_into_paragraph() {
        let lines = vec![
            line("This is the first line of the", 20, 20, 220, 20),
            line("paragraph and it continues", 20, 46, 200, 20),
            line("onto a third line.", 20, 72, 160, 20),
        ];
        let blocks = group_paragraphs(&lines, &white_image(300, 200), 300, 200);
        assert_eq!(blocks.len(), 1);
        assert_eq!(
            blocks[0].text,
            "This is the first line of the paragraph and it continues onto a third line."
        );
        assert_eq!(blocks[0].bounds, Rect::new(20, 20, 220, 72));
        assert_eq!(blocks[0].line_height, 20);
        assert_eq!(blocks[0].background_rgba, [255, 255, 255, 255]);
        assert_eq!(blocks[0].foreground_rgba, [20, 24, 28, 255]);
    }

    #[test]
    fn merges_same_row_fragments() {
        let lines = vec![
            line("foo", 10, 10, 30, 20),
            line("bar", 46, 12, 30, 18),
            line("second line", 10, 40, 90, 20),
        ];
        let blocks = group_paragraphs(&lines, &white_image(200, 120), 200, 120);
        assert_eq!(blocks.len(), 1);
        assert_eq!(blocks[0].text, "foo bar second line");
    }

    #[test]
    fn list_marker_starts_new_block() {
        let lines = vec![
            line("Intro line of paragraph", 20, 20, 200, 20),
            line("2. Second item starts here", 20, 46, 220, 20),
            line("and continues here", 20, 72, 180, 20),
        ];
        let blocks = group_paragraphs(&lines, &white_image(300, 150), 300, 150);
        assert_eq!(blocks.len(), 2);
        assert!(blocks[0].text.starts_with("Intro line"));
        assert_eq!(blocks[1].text, "2. Second item starts here and continues here");
    }

    #[test]
    fn heading_colon_and_short_sentence_split_paragraphs() {
        let lines = vec![
            line("Heading:", 20, 20, 90, 20),
            line("Body line one", 20, 46, 140, 20),
            line("Body line two.", 20, 72, 140, 20),
            line("Another line after short end.", 20, 98, 220, 20),
        ];
        let blocks = group_paragraphs(&lines, &white_image(400, 160), 400, 160);
        assert_eq!(blocks.len(), 3);
        assert_eq!(blocks[0].text, "Heading:");
        assert_eq!(blocks[1].text, "Body line one Body line two.");
        assert_eq!(blocks[2].text, "Another line after short end.");
    }

    #[test]
    fn columns_do_not_join_across_gap() {
        let lines = vec![
            line("left column line", 10, 20, 120, 20),
            line("right column line", 220, 20, 120, 20),
            line("left column next", 10, 46, 120, 20),
            line("right column next", 220, 46, 120, 20),
        ];
        let blocks = group_paragraphs(&lines, &white_image(400, 120), 400, 120);
        assert_eq!(blocks.len(), 2);
        assert_eq!(blocks[0].text, "left column line left column next");
        assert_eq!(blocks[1].text, "right column line right column next");
    }

    #[test]
    fn line_outside_crop_falls_back_to_single_block() {
        let lines = vec![
            line("inside", 10, 10, 60, 20),
            line("outside", -80, 10, 60, 20),
        ];
        let blocks = group_paragraphs(&lines, &white_image(120, 80), 120, 80);
        assert_eq!(blocks.len(), 1);
        assert_eq!(blocks[0].text, "inside outside");
        assert_eq!(blocks[0].bounds, Rect::new(0, 0, 120, 80));
    }

    #[test]
    fn visual_bullet_marker_starts_new_block() {
        let mut image = white_image(200, 120);
        for y in 48..56 {
            for x in 12..20 {
                let p = (y * 200 + x) * 4;
                image[p] = 0;
                image[p + 1] = 0;
                image[p + 2] = 0;
            }
        }
        let lines = vec![
            line("Intro text", 30, 20, 120, 22),
            line("First item text", 30, 46, 120, 22),
            line("Second item text", 30, 72, 120, 22),
        ];
        let blocks = group_paragraphs(&lines, &image, 200, 120);
        assert_eq!(blocks.len(), 2);
        assert_eq!(blocks[0].text, "Intro text");
        assert_eq!(blocks[1].text, "First item text Second item text");
    }

    #[test]
    fn samples_dark_and_light_colors() {
        let w = 100u32;
        let h = 60u32;
        let mut image = white_image(w, h);
        // Dark background on the right half with bright red foreground pixels.
        for y in 0..h {
            for x in 50..w {
                let p = ((y * w + x) * 4) as usize;
                image[p] = 20;
                image[p + 1] = 20;
                image[p + 2] = 20;
            }
        }
        for y in 20..40 {
            for x in 60..80 {
                let p = ((y * w + x) * 4) as usize;
                image[p] = 30;
                image[p + 1] = 40;
                image[p + 2] = 220;
            }
        }
        let region = line("Colored", 60, 20, 20, 20);
        let blocks = group_paragraphs(&[region], &image, w, h);
        assert_eq!(blocks.len(), 1);
        assert_eq!(blocks[0].background_rgba, [20, 20, 20, 255]);
        assert_eq!(blocks[0].foreground_rgba, [220, 40, 30, 255]);
    }

    #[test]
    fn list_marker_and_punctuation_rules() {
        assert!(starts_with_list_marker("- item"));
        assert!(starts_with_list_marker("• bullet"));
        assert!(starts_with_list_marker("12. item"));
        assert!(starts_with_list_marker("（3）项"));
        assert!(starts_with_list_marker("① item"));
        assert!(!starts_with_list_marker("3.14 is pi"));
        assert!(ends_with_heading_colon("Note:"));
        assert!(ends_with_heading_colon("标题："));
        assert!(!ends_with_heading_colon("a: b"));
        assert!(ends_with_sentence_punctuation("Done.)"));
        assert!(ends_with_sentence_punctuation("你好！”"));
        assert!(!ends_with_sentence_punctuation("wait"));
    }
}
