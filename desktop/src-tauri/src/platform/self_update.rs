use std::fs;
use std::path::{Path, PathBuf};
use std::time::Duration;

const WAIT_OLD_PROCESS_MS: u64 = 15_000;
const SWAP_RETRY_ATTEMPTS: u32 = 50;
const SWAP_RETRY_DELAY_MS: u64 = 200;
const ROLLBACK_RETRY_ATTEMPTS: u32 = 10;
const ROLLBACK_RETRY_DELAY_MS: u64 = 100;
const CLEANUP_RETRY_ATTEMPTS: u32 = 24;
const CLEANUP_RETRY_DELAY_MS: u64 = 250;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ApplyUpdateArgs {
    pub pid: u32,
    pub target_exe: PathBuf,
}

#[derive(Debug, Default, PartialEq, Eq)]
pub struct StartupArgs {
    pub apply_update: Option<ApplyUpdateArgs>,
    pub invalid_apply_update: bool,
    pub data_dir: Option<PathBuf>,
    pub updated_from: Option<String>,
}

/// Handles legacy v1.3.10 `--apply-update` handoff. Returns an exit code only for
/// `--apply-update` invocations; normal startup never deletes update artifacts.
pub fn run_startup() -> Option<i32> {
    let parsed = parse_startup_args(
        std::env::args_os()
            .skip(1)
            .map(|arg| arg.to_string_lossy().into_owned()),
    );
    if parsed.invalid_apply_update {
        return Some(2);
    }
    if let Some(apply_update) = &parsed.apply_update {
        return Some(run_apply_update(
            apply_update,
            parsed.data_dir.as_deref(),
            parsed.updated_from.as_deref(),
        ));
    }
    None
}

/// Spawns the deferred update-artifact cleanup only when launched with `--cleanup-update`,
/// which the updater passes after a successful swap and the app invokes after init succeeds.
pub fn maybe_spawn_update_cleanup() {
    if !cleanup_requested(std::env::args_os().skip(1)) {
        return;
    }
    if let Ok(current_exe) = std::env::current_exe() {
        spawn_cleanup(current_exe);
    }
}

fn cleanup_requested<I, S>(args: I) -> bool
where
    I: IntoIterator<Item = S>,
    S: AsRef<std::ffi::OsStr>,
{
    args.into_iter().any(|arg| {
        arg.as_ref()
            .to_string_lossy()
            .eq_ignore_ascii_case("--cleanup-update")
    })
}

pub fn parse_startup_args<I>(args: I) -> StartupArgs
where
    I: IntoIterator<Item = String>,
{
    let argv: Vec<String> = args.into_iter().collect();
    let mut parsed = StartupArgs::default();
    let mut i = 0;
    while i < argv.len() {
        let raw = &argv[i];
        let lower = raw.to_ascii_lowercase();
        match lower.as_str() {
            "--data-dir" => {
                if let Some(value) = next_value(&argv, &mut i) {
                    if !value.is_empty() {
                        parsed.data_dir = Some(PathBuf::from(value));
                    }
                }
            }
            "--updated-from" => {
                parsed.updated_from =
                    next_value(&argv, &mut i).filter(|value| !value.trim().is_empty());
            }
            "--apply-update" => {
                let pid = next_value(&argv, &mut i)
                    .and_then(|text| text.trim().parse::<i32>().ok())
                    .filter(|pid| *pid > 0);
                let target = next_value(&argv, &mut i).filter(|path| !path.is_empty());
                match (pid, target) {
                    (Some(pid), Some(target)) => {
                        parsed.apply_update = Some(ApplyUpdateArgs {
                            pid: pid as u32,
                            target_exe: PathBuf::from(target),
                        });
                        parsed.invalid_apply_update = false;
                    }
                    _ => {
                        parsed.apply_update = None;
                        parsed.invalid_apply_update = true;
                    }
                }
            }
            // Cleanup is gated separately in maybe_spawn_update_cleanup().
            "--cleanup-update" => {}
            _ => {
                if lower.starts_with("--data-dir=") {
                    let value = &raw["--data-dir=".len()..];
                    if !value.is_empty() {
                        parsed.data_dir = Some(PathBuf::from(value));
                    }
                }
            }
        }
        i += 1;
    }
    parsed
}

fn next_value(argv: &[String], index: &mut usize) -> Option<String> {
    if *index + 1 >= argv.len() {
        return None;
    }
    *index += 1;
    Some(argv[*index].clone())
}

/// Ensures `--apply-update` can only overwrite `target_exe` from its own adjacent
/// `<exe_without_ext>.update.exe` helper.
pub fn is_valid_apply_target(current_exe: &Path, target_exe: &Path) -> bool {
    let Some(target) = normalized_absolute(target_exe) else {
        return false;
    };
    let Some(current_key) = normalize_path_key(current_exe) else {
        return false;
    };
    let Some(target_key) = normalize_path_key(&target) else {
        return false;
    };
    if !target_key.ends_with(".exe") {
        return false;
    }
    let Some(expected_staged_key) = normalize_path_key(&get_staged_path(&target)) else {
        return false;
    };
    current_key == expected_staged_key
}

fn normalized_absolute(path: &Path) -> Option<PathBuf> {
    if path.as_os_str().is_empty() || !path.is_absolute() {
        return None;
    }
    std::path::absolute(path).ok()
}

