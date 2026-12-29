<p align="center">
  <img src="assets/screendict.svg" alt="ScreenDict Logo" width="72" height="72" />
</p>

<h1 align="center">ScreenDict</h1>

<p align="center">
  <strong>Lightweight (~300 KB) Windows Screenshot Translator, Screen Dictionary &amp; SM-2 Spaced Repetition Tool</strong>
</p>

<p align="center">
  <a href="README.md">简体中文</a> | English
</p>

<p align="center">
  <a href="https://github.com/Zenty-Me/screendict/releases/latest"><img src="https://img.shields.io/github/v/release/Zenty-Me/screendict?label=Release" alt="Latest Release" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6" alt="Windows 10/11 x64" />
  <img src="https://img.shields.io/badge/.NET%20Framework-4.8.1-512BD4" alt=".NET Framework 4.8.1" />
  <img src="https://img.shields.io/badge/Single%20EXE-~300%20KB-16A34A" alt="Single EXE ~300 KB" />
</p>

<p align="center">
  <a href="https://github.com/Zenty-Me/screendict/releases/latest/download/ScreenDict.exe"><strong>⬇️ Download ScreenDict.exe (~300 KB, single portable file)</strong></a>
  ·
  <a href="https://github.com/Zenty-Me/screendict/releases/latest">Release Notes &amp; SHA-256</a>
</p>

ScreenDict is a lightweight screenshot translator and screen dictionary for Windows 10/11. Built on .NET Framework 4.8.1 and Windows native OCR with zero third-party runtime dependencies, it lets you capture any on-screen text—including PDFs, images, error dialogs, or unselectable UI—and overlay Simplified Chinese translations right in place. Capturing a single English word opens a non-activating dictionary card with phonetics, definitions, pronunciation, and one-key saving to a local SM-2 vocabulary book.

> **UI language note**: The application UI is currently in Simplified Chinese, and in-place screenshot translation targets Simplified Chinese (`zh-CHS`).

## Key Features & Differentiators

- **~300 KB Single Portable EXE**: The latest `ScreenDict.exe` (`v1.0.0`) is 307,712 bytes (~300 KB) with no Electron, Python, or external OCR runtime required—double-click to run in the system tray.
- **In-Place Screenshot Translation (`Alt+Z`)**: Replaces captured text blocks directly in place with Simplified Chinese while preserving layout context; the toolbar offers `Tab` original/translated toggle and `C` copy-all. Its 1px border adapts to the captured background luminance (light or dark) so it stays visible on either page.
- **Automatic Dictionary Card for Single Words**: Capturing a single English word with `Alt+Z` opens a compact screen dictionary card with phonetics, definitions, examples, US/UK audio (`P`), and `S` to save to your local vocabulary.
- **Single-Window Quick Launcher (`Alt+Q`)**: One overlay holds both the input box and the inline result card. A 350ms idle pause triggers auto-lookup (paused during IME composition; fires at ≥2 visible ASCII characters or ≥1 CJK character, while a single ASCII character waits for explicit `Enter`). The input takes focus; `Enter` renders results inside the same launcher without releasing focus, while `Esc` or the close button (`×`) hands focus back to your previous window (an outside click dismisses the launcher without taking focus back).
- **Automatic Routing & Fallback**: A single plain-English ASCII word opens the dictionary card; Chinese text, multi-word phrases, punctuation, or forced `Shift+Enter` go to sentence translation. When the dictionary has no entry, the lookup falls back to sentence translation automatically and the card shows a `已回退翻译` badge.
- **Wheel Zoom While Selecting**: Scroll the wheel during selection to zoom the frozen screenshot around the cursor (up to 8x, down to 0.1x) so you can hit small text precisely or see the whole layout. The size pill still reports the physical pixels actually captured; zoom never changes what gets cropped.
- **Non-Interrupting No-Focus Result Overlays**: Both the in-place translation overlay and dictionary card use `WS_EX_NOACTIVATE` so they never steal focus from your active editor or browser. Outside clicks do not dismiss them (close explicitly via `Esc` or `×`), and both support no-activate dragging and Per-Monitor V2 high-DPI scaling.
- **Built-In SM-2 Spaced Repetition & Vocabulary Manager**: Atomically persisted in local `vocab.json`, featuring in-session relearning steps for "Again" cards, answer-button interval previews, multi-step `Ctrl+Z` undo, auto-pronunciation toggle, and vocabulary search/deletion.

## Screenshots

Real captures of `ScreenDict.exe` running on Windows:

### 1. In-Place Screenshot Translation (`Alt+Z`)

<img src="assets/demo-inplace-translation.png" alt="ScreenDict in-place screenshot translation demo overlaying Simplified Chinese directly over English text with original/translated toggle and copy toolbar" width="800" />

