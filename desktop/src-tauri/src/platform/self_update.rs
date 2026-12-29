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

/// Handles legacy v1.3.10 `--apply-update` handoff and otherwise schedules cleanup of stale
/// update artifacts. Returns an exit code only for `--apply-update` invocations.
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
    if let Ok(current_exe) = std::env::current_exe() {
        spawn_cleanup(current_exe);
    }
    None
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
            // Accepted for legacy parity; normal startup always cleans up artifacts.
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
    let Some(current) = normalized_absolute(current_exe) else {
        return false;
    };
    let Some(target) = normalized_absolute(target_exe) else {
        return false;
    };
    if !target.to_string_lossy().to_ascii_lowercase().ends_with(".exe") {
        return false;
    }
    let expected_staged = get_staged_path(&target);
    current
        .to_string_lossy()
        .eq_ignore_ascii_case(&expected_staged.to_string_lossy())
}

fn normalized_absolute(path: &Path) -> Option<PathBuf> {
    if path.as_os_str().is_empty() || !path.is_absolute() {
        return None;
    }
    std::path::absolute(path).ok()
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

    let process_name = target_exe
        .file_stem()
        .map(|stem| stem.to_string_lossy().into_owned())
        .unwrap_or_default();
    wait_for_old_process(apply.pid, &process_name, WAIT_OLD_PROCESS_MS);

    if let Err(error) = try_swap_files(
        &current_exe,
        &target_exe,
        SWAP_RETRY_ATTEMPTS,
        SWAP_RETRY_DELAY_MS,
    ) {
        eprintln!("self-update swap failed: {error}");
        if target_exe.is_file() {
            let _ = launch_target(&target_exe, data_dir, None);
        }
        return 1;
    }

    if launch_target(&target_exe, data_dir, updated_from) {
        0
    } else {
        1
    }
}

fn launch_target(
    target_exe: &Path,
    data_dir: Option<&Path>,
    updated_from: Option<&str>,
) -> bool {
    let mut command = std::process::Command::new(target_exe);
    if let Some(dir) = data_dir {
        command.arg("--data-dir").arg(dir);
    }
    if let Some(version) = updated_from.filter(|value| !value.trim().is_empty()) {
        command.arg("--updated-from").arg(version);
    }
    if let Some(parent) = target_exe.parent() {
        command.current_dir(parent);
    }
    command.spawn().is_ok()
}

#[cfg(windows)]
fn wait_for_old_process(pid: u32, expected_process_name: &str, timeout_ms: u64) {
    use windows::Win32::Foundation::CloseHandle;
    use windows::Win32::System::Threading::{
        OpenProcess, QueryFullProcessImageNameW, WaitForSingleObject, PROCESS_NAME_WIN32,
        PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE,
    };

    if pid == 0 || expected_process_name.is_empty() {
        return;
    }
    unsafe {
        let Ok(handle) = OpenProcess(
            PROCESS_SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            pid,
        ) else {
            return;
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
            && Path::new(&String::from_utf16_lossy(&buffer[..len as usize]))
                .file_stem()
                .is_some_and(|stem| {
                    stem.to_string_lossy().eq_ignore_ascii_case(expected_process_name)
                });
        if matches {
            let _ = WaitForSingleObject(handle, timeout_ms as u32);
        }
        let _ = CloseHandle(handle);
    }
}

#[cfg(not(windows))]
fn wait_for_old_process(pid: u32, expected_process_name: &str, timeout_ms: u64) {
    let _ = (pid, expected_process_name, timeout_ms);
}

/// Moves `target_exe` to `target_exe.bak` and copies `staged_exe` to `target_exe`, rolling the
/// target back if the copy fails.
pub fn try_swap_files(
    staged_exe: &Path,
    target_exe: &Path,
    retry_attempts: u32,
    retry_delay_ms: u64,
) -> Result<(), String> {
    let backup_path = get_backup_path(target_exe);
    let mut moved_to_backup = false;
    let mut last_move_error: Option<std::io::Error> = None;

    let _ = fs::remove_file(&backup_path);
    for _ in 0..retry_attempts.max(1) {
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
                    std::thread::sleep(Duration::from_millis(retry_delay_ms));
                    continue;
                }
            }
        }
        last_move_error = None;
        break;
    }

    if let Some(error) = last_move_error {
        return Err(format!("failed to move target executable to backup: {error}"));
    }

    match fs::copy(staged_exe, target_exe) {
        Ok(_) => Ok(()),
        Err(error) => {
            if moved_to_backup && backup_path.exists() {
                for _ in 0..ROLLBACK_RETRY_ATTEMPTS {
                    let _ = fs::remove_file(target_exe);
                    if fs::rename(&backup_path, target_exe).is_ok() {
                        break;
                    }
                    std::thread::sleep(Duration::from_millis(ROLLBACK_RETRY_DELAY_MS));
                }
            }
            Err(format!("failed to copy staged executable: {error}"))
        }
    }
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

        let result = try_swap_files(&staged, &target, 2, 0);

        assert!(result.is_err());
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

        assert!(try_swap_files(&staged, &target, 1, 0).is_err());
        assert_eq!(fs::read(&target).unwrap(), b"old");
        assert!(staged.is_dir());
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
        let started = std::time::Instant::now();
        wait_for_old_process(u32::MAX, "ScreenDict", 5_000);
        assert!(started.elapsed() < Duration::from_secs(1));
    }
}