fn normalize_path_key(path: &Path) -> Option<String> {
    let absolute = normalized_absolute(path)?;
    let mut text = absolute.to_string_lossy().into_owned();
    #[cfg(windows)]
    {
        const VERBATIM_UNC_PREFIX: &str = r"\\?\UNC\";
        const VERBATIM_PREFIX: &str = r"\\?\";
        if text
            .get(..VERBATIM_UNC_PREFIX.len())
            .is_some_and(|prefix| prefix.eq_ignore_ascii_case(VERBATIM_UNC_PREFIX))
        {
            text = format!("\\\\{}", &text[VERBATIM_UNC_PREFIX.len()..]);
        } else if text
            .get(..VERBATIM_PREFIX.len())
            .is_some_and(|prefix| prefix.eq_ignore_ascii_case(VERBATIM_PREFIX))
        {
            text = text[VERBATIM_PREFIX.len()..].to_string();
        }
    }
    Some(text.to_ascii_lowercase())
}

pub fn get_staged_path(target_exe: &Path) -> PathBuf {
    let text = target_exe.to_string_lossy();
    if text.to_ascii_lowercase().ends_with(".exe") {
        PathBuf::from(format!("{}.update.exe", &text[..text.len() - 4]))
    } else {
        PathBuf::from(format!("{text}.update.exe"))
    }
}

pub fn get_backup_path(target_exe: &Path) -> PathBuf {
    PathBuf::from(format!("{}.bak", target_exe.to_string_lossy()))
}

fn stage_write_error(error: &std::io::Error) -> String {
    format!("写入更新文件失败，请检查安装目录写入权限后重试: {error}")
}

/// Writes verified update bytes to the adjacent `.update.exe` path and flushes them to disk.
/// The partial staged file is removed if writing fails.
pub fn stage_update_exe(target_exe: &Path, bytes: &[u8]) -> Result<PathBuf, String> {
    use std::io::Write;

    let staged = get_staged_path(target_exe);
    let mut file = fs::File::create(&staged).map_err(|error| stage_write_error(&error))?;
    if let Err(error) = file.write_all(bytes).and_then(|_| file.sync_all()) {
        drop(file);
        let _ = fs::remove_file(&staged);
        return Err(stage_write_error(&error));
    }
    Ok(staged)
}

fn build_apply_update_command(
    staged_exe: &Path,
    target_exe: &Path,
    pid: u32,
    data_dir: Option<&Path>,
) -> std::process::Command {
    let mut command = std::process::Command::new(staged_exe);
    command
        .arg("--apply-update")
        .arg(pid.to_string())
        .arg(target_exe);
    if let Some(dir) = data_dir {
        command.arg("--data-dir").arg(dir);
    }
    command.arg("--updated-from").arg(env!("CARGO_PKG_VERSION"));
    if let Some(parent) = staged_exe.parent() {
        command.current_dir(parent);
    }
    command
}

/// Launches the staged updater and removes the staged file when spawning fails.
pub fn launch_staged_update(
    staged_exe: &Path,
    target_exe: &Path,
    pid: u32,
    data_dir: Option<&Path>,
) -> Result<(), String> {
    match build_apply_update_command(staged_exe, target_exe, pid, data_dir).spawn() {
        Ok(_) => Ok(()),
        Err(error) => {
            let _ = fs::remove_file(staged_exe);
            Err(format!(
                "启动更新程序失败，请检查安装目录写入权限后重试: {error}"
            ))
        }
    }
}

#[cfg(windows)]
fn show_update_error_dialog(message: &str) {
    use windows::core::PCWSTR;
    use windows::Win32::UI::WindowsAndMessaging::{
        MessageBoxW, MB_ICONERROR, MB_OK, MB_SETFOREGROUND,
    };

    let title: Vec<u16> = "ScreenDict 更新".encode_utf16().chain(Some(0)).collect();
    let body: Vec<u16> = message.encode_utf16().chain(Some(0)).collect();
    unsafe {
        let _ = MessageBoxW(
            None,
            PCWSTR(body.as_ptr()),
            PCWSTR(title.as_ptr()),
            MB_OK | MB_ICONERROR | MB_SETFOREGROUND,
        );
    }
}

#[cfg(not(windows))]
fn show_update_error_dialog(message: &str) {
    eprintln!("ScreenDict update failed: {message}");
}

fn run_apply_update(
    apply: &ApplyUpdateArgs,
    data_dir: Option<&Path>,
    updated_from: Option<&str>,
) -> i32 {
    let Ok(current_exe) = std::env::current_exe() else {
        return 2;
    };
    if !is_valid_apply_target(&current_exe, &apply.target_exe) {
        return 2;
    }
    let Ok(target_exe) = std::path::absolute(&apply.target_exe) else {
        return 2;
    };

    if let Err(error) = wait_for_old_process(apply.pid, &target_exe, WAIT_OLD_PROCESS_MS) {
        eprintln!("self-update aborted: {error}");
        show_update_error_dialog(&format!(
            "自动更新中止：旧版本进程未能在 {} 秒内退出。\n请手动关闭 ScreenDict 后重新检查更新。\n详细信息：{error}",
            WAIT_OLD_PROCESS_MS / 1000
        ));
        return 1;
    }

    match swap_and_launch(
        &current_exe,
        &target_exe,
        data_dir,
        updated_from,
        SWAP_RETRY_ATTEMPTS,
        SWAP_RETRY_DELAY_MS,
        launch_target,
    ) {
        Ok(()) => 0,
        Err(message) => {
            show_update_error_dialog(&message);
            1
        }
    }
}

