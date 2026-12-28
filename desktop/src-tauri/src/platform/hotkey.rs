//! Schema v1 hotkey conversion between Win32 modifier/VK integers and Tauri shortcut strings.

pub const MOD_ALT: i32 = 1;
pub const MOD_CONTROL: i32 = 2;
pub const MOD_SHIFT: i32 = 4;
pub const MOD_SUPER: i32 = 8;
const MOD_NO_REPEAT: i32 = 0x4000;

fn is_modifier_key(vk: i32) -> bool {
    matches!(vk, 0x10 | 0x11 | 0x12 | 0x5B | 0x5C | 0xA0..=0xA5)
}

fn validate(modifiers: i32, vk: i32) -> Result<i32, String> {
    let mods = modifiers & !MOD_NO_REPEAT;
    // Win-only chords are rejected: the OS owns most of them.
    if mods & (MOD_ALT | MOD_CONTROL | MOD_SHIFT) == 0 {
        return Err("hotkey requires at least one of Alt, Ctrl, or Shift".to_string());
    }
    if vk == 0 {
        return Err("hotkey virtual key is not set".to_string());
    }
    if is_modifier_key(vk) {
        return Err(format!("virtual key 0x{vk:02X} is a modifier key"));
    }
    Ok(mods)
}

/// Key name accepted by Tauri's global-shortcut parser.
fn shortcut_key_name(vk: i32) -> Option<String> {
    if (65..=90).contains(&vk) {
        return Some(((b'A' + (vk - 65) as u8) as char).to_string());
    }
    if (48..=57).contains(&vk) {
        return Some(((b'0' + (vk - 48) as u8) as char).to_string());
    }
    if (112..=135).contains(&vk) {
        return Some(format!("F{}", vk - 111));
    }
    if (0x60..=0x69).contains(&vk) {
        return Some(format!("Num{}", vk - 0x60));
    }
    let name = match vk {
        0x08 => "Backspace",
        0x09 => "Tab",
        0x0D => "Enter",
        0x13 => "Pause",
        0x14 => "CapsLock",
        0x1B => "Esc",
        0x20 => "Space",
        0x21 => "PageUp",
        0x22 => "PageDown",
        0x23 => "End",
        0x24 => "Home",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0x2C => "PrintScreen",
        0x2D => "Insert",
        0x2E => "Delete",
        0x6A => "NumMultiply",
        0x6B => "NumAdd",
        0x6D => "NumSubtract",
        0x6E => "NumDecimal",
        0x6F => "NumDivide",
        0x90 => "NumLock",
        0x91 => "ScrollLock",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        _ => return None,
    };
    Some(name.to_string())
}

/// Mirrors the C# `HotkeyChord.DescribeKey` labels.
fn label_key_name(vk: i32) -> String {
    if vk == 0 {
        return "无".to_string();
    }
    if (65..=90).contains(&vk) {
        return ((b'A' + (vk - 65) as u8) as char).to_string();
    }
    if (48..=57).contains(&vk) {
        return ((b'0' + (vk - 48) as u8) as char).to_string();
    }
    if (0x70..=0x87).contains(&vk) {
        return format!("F{}", vk - 0x6F);
    }
    if (0x60..=0x69).contains(&vk) {
        return format!("Num{}", vk - 0x60);
    }
    let name = match vk {
        0x08 => "Backspace",
        0x09 => "Tab",
        0x0D => "Enter",
        0x13 => "Pause",
        0x14 => "CapsLock",
        0x1B => "Esc",
        0x20 => "Space",
        0x21 => "PgUp",
        0x22 => "PgDn",
        0x23 => "End",
        0x24 => "Home",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0x2C => "PrintScreen",
        0x2D => "Insert",
        0x2E => "Delete",
        0x6A => "Num*",
        0x6B => "Num+",
        0x6D => "Num-",
        0x6E => "Num.",
        0x6F => "Num/",
        0x90 => "NumLock",
        0x91 => "ScrollLock",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        _ => return format!("0x{vk:02X}"),
    };
    name.to_string()
}

