use std::path::Path;

#[cfg(windows)]
const RUN_KEY_PATH: &str = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";

#[cfg(windows)]
fn to_wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain(core::iter::once(0)).collect()
}

/// Quotes one argv element using the CommandLineToArgvW rules.
fn quote_arg(value: &str) -> String {
    let mut out = String::with_capacity(value.len() + 2);
    out.push('"');
    let mut backslashes = 0usize;
    for ch in value.chars() {
        match ch {
            '\\' => backslashes += 1,
            '"' => {
                out.extend(core::iter::repeat('\\').take(backslashes * 2 + 1));
                out.push('"');
                backslashes = 0;
            }
            _ => {
                if backslashes > 0 {
                    out.extend(core::iter::repeat('\\').take(backslashes));
                    backslashes = 0;
                }
                out.push(ch);
            }
        }
    }
    if backslashes > 0 {
        out.extend(core::iter::repeat('\\').take(backslashes * 2));
    }
    out.push('"');
    out
}

fn build_command(exe_path: &Path, data_dir: Option<&Path>) -> String {
    let exe = exe_path.to_string_lossy();
    let mut command = quote_arg(&exe);
    if let Some(dir) = data_dir {
        let dir = dir.to_string_lossy();
        if !dir.trim().is_empty() {
            command.push_str(" --data-dir ");
            command.push_str(&quote_arg(&dir));
        }
    }
    command
}

#[cfg(windows)]
pub fn is_run_at_startup(app_name: &str) -> bool {
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::ERROR_SUCCESS;
    use windows::Win32::System::Registry::{
        RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_CURRENT_USER, KEY_QUERY_VALUE,
        REG_SZ,
    };

    if app_name.is_empty() {
        return false;
    }

    let subkey = to_wide(RUN_KEY_PATH);
    let value_name = to_wide(app_name);
    unsafe {
        let mut key = HKEY::default();
        if RegOpenKeyExW(
            HKEY_CURRENT_USER,
            PCWSTR(subkey.as_ptr()),
            None,
            KEY_QUERY_VALUE,
            &mut key,
        ) != ERROR_SUCCESS
        {
            return false;
        }

        let mut value_type = REG_SZ;
        let mut size = 0u32;
        let status = RegQueryValueExW(
            key,
            PCWSTR(value_name.as_ptr()),
            None,
            Some(&mut value_type),
            None,
            Some(&mut size),
        );
        let _ = RegCloseKey(key);
        status == ERROR_SUCCESS && value_type == REG_SZ && size > 0
    }
}

#[cfg(not(windows))]
pub fn is_run_at_startup(_app_name: &str) -> bool {
    false
}

#[cfg(windows)]
pub fn set_run_at_startup(
    app_name: &str,
    exe_path: &Path,
    data_dir: Option<&Path>,
    enabled: bool,
) -> Result<(), String> {
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::{ERROR_FILE_NOT_FOUND, ERROR_SUCCESS};
    use windows::Win32::System::Registry::{
        RegCloseKey, RegCreateKeyW, RegDeleteValueW, RegSetValueExW, HKEY, HKEY_CURRENT_USER,
        REG_SZ,
    };

    if app_name.is_empty() {
        return Err("startup value name must not be empty".to_string());
    }

    let subkey = to_wide(RUN_KEY_PATH);
    let value_name = to_wide(app_name);
    unsafe {
        let mut key = HKEY::default();
        let status = RegCreateKeyW(HKEY_CURRENT_USER, PCWSTR(subkey.as_ptr()), &mut key);
        if status != ERROR_SUCCESS {
            return Err(format!("failed to open Run registry key: {status:?}"));
        }

        let result = if enabled {
            let command = build_command(exe_path, data_dir);
            let wide: Vec<u16> = to_wide(&command);
            let bytes =
                core::slice::from_raw_parts(wide.as_ptr() as *const u8, wide.len() * 2);
            let status =
                RegSetValueExW(key, PCWSTR(value_name.as_ptr()), None, REG_SZ, Some(bytes));
            if status == ERROR_SUCCESS {
                Ok(())
            } else {
                Err(format!("failed to write startup value: {status:?}"))
            }
        } else {
            let status = RegDeleteValueW(key, PCWSTR(value_name.as_ptr()));
            if status == ERROR_SUCCESS || status == ERROR_FILE_NOT_FOUND {
                Ok(())
            } else {
                Err(format!("failed to delete startup value: {status:?}"))
            }
        };
        let _ = RegCloseKey(key);
        result
    }
}

#[cfg(not(windows))]
pub fn set_run_at_startup(
    _app_name: &str,
    _exe_path: &Path,
    _data_dir: Option<&Path>,
    _enabled: bool,
) -> Result<(), String> {
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn quotes_arguments_per_command_line_rules() {
        assert_eq!(quote_arg(r"C:\Apps\ScreenDict.exe"), r#""C:\Apps\ScreenDict.exe""#);
        assert_eq!(quote_arg(r"C:\dir with space"), r#""C:\dir with space""#);
        assert_eq!(quote_arg(r#"say "hi""#), r#""say \"hi\"""#);
        assert_eq!(quote_arg(r"C:\trailing\"), r#""C:\trailing\\""#);
    }

    #[test]
    fn builds_command_with_optional_data_dir() {
        let exe = Path::new(r"C:\Apps\ScreenDict.exe");
        assert_eq!(
            build_command(exe, None),
            r#""C:\Apps\ScreenDict.exe""#
        );
        assert_eq!(
            build_command(exe, Some(Path::new(r"C:\Users\me\AppData\Roaming\ScreenDict"))),
            r#""C:\Apps\ScreenDict.exe" --data-dir "C:\Users\me\AppData\Roaming\ScreenDict""#
        );
        assert_eq!(
            build_command(exe, Some(Path::new(""))),
            r#""C:\Apps\ScreenDict.exe""#
        );
    }

    #[cfg(windows)]
    #[test]
    fn missing_value_is_not_registered() {
        assert!(!is_run_at_startup("ScreenDict-UnitTest-NotPresent-4f1c2a"));
    }
}