fn swap_and_launch<F>(
    staged_exe: &Path,
    target_exe: &Path,
    data_dir: Option<&Path>,
    updated_from: Option<&str>,
    retry_attempts: u32,
    retry_delay_ms: u64,
    launch: F,
) -> Result<(), String>
where
    F: Fn(&Path, Option<&Path>, Option<&str>, bool) -> bool,
{
    let parent = target_exe
        .parent()
        .map(|path| path.display().to_string())
        .unwrap_or_default();

    if let Err(error) = try_swap_files(staged_exe, target_exe, retry_attempts, retry_delay_ms) {
        eprintln!("self-update swap failed: {error}");
        let relaunched = error.rollback_ok
            && target_exe.is_file()
            && launch(target_exe, data_dir, None, true);
        return Err(if relaunched {
            format!(
                "自动更新替换文件失败，已保留原版本并重新启动。\n安装目录：{parent}\n原因：{}",
                error.message
            )
        } else if error.rollback_ok && target_exe.is_file() {
            format!(
                "自动更新替换文件失败，已保留原版本，但重新启动失败，请手动启动 ScreenDict。\n安装目录：{parent}\n原因：{}",
                error.message
            )
        } else {
            format!(
                "自动更新替换文件失败，且未能恢复原版本，请前往 GitHub 发布页手动下载覆盖安装。\n安装目录：{parent}\n原因：{}",
                error.message
            )
        });
    }

    if launch(target_exe, data_dir, updated_from, true) {
        return Ok(());
    }

    eprintln!("self-update launch failed after swap; rolling back");
    let backup_path = get_backup_path(target_exe);
    let rollback_ok = if backup_path.is_file() {
        restore_backup_to_target(
            target_exe,
            &backup_path,
            ROLLBACK_RETRY_ATTEMPTS,
            ROLLBACK_RETRY_DELAY_MS,
        )
    } else {
        let _ = fs::remove_file(target_exe);
        false
    };
    if rollback_ok && target_exe.is_file() {
        let relaunched = launch(target_exe, data_dir, None, true);
        return Err(if relaunched {
            format!(
                "自动更新启动新版本失败，已恢复原版本并重新启动。\n安装目录：{parent}"
            )
        } else {
            format!(
                "自动更新启动新版本失败，已恢复原版本，但重新启动失败，请手动启动 ScreenDict。\n安装目录：{parent}"
            )
        });
    }
    let backup_hint = if backup_path.is_file() {
        format!("旧版本备份位于：{}", backup_path.display())
    } else {
        "未找到旧版本备份，请前往 GitHub 发布页手动下载安装。".to_string()
    };
    Err(format!(
        "自动更新启动新版本失败，且自动回滚失败。\n安装目录：{parent}\n{backup_hint}"
    ))
}

fn build_launch_command(
    target_exe: &Path,
    data_dir: Option<&Path>,
    updated_from: Option<&str>,
    cleanup_update: bool,
) -> std::process::Command {
    let mut command = std::process::Command::new(target_exe);
    if let Some(dir) = data_dir {
        command.arg("--data-dir").arg(dir);
    }
    if let Some(version) = updated_from.filter(|value| !value.trim().is_empty()) {
        command.arg("--updated-from").arg(version);
    }
    if cleanup_update {
        command.arg("--cleanup-update");
    }
    if let Some(parent) = target_exe.parent() {
        command.current_dir(parent);
    }
    command
}

fn launch_target(
    target_exe: &Path,
    data_dir: Option<&Path>,
    updated_from: Option<&str>,
    cleanup_update: bool,
) -> bool {
    build_launch_command(target_exe, data_dir, updated_from, cleanup_update)
        .spawn()
        .is_ok()
}

#[cfg(windows)]
fn wait_for_old_process(pid: u32, target_exe: &Path, timeout_ms: u64) -> Result<(), String> {
    use windows::Win32::Foundation::{CloseHandle, WAIT_OBJECT_0, WAIT_TIMEOUT};
    use windows::Win32::System::Threading::{
        OpenProcess, QueryFullProcessImageNameW, WaitForSingleObject, PROCESS_NAME_WIN32,
        PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE,
    };

    if pid == 0 {
        return Ok(());
    }
    let Some(expected_key) = normalize_path_key(target_exe) else {
        return Ok(());
    };
    unsafe {
        let Ok(handle) = OpenProcess(
            PROCESS_SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            pid,
        ) else {
            return Ok(());
        };
        let mut buffer = [0u16; 1024];
        let mut len = buffer.len() as u32;
        let matches = QueryFullProcessImageNameW(
            handle,
            PROCESS_NAME_WIN32,
            windows::core::PWSTR(buffer.as_mut_ptr()),
            &mut len,
        )
        .is_ok()
            && normalize_path_key(Path::new(&String::from_utf16_lossy(
                &buffer[..len as usize],
            )))
            .is_some_and(|key| key == expected_key);
        if !matches {
            let _ = CloseHandle(handle);
            return Ok(());
        }
        let wait = WaitForSingleObject(handle, timeout_ms as u32);
        let _ = CloseHandle(handle);
        if wait == WAIT_OBJECT_0 {
            Ok(())
        } else if wait == WAIT_TIMEOUT {
            Err(format!(
                "old process {pid} is still running after waiting {timeout_ms} ms"
            ))
        } else {
            Err(format!(
                "failed to wait for old process {pid}: WaitForSingleObject returned {}",
                wait.0
            ))
        }
    }
}