/// Converts schema v1 Win32 modifier bits + VK code into a Tauri global-shortcut string.
pub fn to_tauri_shortcut(modifiers: i32, vk: i32) -> Result<String, String> {
    let mods = validate(modifiers, vk)?;
    let key = shortcut_key_name(vk).ok_or_else(|| format!("unsupported virtual key: 0x{vk:02X}"))?;

    let mut parts: Vec<&str> = Vec::new();
    if mods & MOD_CONTROL != 0 {
        parts.push("Ctrl");
    }
    if mods & MOD_ALT != 0 {
        parts.push("Alt");
    }
    if mods & MOD_SHIFT != 0 {
        parts.push("Shift");
    }
    if mods & MOD_SUPER != 0 {
        parts.push("Super");
    }
    Ok(format!("{}+{}", parts.join("+"), key))
}

/// Formats a chord the same way the C# `HotkeyChord.Format()` does (e.g. `Alt+Z`, `Ctrl+Shift+Q`).
pub fn format_hotkey_label(modifiers: i32, vk: i32) -> String {
    let mods = modifiers & !MOD_NO_REPEAT;
    let mut text = String::new();
    if mods & MOD_CONTROL != 0 {
        text.push_str("Ctrl+");
    }
    if mods & MOD_ALT != 0 {
        text.push_str("Alt+");
    }
    if mods & MOD_SHIFT != 0 {
        text.push_str("Shift+");
    }
    if mods & MOD_SUPER != 0 {
        text.push_str("Win+");
    }
    text.push_str(&label_key_name(vk));
    text
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn converts_default_chords() {
        assert_eq!(to_tauri_shortcut(1, 90).unwrap(), "Alt+Z");
        assert_eq!(to_tauri_shortcut(1, 81).unwrap(), "Alt+Q");
        assert_eq!(to_tauri_shortcut(2 | 4, 112).unwrap(), "Ctrl+Shift+F1");
        assert_eq!(to_tauri_shortcut(1 | 2 | 4 | 8, 32).unwrap(), "Ctrl+Alt+Shift+Super+Space");
        assert_eq!(to_tauri_shortcut(2, 0x6A).unwrap(), "Ctrl+NumMultiply");
        assert_eq!(to_tauri_shortcut(2, 0x6E).unwrap(), "Ctrl+NumDecimal");
        assert_eq!(to_tauri_shortcut(MOD_NO_REPEAT | MOD_ALT, 90).unwrap(), "Alt+Z");
    }

    #[test]
    fn rejects_invalid_chords() {
        assert!(to_tauri_shortcut(0, 90).is_err());
        assert!(to_tauri_shortcut(MOD_SUPER, 90).is_err());
        assert!(to_tauri_shortcut(MOD_ALT, 0).is_err());
        assert!(to_tauri_shortcut(MOD_ALT, 0x10).is_err());
        assert!(to_tauri_shortcut(MOD_ALT, 0xA2).is_err());
        assert!(to_tauri_shortcut(MOD_ALT, 999).is_err());
    }

    #[test]
    fn formats_labels_like_csharp() {
        assert_eq!(format_hotkey_label(1, 90), "Alt+Z");
        assert_eq!(format_hotkey_label(2 | 4, 112), "Ctrl+Shift+F1");
        assert_eq!(format_hotkey_label(2, 0x6A), "Ctrl+Num*");
        assert_eq!(format_hotkey_label(1, 0x21), "Alt+PgUp");
        assert_eq!(format_hotkey_label(1, 0xE2), "Alt+0xE2");
        assert_eq!(format_hotkey_label(0, 0), "无");
        assert_eq!(format_hotkey_label(MOD_NO_REPEAT | 2 | 1, 81), "Ctrl+Alt+Q");
    }
}
