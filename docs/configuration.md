# 数据目录与配置说明

[返回中文 README](../README.md) | [Back to English README](../README.en.md)

## 数据与缓存目录

所有用户数据默认保存在 `%APPDATA%\screendict\`。可以通过托盘菜单 **设置 › 打开数据目录** 直接访问，或在启动时传入 `--data-dir <路径>` 指定独立数据目录。

| 路径 / 文件 | 说明 |
|---|---|
| `%APPDATA%\screendict\settings.json` | 快捷键、每日复习上限、发音与缓存开关等配置（`version: 1`） |
| `%APPDATA%\screendict\vocab.json` | 本地单词本与 SM-2 复习进度（原子写入；文件损坏时不覆盖原文件，转为只读模式运行） |
| `%APPDATA%\screendict\lookup-cache.json` | 24 小时本地查词/翻译缓存（可在托盘菜单 **设置 › 允许使用缓存结果** 切换） |
| `%APPDATA%\screendict\timing.jsonl` | 性能耗时日志 |
| `%APPDATA%\screendict\crash.log` | 未捕获异常日志（超过 200 KB 后自动停止追加） |
| `%TEMP%\screendict\*.mp3` | 单词发音 MP3 本地缓存（来源于 `dict.youdao.com/dictvoice`，按词条与口音哈希命名） |

## 命令行参数

```powershell
# 使用自定义数据目录启动（适合测试或隔离词库）
.\ScreenDict.exe --data-dir "D:\path\to\custom-data"
```

## `settings.json` 字段说明

手工编辑时，根节点**必须**包含 `"version": 1`；若缺失或版本不为 `1`，程序启动时会弃用整份配置、改用默认值并进入配置只读模式（保留原文件不覆盖）。其余缺失或为 `null` 的字段会自动回退到默认值；显式写入的 `false` 会保留。

| 键 | 默认值 | 说明 |
|---|---|---|
| `version` | `1`（必填） | 配置文件格式版本；缺失或非 `1` 会导致整份配置被弃用并转为只读模式 |
| `hotkeyModifiers` | `1` | 截屏翻译修饰键掩码：`1` Alt、`2` Ctrl、`4` Shift、`8` Win（可按位或组合） |
| `hotkeyVk` | `90` | 截屏翻译虚拟键码（`90` = `Z`） |
| `quickHotkeyModifiers` | `1` | 快捷查词框修饰键掩码（同上） |
| `quickHotkeyVk` | `81` | 快捷查词框虚拟键码（`81` = `Q`） |
| `reviewAutoAudio` | `true` | 复习窗口切卡时是否自动发音 |
| `dailyNewLimit` | `100` | 每日新词复习上限 |
| `dailyReviewLimit` | `100` | 每日旧词复习上限 |
| `usAudio` | `true` | 发音偏好：`true` 美音 / `false` 英音 |
| `allowStaleCache` | `true` | 网络异常时是否允许回退 24 小时本地缓存 |
| `outfoxSearchUserId` | `""` | 可选的有道整句翻译请求标识字段（用于请求 Cookie；留空时按需生成） |
| `runAtStartup` | `false` | 是否随用户登录自启；开启时写入当前用户 Run 注册表项（详见「开机自启」） |

### 常用修饰键掩码参考

| 组合 | `Modifiers` 值 |
|---|---|
| `Alt` | `1` |
| `Ctrl` | `2` |
| `Ctrl+Alt` | `3` |
| `Shift` | `4` |
| `Shift+Alt` | `5` |
| `Ctrl+Shift` | `6` |
| `Win` | `8` |

> 截屏翻译快捷键至少需要包含 `Ctrl`、`Alt`、`Shift` 之一；当截屏键不含 `Shift` 时，程序会自动派生 `Shift+<截屏键>` 作为「强制原位翻译」热键。

## 开机自启

托盘菜单 **设置 › 开机自启** 对应 `settings.json` 中的 `runAtStartup`（默认 `false`，需 `"version": 1`）。开启后程序在当前用户注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 下写入名为 `ScreenDict` 的字符串值，指向单文件 `ScreenDict.exe` 的绝对路径；该位置属于当前用户，不需要管理员权限。仅当使用非默认数据目录时，启动命令才附加 `--data-dir <路径>`。

程序启动时会校准这条注册表记录：`ScreenDict.exe` 被移动后会自动把路径更新为新位置；如果条目被外部删除，或在 Windows **设置 → 应用 → 启动** 中被禁用，程序会把 `runAtStartup` 同步回 `false`，不会悄悄重新启用。