#[cfg(not(windows))]
fn wait_for_old_process(pid: u32, target_exe: &Path, timeout_ms: u64) -> Result<(), String> {
    let _ = (pid, target_exe, timeout_ms);
    Ok(())
}

#[derive(Debug)]
pub struct SwapError {
    pub message: String,
    pub rollback_ok: bool,
}

impl std::fmt::Display for SwapError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(
            f,
            "{} (rollback {})",
            self.message,
            if self.rollback_ok { "ok" } else { "failed" }
        )
    }
}

fn get_temp_new_path(target_exe: &Path) -> PathBuf {
    PathBuf::from(format!(
        "{}.{}.new",
        target_exe.to_string_lossy(),
        std::process::id()
    ))
}

fn restore_backup_to_target(
    target_exe: &Path,
    backup_path: &Path,
    retry_attempts: u32,
    retry_delay_ms: u64,
) -> bool {
    if !backup_path.is_file() {
        return false;
    }
    let attempts = retry_attempts.max(1);
    for attempt in 0..attempts {
        let _ = fs::remove_file(target_exe);
        if fs::rename(backup_path, target_exe).is_ok() {
            return target_exe.is_file();
        }
        if attempt + 1 < attempts && retry_delay_ms > 0 {
            std::thread::sleep(Duration::from_millis(retry_delay_ms));
        }
    }
    false
}

fn swap_failure(
    target_exe: &Path,
    backup_path: &Path,
    moved_to_backup: bool,
    message: String,
) -> SwapError {
    let needs_restore = moved_to_backup || (!target_exe.exists() && backup_path.is_file());
    let rollback_ok = if needs_restore {
        restore_backup_to_target(
            target_exe,
            backup_path,
            ROLLBACK_RETRY_ATTEMPTS,
            ROLLBACK_RETRY_DELAY_MS,
        )
    } else {
        target_exe.is_file()
    };
    SwapError {
        message,
        rollback_ok,
    }
}

/// Copies `staged_exe` to a same-directory temp file, moves `target_exe` to `target_exe.bak`,
/// then commits the staged copy and rolls back on failure.
pub fn try_swap_files(
    staged_exe: &Path,
    target_exe: &Path,
    retry_attempts: u32,
    retry_delay_ms: u64,
) -> Result<(), SwapError> {
    let backup_path = get_backup_path(target_exe);
    let temp_new = get_temp_new_path(target_exe);

    if let Err(error) = fs::copy(staged_exe, &temp_new) {
        let _ = fs::remove_file(&temp_new);
        return Err(swap_failure(
            target_exe,
            &backup_path,
            false,
            format!("failed to stage update copy: {error}"),
        ));
    }

    let mut moved_to_backup = false;
    let mut last_move_error: Option<std::io::Error> = None;
    let attempts = retry_attempts.max(1);
    for attempt in 0..attempts {
        if target_exe.exists() {
            let _ = fs::remove_file(&backup_path);
            match fs::rename(target_exe, &backup_path) {
                Ok(()) => {
                    moved_to_backup = true;
                    last_move_error = None;
                    break;
                }
                Err(error) => {
                    last_move_error = Some(error);
                    if attempt + 1 < attempts && retry_delay_ms > 0 {
                        std::thread::sleep(Duration::from_millis(retry_delay_ms));
                    }
                }
            }
        } else {
            last_move_error = None;
            break;
        }
    }

    if let Some(error) = last_move_error {
        let _ = fs::remove_file(&temp_new);
        return Err(swap_failure(
            target_exe,
            &backup_path,
            moved_to_backup,
            format!("failed to move target executable to backup: {error}"),
        ));
    }

    if let Err(error) = fs::rename(&temp_new, target_exe) {
        let _ = fs::remove_file(&temp_new);
        return Err(swap_failure(
            target_exe,
            &backup_path,
            moved_to_backup,
            format!("failed to move staged executable into place: {error}"),
        ));
    }
    Ok(())
}

fn try_delete_if_exists(path: &Path) -> bool {
    if path.as_os_str().is_empty() || !path.is_file() {
        return false;
    }
    match fs::remove_file(path) {
        Ok(()) => false,
        Err(_) => path.is_file(),
    }
}

/// Attempts one cleanup pass over adjacent `.update.exe` and `.bak` artifacts. Returns true when
/// an artifact is still present and a retry may succeed.
pub fn cleanup_artifacts_once(current_exe: &Path) -> bool {
    let Ok(full) = std::path::absolute(current_exe) else {
        return false;
    };
    let staged_left = try_delete_if_exists(&get_staged_path(&full));
    let backup_left = try_delete_if_exists(&get_backup_path(&full));
    staged_left || backup_left
}

pub fn cleanup_artifacts_with_retry(
    current_exe: &Path,
    retry_attempts: u32,
    retry_delay_ms: u64,
) {
    for attempt in 0..retry_attempts {
        if !cleanup_artifacts_once(current_exe) {
            return;
        }
        if attempt + 1 < retry_attempts {
            std::thread::sleep(Duration::from_millis(retry_delay_ms));
        }
    }
}

fn spawn_cleanup(current_exe: PathBuf) {
    let _ = std::thread::Builder::new()
        .name("screendict-update-cleanup".to_string())
        .spawn(move || {
            cleanup_artifacts_with_retry(
                &current_exe,
                CLEANUP_RETRY_ATTEMPTS,
                CLEANUP_RETRY_DELAY_MS,
            );
        });
}

