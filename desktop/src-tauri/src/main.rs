#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

fn main() {
    if let Some(exit_code) = screendict_lib::platform::self_update::run_startup() {
        std::process::exit(exit_code);
    }
    screendict_lib::run();
}
