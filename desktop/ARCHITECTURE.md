# ScreenDict Rust / Tauri v2 Architecture & Module Contracts

## Directory Layout
- `desktop/src-tauri/src/core/`: Pure logic, schema v1 JSON persistence (`settings.json`, `vocab.json`, `lookup-cache.json`), SM-2 scheduling, text rules, paragraph layout grouping, and `LookupCoordinator` (LRU 200 + 24h stale cache + flight deduplication/cancellation). Must NOT depend on Tauri, reqwest, or platform UI.
- `desktop/src-tauri/src/net/`: Shared `reqwest` HTTP client (loopback bypasses proxy), Youdao dictionary/webtranslate/audio, Google Translate gtx, Google->Youdao fallback with cooldown, OpenAI-compatible sentence/paragraph translator (with `<think>` stripping), and GitHub Releases update checker plus bounded asset download and SHA-256 verification.
- `desktop/src-tauri/src/platform/`: Windows native capture (cursor monitor BGRA + PNG encode), WinRT OCR (`Windows.Media.Ocr`), Win32 non-activating window helper (`WS_EX_NOACTIVATE` / `WM_MOUSEACTIVATE`), monitor geometry/cursor helpers, HKCU Run startup registration, VK/modifier <-> Tauri shortcut conversion, self-update staging/swap/relaunch, plus clean compile stubs on non-Windows targets.
- `desktop/src-tauri/src/app/`: Tauri v2 application wiring: tray icon/menu, global shortcuts, single-instance guard, `screendict` custom URI protocol (`/frame/{id}`, `/crop/{id}`, `/audio/{key}`), multi-window lifecycle, and IPC command handlers.
- `desktop/src/`: Vite + Vanilla TypeScript + CSS frontend, routed via `?view=selection|popup|inplace|quick|review|settings`, sharing one `LookupCard` component.

## Exact IPC Contract
All Rust IPC types live in `src/core/contracts.rs` (`#[serde(rename_all = "camelCase")]`) and mirror `desktop/src/types/ipc.ts`.

### Commands (`invoke`)
- `selection_get_payload()` -> `SelectionPayload | null`
- `selection_submit({ frameId, rect })` -> `void` (`rect` is physical pixels relative to frame)
- `selection_cancel()` -> `void`
- `popup_get_payload()` -> `LookupPayload | null`
- `lookup_text({ text, forceSentence, targetWindow, useCache? })` -> `LookupPayload`
- `lookup_cancel()` -> `void`
- `window_hide({ label })` -> `void`
- `window_resize_popup({ width, height })` -> `void`
- `quick_save_position({ x, y })` -> `void`
- `inplace_get_payload()` -> `InPlacePayload | null`
- `inplace_retry()` -> `void`
- `audio_get_url({ word, us? })` -> `AudioUrlResult`
- `vocab_save({ word, phone, definitions, context })` -> `boolean`
- `vocab_delete({ word })` -> `boolean`
- `vocab_is_saved({ word })` -> `boolean`
- `vocab_list({ query? })` -> `VocabItem[]`
- `review_get_session()` -> `ReviewSessionPayload`
- `review_preview_grades({ word })` -> `GradePreviewResult`
- `review_grade({ word, q, countQuota })` -> `GradeReceipt`
- `review_undo({ snapshot })` -> `ReviewSessionPayload`
- `settings_get()` -> `AppSettings`
- `settings_save({ settings })` -> `AppSettings`
- `settings_get_info()` -> `AppInfo`
- `settings_test_openai({ baseUrl, apiKey, model, timeoutMs })` -> `OpenAiTestResult`
- `update_check()` -> `UpdateCheckResult`
- `update_install()` -> `void`
- `open_external_url({ url })` -> `void`

### Events (`listen`)
- `selection:updated`: `SelectionPayload`
- `popup:updated`: `LookupPayload`
- `inplace:updated`: `InPlacePayload`
- `quick:opened`: `QuickOpenedEvent`
- `review:refresh`: `null`
- `settings:tab`: `SettingsTabEvent`