### 2. Single-Word Dictionary Card

<img src="assets/demo-word-popup.png" alt="ScreenDict non-activating single-word dictionary card showing phonetics, definitions, pronunciation, and save actions" width="760" />

### 3. Quick Launcher (`Alt+Q`)

<img src="assets/demo-quick-launcher.png" alt="ScreenDict Alt+Q Quick Launcher lightweight input overlay for instant word and sentence lookup" width="760" />

### 4. SM-2 Spaced Repetition Review & Vocabulary Manager

<img src="assets/demo-srs-review.png" alt="ScreenDict SM-2 spaced repetition review and vocabulary manager window with interval previews and undo" width="800" />

## Download & Quick Start

1. **Download**: Grab [`ScreenDict.exe`](https://github.com/Zenty-Me/screendict/releases/latest/download/ScreenDict.exe) directly, or visit the [Releases page](https://github.com/Zenty-Me/screendict/releases/latest) for release notes and the SHA-256 digest.
2. **Run**: Place `ScreenDict.exe` in any folder and double-click it. It runs as a single instance in the Windows system tray.
3. **Translate & Look Up**: Press `Alt+Z` and drag over on-screen text for in-place translation, or press `Alt+Q` to open Quick Launcher.

> **Windows SmartScreen notice**: `ScreenDict.exe` is currently an unsigned personal build, so Windows SmartScreen may prompt on first launch. After verifying it comes from this repository's official Releases, click **More info** → **Run anyway**.

**Optional: Verify SHA-256 checksum (PowerShell)**

```powershell
Get-FileHash -Path .\ScreenDict.exe -Algorithm SHA256
```

Compare the output against the SHA-256 digest listed for `ScreenDict.exe` on the [Releases page](https://github.com/Zenty-Me/screendict/releases/latest).

> **Start with Windows (optional)**: Right-click the tray icon and enable **设置 › 开机自启**. It writes a user-level `ScreenDict` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (no admin required) and appends `--data-dir` only when you use a custom data directory.

## Typical Use Cases

- **Reading English docs, papers, and PDFs**: Overlay translations in place without switching windows or losing scroll position.
- **Translating unselectable UI text**: Capture error dialogs, images, terminal output, or native app menus via lightweight local OCR.
- **Vocabulary building while reading**: Look up single English words, hear pronunciation, save with `S`, and review due cards on an SM-2 schedule.
- **Quick keyboard lookup**: Press `Alt+Q` while coding or writing, check a word, and press `Esc` to return straight to your cursor.

## Keyboard Shortcuts

### Global Hotkeys

| Hotkey | Action |
|---|---|
| `Alt+Z` | Capture & translate: in-place Simplified Chinese overlay by default; dictionary card when capturing a single English word |
| `Shift+Alt+Z` | Force in-place translation (auto-derived when the capture hotkey omits `Shift`; forces in-place even for a single word) |
| `Alt+Q` | Quick Launcher: type a word or sentence (`Enter` normal lookup, `Shift+Enter` force sentence) |

Open **设置 › 快捷键设置…** (Hotkey Settings) from the tray menu to customize both global hotkeys with conflict validation and atomic rollback.

### Overlay & Window Shortcuts

- **Selection Overlay**: drag to select, scroll the wheel to zoom around the cursor, `Esc` to cancel.
- **In-Place Overlay** (active only when the overlay or source window is foreground): `Tab` toggle original/translated, `C` copy all translations, scroll wheel over the overlay to zoom around the cursor (`0.2×`–`5×`), drag blank area to move without activation, `Esc` or `×` to close.
- **Dictionary Card** (active only when the card or source window is foreground): `C` copy, `S` save word, `P` pronounce, `→` / `Enter` expand, `←` collapse, `↑` / `↓` or wheel scroll, drag blank area to move without activation, `Esc` or `×` to close.
- **Quick Launcher** (single overlay with inline card): `Enter` lookup, `Shift+Enter` force sentence, `Esc` close and restore the previous window, click outside to dismiss without stealing focus back, `Ctrl+S` save word, `Ctrl+P` pronounce, `Ctrl+C` copy (native copy while the input has a selection), `↑` / `↓` expand/collapse or scroll the card.
- **Review & Vocabulary Window** (tray menu **今日复习 / 词库**): `Space` / `Enter` reveal answer, `1` Again / `2` Hard / `3` Good, `P` pronounce, `Ctrl+Z` undo, `Esc` close; arrow keys + `Enter` in the Vocabulary tab.

### Tray Menu

- **截屏翻译** / **快捷查词**: same as the two global hotkeys.
- **今日复习 / 词库 (N)**: opens the review and vocabulary window; `N` is the number of cards due today.
- **设置**: contains `开机自启`, `允许使用缓存结果`, `优先美式发音`, `快捷键设置…`, `打开数据目录`.
- **退出**: exits the app.

## System Compatibility & Requirements

- **OS**: Windows 10 / Windows 11 (64-bit).
- **Runtime**: .NET Framework 4.8.1 (pre-installed on Windows 11 22H2+; Windows 10 22H2 ships with 4.8 and requires installing .NET Framework 4.8.1).
- **Local OCR**: Uses Windows built-in `Windows.Media.Ocr`. Prefers installed `en-US` and `zh-Hans-CN` language packs and falls back to other available Windows OCR languages.
- **Multi-Monitor & High DPI**: Declared `PerMonitorV2` for crisp rendering and automatic rescaling when dragging across monitors with different DPI.
- **Third-Party Screenshot Compatibility**: Result cards and in-place overlays are not excluded from screen capture (so tools like PixPin can capture translated results); only the selection mask uses `WDA_EXCLUDEFROMCAPTURE`.

## Privacy & Data Boundaries

ScreenDict is **not a fully offline translator**. Local vs. network boundaries are explicit:

- **Local OCR, no image uploads**: Screen captures are processed locally via Windows OCR; images are never uploaded.
- **Network requests**: Only recognized/typed text and words being pronounced (including during review) are sent to unofficial Youdao web endpoints (`dict.youdao.com` / `fanyi.youdao.com`). Quick Launcher sends only after a 350ms input pause once the trigger threshold is met, or on `Enter`; nothing is sent while an IME composition is active. Sentence translation requests include a Youdao identifier cookie (`outfoxSearchUserId`).
- **Local-only data**: Vocabulary, settings, and lookup caches stay on this device.
- **Target-language behavior**: In-place screenshot translation explicitly targets Simplified Chinese (`to=zh-CHS`), whereas Quick Launcher (`Alt+Q`) sentence translation leaves the target language to Youdao's default behavior.
- **Local storage & caches**:
  - Settings, vocabulary, 24-hour lookup cache, and logs are stored in `%APPDATA%\screendict\` (see [Data Directory & Configuration (Chinese)](docs/configuration.md)).
  - Pronunciation MP3 files are cached in `%TEMP%\screendict\`.
- **No accounts or telemetry**: No user accounts, no cloud sync, no telemetry, no self-hosted server, and no background silent auto-updates; updates are only checked manually in Settings, where the app downloads, verifies, and installs them. Because Youdao endpoints are unofficial, rate limits or upstream changes may occur; a 24-hour local cache is available as fallback during network errors.

## FAQ

**1. Does ScreenDict work completely offline?**
OCR runs locally via Windows OCR, but dictionary lookup, sentence translation, and audio pronunciation require internet access to Youdao. Previous lookups are cached locally for 24 hours as a fallback, and fetched MP3 audio is cached in `%TEMP%\screendict\`.

**2. Why do I see a "系统 OCR 不可用" (Windows OCR unavailable) error?**
The required Windows OCR language pack is missing. Open Windows **Settings → Time & language → Language & region**, add English (United States) or your target language, and install its basic typing/OCR pack.

**3. Why doesn't `Alt+Q` or `Alt+Z` respond (or shows error code 1409)?**
Another running app has already registered that global hotkey. Right-click the tray icon, open **设置 › 快捷键设置…** (Hotkey Settings), and assign a free key combination.

**4. Why does Windows SmartScreen warn when I first run `ScreenDict.exe`?**
This personal build is currently unsigned. Verify the file comes from this repository's official Releases (and matches the SHA-256 digest), then choose **More info** → **Run anyway**.

**5. Where is my vocabulary stored and how do I back it up?**
Your vocabulary and SM-2 progress live in `%APPDATA%\screendict\vocab.json`. Use **设置 › 打开数据目录** from the tray menu to locate and back it up, or launch with `--data-dir <path>` for a custom data folder.

## Building from Source & Testing

No NuGet or MSBuild is required—`build.ps1` compiles directly via Roslyn `csc.exe`, .NET Framework 4.8.1, and Windows SDK `Windows.winmd`, always writing build artifacts outside the repository:

```powershell
# Build the app -> %TEMP%\screendict-build\ScreenDict.exe
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Target App

# Build and run the offline test suite -> %TEMP%\screendict-build\Bench.exe
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Target Bench
& "$env:TEMP\screendict-build\Bench.exe" offline
```

For full configuration keys, source layout, and release verification notes (currently in Chinese), see:
- [Data Directory & Configuration (`docs/configuration.md`, Chinese)](docs/configuration.md)
- [Build, Test & Release Guide (`docs/development.md`, Chinese)](docs/development.md)

## License

This repository does **not currently include an open-source license** (no `LICENSE` file). Until a license is added, all rights remain reserved by the author.
