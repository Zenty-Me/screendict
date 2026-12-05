# 源码构建、测试与发布指南

[返回中文 README](../README.md) | [Back to English README](../README.en.md)

## 构建环境要求

ScreenDict 不使用 NuGet 或 MSBuild，直接由 `build.ps1` 调用 Roslyn `csc.exe` 编译为 64 位 .NET Framework 4.8.1 单文件程序：

- Windows 10 / 11（x64）
- .NET Framework 4.8.1（Windows 11 22H2+ 内置，Windows 10 22H2 默认仅带 4.8 需另行安装；位于 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319`）
- Roslyn `csc.exe`（来自 Visual Studio 或 Visual Studio Build Tools，脚本通过 `vswhere.exe` 自动定位）
- Windows 10/11 SDK（含 `Windows Kits\10\UnionMetadata\<version>\Windows.winmd`，用于 Windows 原生 OCR API）

## 从源码构建

`build.ps1` 强制将产物输出到仓库外部目录（默认 `%TEMP%\screendict-build`），避免污染工作区。

```powershell
# 编译主程序 -> %TEMP%\screendict-build\ScreenDict.exe
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Target App

# 编译离线测试与验收工具 -> %TEMP%\screendict-build\Bench.exe
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Target Bench

# 指定外部输出目录或开启调试符号
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Target App -OutDir "$env:TEMP\screendict-release"
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Target App -DebugBuild
```

可用 `-Target`：`Contracts`、`Core`、`Net`、`Ocr`、`Capture`、`Selection`、`Popup`、`Bench`、`App`。

## 运行离线回归测试

```powershell
& "$env:TEMP\screendict-build\Bench.exe" offline
```

`offline` 套件覆盖核心文本规则、同栏段落合并、SM-2 调度与预览、原子存储与撤销/删除、有道本地加密夹具以及配置读写，无需联网。

## 目录结构

- `src/Core`：领域模型、文本规则、同栏分段、SM-2 调度、原子存储与查词协调器（零 UI / 网络 / OCR 依赖）
- `src/Capture`：多屏物理像素截屏
- `src/Ocr`：Windows 原生 OCR 封装与坐标回映射
- `src/Net`：WinHTTP 传输与有道词典 / 翻译 / 发音接口
- `src/UI`：选区遮罩、无焦点查词卡片、原位翻译浮层、快捷查词框与复习窗口
- `src/App`：托盘入口、全局热键管理、音频播放与模块装配
- `tools/Bench`：离线单测、本地加密夹具、流水线与桌面端到端验收工具

## 轻量发布与 SHA-256 校验

### 1. 构建发布产物并生成校验值

```powershell
$releaseDir = Join-Path $env:TEMP 'screendict-release'
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Target App -OutDir $releaseDir
Get-FileHash -Path (Join-Path $releaseDir 'ScreenDict.exe') -Algorithm SHA256
```

- **产物命名建议**：保持主下载文件名为 `ScreenDict.exe`，使 `https://github.com/Zenty-Me/screendict/releases/latest/download/ScreenDict.exe` 始终作为稳定直链可用。
- **独立校验文件（可选）**：GitHub Releases 已自动展示资产 `digest`，如希望提供离线批量校验便利，可额外随 Release 上传 `SHA256SUMS.txt`：
  ```powershell
  $h = (Get-FileHash -Path (Join-Path $releaseDir 'ScreenDict.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
  Set-Content -Path (Join-Path $releaseDir 'SHA256SUMS.txt') -Value "$h  ScreenDict.exe" -Encoding Ascii
  ```

### 2. 自动化构建评估（GitHub Actions）

当前项目为单文件极简工具，本地 `build.ps1` 编译仅需数秒，暂未引入 CI 自动发版以控制维护成本。`build.ps1` 仅依赖 Roslyn `csc.exe` 与 Windows SDK `Windows.winmd`，后续如需接入 GitHub Actions（`windows-latest` runner）自动构建并发布 Release，需先在 `windows-latest` 上实跑验证工具链路径与构建通过情况后再启用。