#[cfg(test)]
mod tests {
    use super::*;

    fn args(values: &[&str]) -> Vec<String> {
        values.iter().map(|value| value.to_string()).collect()
    }

    #[test]
    fn parses_legacy_apply_update_invocation() {
        let parsed = parse_startup_args(args(&[
            "--apply-update",
            "4242",
            r"C:\Apps\ScreenDict.exe",
            "--data-dir",
            r"C:\Users\me\AppData\ScreenDict",
            "--updated-from",
            "1.3.10",
        ]));

        assert!(!parsed.invalid_apply_update);
        assert_eq!(
            parsed.apply_update,
            Some(ApplyUpdateArgs {
                pid: 4242,
                target_exe: PathBuf::from(r"C:\Apps\ScreenDict.exe"),
            })
        );
        assert_eq!(
            parsed.data_dir,
            Some(PathBuf::from(r"C:\Users\me\AppData\ScreenDict"))
        );
        assert_eq!(parsed.updated_from.as_deref(), Some("1.3.10"));
    }

    #[test]
    fn parses_case_insensitive_flags_and_ignores_cleanup_flag() {
        let parsed = parse_startup_args(args(&[
            "--DATA-DIR=C:\\Data",
            "--CLEANUP-UPDATE",
            "--Updated-From",
            "1.3.10",
            "--Apply-Update",
            "7",
            r"C:\Apps\ScreenDict.exe",
        ]));

        assert!(!parsed.invalid_apply_update);
        assert_eq!(parsed.apply_update.as_ref().map(|a| a.pid), Some(7));
        assert_eq!(parsed.data_dir, Some(PathBuf::from(r"C:\Data")));
        assert_eq!(parsed.updated_from.as_deref(), Some("1.3.10"));
    }

    #[test]
    fn cleanup_requires_explicit_flag() {
        assert!(!cleanup_requested(args(&[])));
        assert!(!cleanup_requested(args(&[
            "--data-dir",
            r"C:\Data",
            "--updated-from",
            "1.3.10",
        ])));
        assert!(cleanup_requested(args(&["--cleanup-update"])));
        assert!(cleanup_requested(args(&["--CLEANUP-UPDATE"])));
    }

    #[test]
    fn launch_command_forwards_data_dir_updated_from_and_cleanup_flag() {
        let target = Path::new(r"C:\Apps\ScreenDict.exe");
        let command = build_launch_command(
            target,
            Some(Path::new(r"C:\Data")),
            Some("1.3.10"),
            true,
        );
        let command_args: Vec<String> = command
            .get_args()
            .map(|arg| arg.to_string_lossy().into_owned())
            .collect();
        assert_eq!(
            command_args,
            vec![
                "--data-dir",
                r"C:\Data",
                "--updated-from",
                "1.3.10",
                "--cleanup-update",
            ]
        );

        let rollback_command = build_launch_command(
            target,
            Some(Path::new(r"C:\Data")),
            None,
            false,
        );
        let rollback_args: Vec<String> = rollback_command
            .get_args()
            .map(|arg| arg.to_string_lossy().into_owned())
            .collect();
        assert_eq!(rollback_args, vec!["--data-dir", r"C:\Data"]);
    }

    #[test]
    fn ignores_missing_or_empty_values() {
        assert_eq!(
            parse_startup_args(args(&["--data-dir"])),
            StartupArgs::default()
        );

        let parsed = parse_startup_args(args(&["--data-dir", "", "--data-dir="]));
        assert!(parsed.data_dir.is_none());
        assert!(parsed.updated_from.is_none());

        let parsed = parse_startup_args(args(&["--updated-from", "  "]));
        assert!(parsed.updated_from.is_none());
        assert!(!parsed.invalid_apply_update);
    }

    #[test]
    fn rejects_malformed_apply_update_requests() {
        let target = r"C:\Apps\ScreenDict.exe";
        for bad in [
            vec!["--apply-update"],
            vec!["--apply-update", "123"],
            vec!["--apply-update", "abc", target],
            vec!["--apply-update", "0", target],
            vec!["--apply-update", "-3", target],
            vec!["--apply-update", "123", ""],
            vec!["--apply-update", "2147483648", target],
        ] {
            let parsed = parse_startup_args(args(&bad));
            assert!(parsed.apply_update.is_none(), "args={bad:?}");
            assert!(parsed.invalid_apply_update, "args={bad:?}");
        }
    }

    #[test]
    fn no_apply_update_leaves_clean_parse() {
        let parsed = parse_startup_args(args(&[
            "--ready-event",
            "ready",
            "--data-dir",
            r"C:\Data",
        ]));
        assert_eq!(parsed.apply_update, None);
        assert!(!parsed.invalid_apply_update);
        assert_eq!(parsed.data_dir, Some(PathBuf::from(r"C:\Data")));
    }

    #[test]
    fn apply_target_accepts_only_adjacent_staged_binary() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = get_staged_path(&target);

        assert!(is_valid_apply_target(&staged, &target));
    }

    #[test]
    fn apply_target_comparison_is_case_insensitive() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = get_staged_path(&target);
        let upper_target = PathBuf::from(target.to_string_lossy().to_ascii_uppercase());
        let upper_staged = PathBuf::from(staged.to_string_lossy().to_ascii_uppercase());

        assert!(is_valid_apply_target(&upper_staged, &upper_target));
        assert!(is_valid_apply_target(&staged, &upper_target));
    }

    #[test]
    fn apply_target_rejects_arbitrary_or_malformed_paths() {
        let dir = tempfile::tempdir().unwrap();
        let other_dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = get_staged_path(&target);

        assert!(!is_valid_apply_target(
            &other_dir.path().join("ScreenDict.update.exe"),
            &target
        ));
        assert!(!is_valid_apply_target(
            &dir.path().join("Other.update.exe"),
            &target
        ));
        let non_exe = dir.path().join("ScreenDict");
        assert!(!is_valid_apply_target(
            &get_staged_path(&non_exe),
            &non_exe
        ));
        assert!(!is_valid_apply_target(
            Path::new("ScreenDict.update.exe"),
            Path::new("ScreenDict.exe")
        ));
        assert!(!is_valid_apply_target(Path::new(""), Path::new("")));
        assert!(!is_valid_apply_target(&staged, Path::new("")));
        assert!(!is_valid_apply_target(
            &staged,
            &dir.path().join("Other.exe")
        ));
        assert!(!is_valid_apply_target(&target, &target));
        assert!(!is_valid_apply_target(&staged, &staged));
    }

    #[cfg(windows)]
    #[test]
    fn apply_target_normalizes_dot_segments() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = get_staged_path(&target);
        let via_parent = dir
            .path()
            .join("nonexistent-subdir")
            .join("..")
            .join("ScreenDict.exe");

        assert!(is_valid_apply_target(&staged, &via_parent));
    }

    #[cfg(windows)]
    #[test]
    fn apply_target_normalizes_verbatim_drive_paths() {
        let target = Path::new(r"C:\Apps\ScreenDict.exe");
        let verbatim_target = Path::new(r"\\?\C:\Apps\ScreenDict.exe");
        let verbatim_staged = Path::new(r"\\?\C:\Apps\ScreenDict.update.exe");

        assert!(is_valid_apply_target(verbatim_staged, target));
        assert!(is_valid_apply_target(
            Path::new(r"C:\Apps\ScreenDict.update.exe"),
            verbatim_target
        ));
        assert!(!is_valid_apply_target(
            Path::new(r"\\?\C:\Other\ScreenDict.update.exe"),
            target
        ));
    }

    #[cfg(windows)]
    #[test]
    fn apply_target_normalizes_verbatim_unc_paths() {
        let target = Path::new(r"\\server\share\Apps\ScreenDict.exe");
        let verbatim_target = Path::new(r"\\?\UNC\server\share\Apps\ScreenDict.exe");
        let verbatim_staged = Path::new(r"\\?\UNC\server\share\Apps\ScreenDict.update.exe");

        assert!(is_valid_apply_target(verbatim_staged, target));
        assert!(is_valid_apply_target(
            Path::new(r"\\server\share\Apps\ScreenDict.update.exe"),
            verbatim_target
        ));
        assert!(!is_valid_apply_target(
            Path::new(r"\\?\UNC\server\share\Other\ScreenDict.update.exe"),
            target
        ));
    }

    #[test]
    fn stage_update_writes_adjacent_staged_exe_and_cleans_up_on_failure() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");

        let staged = stage_update_exe(&target, b"new-binary").unwrap();
        assert_eq!(staged, get_staged_path(&target));
        assert_eq!(fs::read(&staged).unwrap(), b"new-binary");

        let missing_dir_target = dir.path().join("missing").join("ScreenDict.exe");
        let error = stage_update_exe(&missing_dir_target, b"new").unwrap_err();
        assert!(error.contains("写入更新文件失败"));
        assert!(!get_staged_path(&missing_dir_target).exists());
    }

    #[test]
    fn apply_update_command_forwards_exact_args() {
        let staged = Path::new(r"C:\Apps\ScreenDict.update.exe");
        let target = Path::new(r"C:\Apps\ScreenDict.exe");

        let command =
            build_apply_update_command(staged, target, 4242, Some(Path::new(r"C:\Data")));
        assert_eq!(command.get_program(), staged.as_os_str());
        let command_args: Vec<String> = command
            .get_args()
            .map(|arg| arg.to_string_lossy().into_owned())
            .collect();
        assert_eq!(
            command_args,
            vec![
                "--apply-update",
                "4242",
                r"C:\Apps\ScreenDict.exe",
                "--data-dir",
                r"C:\Data",
                "--updated-from",
                env!("CARGO_PKG_VERSION"),
            ]
        );

        let without_data = build_apply_update_command(staged, target, 7, None);
        let args: Vec<String> = without_data
            .get_args()
            .map(|arg| arg.to_string_lossy().into_owned())
            .collect();
        assert_eq!(
            args,
            vec![
                "--apply-update",
                "7",
                r"C:\Apps\ScreenDict.exe",
                "--updated-from",
                env!("CARGO_PKG_VERSION"),
            ]
        );
    }

    #[test]
    fn launch_failure_removes_staged_file() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = stage_update_exe(&target, b"not an executable").unwrap();

        let error = launch_staged_update(&staged, &target, std::process::id(), None).unwrap_err();
        assert!(error.contains("启动更新程序失败"));
        assert!(!staged.exists());
    }

    #[test]
    fn staged_and_backup_paths_follow_legacy_naming() {
        assert_eq!(
            get_staged_path(Path::new(r"C:\Apps\ScreenDict.exe")),
            PathBuf::from(r"C:\Apps\ScreenDict.update.exe")
        );
        assert_eq!(
            get_staged_path(Path::new(r"C:\Apps\My.App.EXE")),
            PathBuf::from(r"C:\Apps\My.App.update.exe")
        );
        assert_eq!(
            get_staged_path(Path::new(r"C:\Apps\ScreenDict")),
            PathBuf::from(r"C:\Apps\ScreenDict.update.exe")
        );
        assert_eq!(
            get_backup_path(Path::new(r"C:\Apps\ScreenDict.exe")),
            PathBuf::from(r"C:\Apps\ScreenDict.exe.bak")
        );
        assert_eq!(
            get_backup_path(Path::new(r"C:\Apps\My.App.EXE")),
            PathBuf::from(r"C:\Apps\My.App.EXE.bak")
        );
    }

    #[test]
    fn swap_moves_target_to_backup_and_copies_staged() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = dir.path().join("ScreenDict.update.exe");
        let backup = get_backup_path(&target);
        fs::write(&target, b"old").unwrap();
        fs::write(&staged, b"new").unwrap();
        fs::write(&backup, b"stale").unwrap();

        try_swap_files(&staged, &target, 2, 0).unwrap();

        assert_eq!(fs::read(&target).unwrap(), b"new");
        assert_eq!(fs::read(&backup).unwrap(), b"old");
        assert_eq!(fs::read(&staged).unwrap(), b"new");
    }

    #[test]
    fn swap_copies_staged_when_target_is_absent() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = dir.path().join("ScreenDict.update.exe");
        let backup = get_backup_path(&target);
        fs::write(&staged, b"new").unwrap();

        try_swap_files(&staged, &target, 1, 0).unwrap();

        assert_eq!(fs::read(&target).unwrap(), b"new");
        assert!(!backup.exists());
    }

    #[test]
    fn swap_rolls_back_target_when_copy_fails() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = dir.path().join("ScreenDict.update.exe");
        let backup = get_backup_path(&target);
        fs::write(&target, b"old").unwrap();

        let error = try_swap_files(&staged, &target, 2, 0).unwrap_err();

        assert!(error.rollback_ok);
        assert_eq!(fs::read(&target).unwrap(), b"old");
        assert!(!backup.exists());
    }

    #[test]
    fn swap_rolls_back_when_staged_is_not_a_file() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = dir.path().join("ScreenDict.update.exe");
        fs::write(&target, b"old").unwrap();
        fs::create_dir(&staged).unwrap();

        let error = try_swap_files(&staged, &target, 1, 0).unwrap_err();
        assert!(error.rollback_ok);
        assert_eq!(fs::read(&target).unwrap(), b"old");
        assert!(staged.is_dir());
    }

    #[test]
    fn swap_restores_existing_backup_when_target_is_missing_and_copy_fails() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = dir.path().join("ScreenDict.update.exe");
        let backup = get_backup_path(&target);
        fs::write(&backup, b"old-backup").unwrap();

        let error = try_swap_files(&staged, &target, 1, 0).unwrap_err();

        assert!(error.rollback_ok);
        assert_eq!(fs::read(&target).unwrap(), b"old-backup");
        assert!(!backup.exists());
        assert!(!get_temp_new_path(&target).exists());
    }

    #[test]
    fn swap_reports_rollback_failure_explicitly() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = dir.path().join("ScreenDict.update.exe");
        let backup = get_backup_path(&target);
        fs::write(&staged, b"new").unwrap();
        fs::create_dir(&target).unwrap();
        fs::write(target.join("occupied"), b"block").unwrap();
        fs::create_dir(&backup).unwrap();
        fs::write(backup.join("occupied"), b"old").unwrap();

        let error = try_swap_files(&staged, &target, 1, 0).unwrap_err();

        assert!(!error.rollback_ok);
        assert_eq!(fs::read(backup.join("occupied")).unwrap(), b"old");
        assert!(!get_temp_new_path(&target).exists());
    }

    #[test]
    fn restore_backup_reports_failure_while_target_is_blocked() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let backup = get_backup_path(&target);
        fs::write(&backup, b"old").unwrap();
        fs::create_dir(&target).unwrap();
        fs::write(target.join("busy"), b"block").unwrap();

        assert!(!restore_backup_to_target(&target, &backup, 2, 0));
        assert_eq!(fs::read(&backup).unwrap(), b"old");
    }

    #[test]
    fn launch_failure_after_swap_rolls_back_and_relaunches_old_binary() {
        use std::cell::RefCell;

        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = dir.path().join("ScreenDict.update.exe");
        let backup = get_backup_path(&target);
        fs::write(&target, b"old").unwrap();
        fs::write(&staged, b"new").unwrap();

        let launches = RefCell::new(Vec::<(PathBuf, Vec<u8>, Option<PathBuf>, Option<String>, bool)>::new());
        let error = swap_and_launch(
            &staged,
            &target,
            Some(Path::new(r"C:\Data")),
            Some("1.3.10"),
            1,
            0,
            |exe, data_dir, updated_from, cleanup_update| {
                let content = fs::read(exe).unwrap_or_default();
                launches.borrow_mut().push((
                    exe.to_path_buf(),
                    content.clone(),
                    data_dir.map(Path::to_path_buf),
                    updated_from.map(str::to_string),
                    cleanup_update,
                ));
                content == b"old"
            },
        )
        .unwrap_err();

        assert!(error.contains("已恢复原版本并重新启动"), "{error}");
        assert_eq!(fs::read(&target).unwrap(), b"old");
        assert!(!backup.exists());
        let launches = launches.into_inner();
        assert_eq!(launches.len(), 2);
        assert_eq!(launches[0].1, b"new");
        assert_eq!(launches[0].2, Some(PathBuf::from(r"C:\Data")));
        assert_eq!(launches[0].3.as_deref(), Some("1.3.10"));
        assert!(launches[0].4);
        assert_eq!(launches[1].1, b"old");
        assert_eq!(launches[1].2, Some(PathBuf::from(r"C:\Data")));
        assert_eq!(launches[1].3, None);
        assert!(launches[1].4);
    }

    #[test]
    fn swap_failure_returns_error_and_relaunches_old_binary_with_cleanup() {
        use std::cell::RefCell;

        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = dir.path().join("ScreenDict.update.exe");
        fs::write(&target, b"old").unwrap();

        let launches = RefCell::new(Vec::<(PathBuf, bool)>::new());
        let error = swap_and_launch(
            &staged,
            &target,
            None,
            None,
            1,
            0,
            |exe, _, _, cleanup_update| {
                launches.borrow_mut().push((exe.to_path_buf(), cleanup_update));
                true
            },
        )
        .unwrap_err();

        assert!(error.contains("已保留原版本并重新启动"), "{error}");
        assert_eq!(fs::read(&target).unwrap(), b"old");
        let launches = launches.into_inner();
        assert_eq!(launches.len(), 1);
        assert_eq!(launches[0].0, target);
        assert!(launches[0].1);
    }

    #[test]
    fn successful_launch_keeps_backup_for_deferred_cleanup() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let staged = dir.path().join("ScreenDict.update.exe");
        let backup = get_backup_path(&target);
        fs::write(&target, b"old").unwrap();
        fs::write(&staged, b"new").unwrap();

        let result = swap_and_launch(
            &staged,
            &target,
            None,
            Some("1.3.10"),
            1,
            0,
            |exe, _, _, cleanup_update| fs::read(exe).ok().as_deref() == Some(b"new") && cleanup_update,
        );

        assert!(result.is_ok());
        assert_eq!(fs::read(&target).unwrap(), b"new");
        assert_eq!(fs::read(&backup).unwrap(), b"old");
    }

    #[test]
    fn cleanup_removes_only_adjacent_update_artifacts() {
        let dir = tempfile::tempdir().unwrap();
        let exe = dir.path().join("ScreenDict.exe");
        let staged = dir.path().join("ScreenDict.update.exe");
        let backup = get_backup_path(&exe);
        let other_backup = dir.path().join("Other.exe.bak");
        let unrelated = dir.path().join("notes.txt");
        fs::write(&exe, b"exe").unwrap();
        fs::write(&staged, b"staged").unwrap();
        fs::write(&backup, b"bak").unwrap();
        fs::write(&other_backup, b"other").unwrap();
        fs::write(&unrelated, b"notes").unwrap();

        assert!(!cleanup_artifacts_once(&exe));
        assert!(exe.exists());
        assert!(!staged.exists());
        assert!(!backup.exists());
        assert!(other_backup.exists());
        assert!(unrelated.exists());
    }

    #[test]
    fn cleanup_retry_removes_artifacts_and_reports_absence() {
        let dir = tempfile::tempdir().unwrap();
        let exe = dir.path().join("My.App.exe");
        let staged = get_staged_path(&exe);
        let backup = get_backup_path(&exe);
        fs::write(&staged, b"staged").unwrap();
        fs::write(&backup, b"bak").unwrap();

        cleanup_artifacts_with_retry(&exe, 3, 0);

        assert!(!staged.exists());
        assert!(!backup.exists());
        assert!(!cleanup_artifacts_once(&exe));
    }

    #[test]
    fn cleanup_ignores_directories_with_artifact_names() {
        let dir = tempfile::tempdir().unwrap();
        let exe = dir.path().join("ScreenDict.exe");
        let staged = get_staged_path(&exe);
        fs::create_dir(&staged).unwrap();

        assert!(!cleanup_artifacts_once(&exe));
        assert!(staged.is_dir());
    }

    #[test]
    fn wait_for_old_process_returns_fast_for_missing_pid() {
        let dir = tempfile::tempdir().unwrap();
        let target = dir.path().join("ScreenDict.exe");
        let started = std::time::Instant::now();
        assert!(wait_for_old_process(u32::MAX, &target, 5_000).is_ok());
        assert!(started.elapsed() < Duration::from_secs(1));
    }

    #[cfg(windows)]
    #[test]
    fn wait_for_old_process_matches_full_path_and_aborts_on_timeout() {
        let current_pid = std::process::id();
        let current_exe = std::env::current_exe().unwrap();
        let other_exe = current_exe
            .parent()
            .unwrap()
            .join("ScreenDict-other-test.exe");

        let started = std::time::Instant::now();
        assert!(wait_for_old_process(current_pid, &other_exe, 5_000).is_ok());
        assert!(started.elapsed() < Duration::from_secs(1));

        let started = std::time::Instant::now();
        let error = wait_for_old_process(current_pid, &current_exe, 50).unwrap_err();
        assert!(error.contains("still running"));
        assert!(started.elapsed() >= Duration::from_millis(40));
    }
}
