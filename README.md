<p align="center">
  <img src="assets/screendict.svg" alt="ScreenDict 图标" width="72" height="72" />
</p>

<h1 align="center">ScreenDict</h1>

<p align="center">
  <strong>轻量级（~300 KB）Windows 原位截屏翻译、屏幕词典与 SM-2 本地间隔复习工具</strong>
</p>

<p align="center">
  简体中文 | <a href="README.en.md">English</a>
</p>

<p align="center">
  <a href="https://github.com/Zenty-Me/screendict/releases/latest"><img src="https://img.shields.io/github/v/release/Zenty-Me/screendict?label=Release" alt="Latest Release" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6" alt="Windows 10/11 x64" />
  <img src="https://img.shields.io/badge/.NET%20Framework-4.8.1-512BD4" alt=".NET Framework 4.8.1" />
  <img src="https://img.shields.io/badge/Single%20EXE-~300%20KB-16A34A" alt="Single EXE ~300 KB" />
</p>

<p align="center">
  <a href="https://github.com/Zenty-Me/screendict/releases/latest/download/ScreenDict.exe"><strong>⬇️ 直接下载 ScreenDict.exe（约 300 KB，单文件即开即用）</strong></a>
  ·
  <a href="https://github.com/Zenty-Me/screendict/releases/latest">查看发布说明与校验值</a>
</p>

ScreenDict 是一款面向 Windows 10/11 的轻量级截屏翻译软件与屏幕词典。它基于 .NET Framework 4.8.1 与 Windows 原生 OCR，无第三方运行库依赖：按下快捷键框选屏幕上的任意文字（包括 PDF、图片、报错弹窗或无法复制的软件界面），即可在原位置覆盖中文译文；只框选单个英文单词时自动弹出不抢焦点的词典卡片，并支持一键收藏与 SM-2 间隔复习。

## 核心功能与差异化优势

- **~300 KB 单文件零依赖**：最新版 `ScreenDict.exe` 实测约 300 KB（`v1.0.0` 为 307,712 字节），无需安装 Electron、Python 或额外 OCR 运行库，双击即常驻系统托盘。
- **原位截屏翻译（`Alt+Z`）**：默认在选区原位置直接用简体中文覆盖译文，保持页面阅读上下文；工具条支持 `Tab` 一键对照原文、`C` 复制全部译文。工具条 1px 边框按截取区域周围背景亮度自动切换浅色/深色，在浅色与深色页面上都保持可见。
- **单英文词自动词典卡**：`Alt+Z` 仅框选单个英文单词时自动切换为屏幕词典卡片，显示音标、释义、例句与美/英发音（`P`），按 `S` 即可收藏进本地词库。
- **单窗快捷查词框（`Alt+Q`）**：一个浮层同时容纳输入框与内嵌结果卡片，随时输入单词或句子查词/翻译。停止输入 350ms 后自动查询（输入法组合期间暂停；至少 2 个可见 ASCII 字符或 1 个中日韩字符即触发，单个 ASCII 字符需按 `Enter`）。输入框会主动获取焦点；按 `Enter` 在同一浮层内直接显示结果、不释放焦点，按 `Esc` 或点击 `×` 才归还原窗口焦点（点击浮层外部会关闭浮层，但不会抢回焦点）。
- **自动路由与回退**：单个纯英文 ASCII 单词走词典卡；中文、多词短语、带标点或按 `Shift+Enter` 强制整句时走句子翻译。词典查无此词会自动回退句子翻译，并在卡片上标注「已回退翻译」。
- **框选时滚轮缩放**：框选过程中滚动鼠标滚轮，截屏画面以光标位置为锚点放大（最高 8×）或缩小（最低 0.1×），用来精确框选小字或看清整屏布局；左上角尺寸胶囊始终显示实际截取的物理像素数，缩放不改变截取范围的含义。
- **不打断工作流的无焦点结果浮层**：原位翻译浮层与查词卡片均采用 `WS_EX_NOACTIVATE` 非激活设计，不抢当前编辑/阅读窗口的焦点；取消点击外部自动关闭（需按 `Esc` 或点击 `×` 显式收起），支持无激活拖拽与跨屏 Per-Monitor V2 高 DPI 自适应。
- **内置 SM-2 单词收藏与间隔复习**：本地 `vocab.json` 原子持久化，支持本轮「重来」回炉重练、按钮下次间隔预览、`Ctrl+Z` 多步撤销、切卡自动发音开关以及词库搜索与删除。

## 界面与功能演示

以下为 `ScreenDict.exe` 在 Windows 桌面上的真实运行截图：

### 1. 原位截屏翻译（`Alt+Z`）

<img src="assets/demo-inplace-translation.png" alt="ScreenDict 原位截屏翻译演示：框选英文段落后在原位置直接覆盖简体中文译文，顶部附原文对照与复制工具条" width="800" />

### 2. 单英文词查词卡片

<img src="assets/demo-word-popup.png" alt="ScreenDict 单英文词查词卡片演示：不抢焦点弹窗展示音标、释义、发音与收藏操作" width="760" />

### 3. 快捷查词框（`Alt+Q`）

<img src="assets/demo-quick-launcher.png" alt="ScreenDict Alt+Q 快捷查词框演示：轻量单行输入浮层支持回车查词与 Shift+Enter 整句翻译" width="760" />

### 4. SM-2 间隔复习与词库管理

<img src="assets/demo-srs-review.png" alt="ScreenDict SM-2 间隔复习与词库管理窗口演示：显示释义例句、按钮下次间隔预览与撤销操作" width="800" />

## 下载与快速开始

1. **下载单文件程序**：直接下载 [`ScreenDict.exe`](https://github.com/Zenty-Me/screendict/releases/latest/download/ScreenDict.exe)，或前往 [Releases 页面](https://github.com/Zenty-Me/screendict/releases/latest) 查看版本说明与 SHA-256 摘要。
2. **双击启动**：将 `ScreenDict.exe` 放到任意目录双击运行，程序会常驻右下角系统托盘（单实例运行，重复启动不会多开）。
3. **开始翻译与查词**：按 `Alt+Z` 拖拽框选屏幕文字即可原位翻译；按 `Alt+Q` 打开快捷查词框。

> **Windows SmartScreen 提示**：`ScreenDict.exe` 目前未购买商业代码签名证书，首次运行可能触发 Windows SmartScreen 提示。确认文件来自本仓库 Releases 后，点击「更多信息」→「仍要运行」即可。

**可选：验证文件 SHA-256 校验值（PowerShell）**

```powershell
Get-FileHash -Path .\ScreenDict.exe -Algorithm SHA256
```

将输出的哈希值与 [Releases 页面](https://github.com/Zenty-Me/screendict/releases/latest) 中 `ScreenDict.exe` 的 SHA-256 摘要比对一致即可。

> **开机自启（可选）**：右键托盘图标，在 **设置 › 开机自启** 中勾选即可。程序写入当前用户注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`（值名 `ScreenDict`），无需管理员权限；仅在自定义数据目录时，启动命令才附带 `--data-dir`。

## 典型使用场景

- **阅读英文技术文档、论文与 PDF**：在浏览器或阅读器中原位覆盖译文，不切屏、不打断当前滚动与阅读位置。
- **翻译无法选中复制的文字**：直接框选报错弹窗、图片文字、终端界面或桌面软件菜单。
- **边读边记英语生词**：框选单个生词弹出词典卡，听发音并一键 `S` 收藏，利用碎片时间在托盘打开 SM-2 间隔复习。
- **临时中英查词**：写代码或写文档时按 `Alt+Q` 随手查一个词，按 `Esc` 立刻回到光标处。

## 快捷键速查

### 全局热键

| 快捷键 | 作用 |
|---|---|
| `Alt+Z` | 截屏翻译：默认在选区原位覆盖简体中文；仅框选单个英文单词时弹出查词卡片 |
| `Shift+Alt+Z` | 强制原位翻译（当截屏键不含 `Shift` 时自动派生，单个单词也走原位翻译） |
| `Alt+Q` | 快捷查词框：输入单词或句子，`Enter` 常规查词/翻译，`Shift+Enter` 强制整句翻译 |

在托盘菜单 **设置 › 快捷键设置…** 中可自定义两套全局热键（内置冲突校验与注册失败原子回滚，支持高 DPI 缩放）。

### 浮层与窗口内快捷键

- **框选遮罩**：拖拽框选区域、滚轮以光标为锚点缩放、`Esc` 取消。
- **原位翻译浮层**（仅浮层或截屏源窗口在前台时生效）：`Tab` 切换原文/译文、`C` 复制全部译文、悬停滚轮以光标为锚点缩放（0.2×–5×）、拖拽空白处无激活移动、`Esc` 或 `×` 关闭。
- **查词卡片**（仅卡片或源窗口在前台时生效）：`C` 复制、`S` 收藏（单词）、`P` 发音、`→` / `Enter` 展开、`←` 收起、`↑` / `↓` 或滚轮滚动、拖拽空白处无激活移动、`Esc` 或 `×` 关闭。
- **快捷查词框**（单浮层，内嵌结果卡）：`Enter` 查询、`Shift+Enter` 强制整句、`Esc` 关闭并归还原窗口、点击浮层外部关闭（不抢回焦点）、`Ctrl+S` 收藏单词、`Ctrl+P` 发音、`Ctrl+C` 复制（输入框有选区时仍为原生复制）、`↑` / `↓` 展开、收起或滚动卡片。
- **复习与词库窗口**（托盘菜单 **今日复习 / 词库**）：`Space` / `Enter` 显示答案、`1` 重来 / `2` 模糊 / `3` 认识、`P` 发音、`Ctrl+Z` 撤销、`Esc` 关闭；词库标签内支持方向键浏览与 `Enter` 发音。

### 托盘菜单

- **截屏翻译**、**快捷查词**：与两个全局热键等效。
- **今日复习 / 词库 (N)**：打开复习与词库窗口，括号内为今日到期数量。
- **设置**：包含 `开机自启`、`允许使用缓存结果`、`优先美式发音`、`快捷键设置…`、`打开数据目录`。
- **退出**：关闭程序。

## 系统兼容性与依赖

- **操作系统**：Windows 10 / Windows 11（64 位）。
- **运行库**：.NET Framework 4.8.1（Windows 11 22H2 及以上已内置；Windows 10 22H2 默认仅自带 4.8，首次运行如提示缺少需安装 .NET Framework 4.8.1）。
- **本地 OCR**：依赖 Windows 自带 OCR 语言包。程序优先选用已安装的 `en-US` 与 `zh-Hans-CN`，并回退到系统其余已安装识别语言。
- **多屏与高 DPI**：声明 `PerMonitorV2`，支持不同缩放比例的多显示器跨屏拖动与自适应重排。
- **截图软件可见性**：查词卡片与原位翻译浮层均不做截图排除，PixPin 等第三方截图工具可直接截取翻译结果；仅框选遮罩窗口启用 `WDA_EXCLUDEFROMCAPTURE`，避免截入自身遮罩。

## 隐私与数据处理说明

ScreenDict **不是完全离线翻译软件**，本地与联网边界明确如下：

- **本机完成 OCR，不上传截图**：屏幕截图仅在本机内存交由 Windows 原生 OCR 识别为文本，不会上传图片。
- **联网发送的内容与时机**：仅将识别后的文本、快捷输入的文本以及需要播放发音的单词（含复习时播放的单词）发往有道非官方网页接口（`dict.youdao.com` / `fanyi.youdao.com`）；其中整句翻译请求会携带有道标识 Cookie（`outfoxSearchUserId`）。快捷查词框在停止输入 350ms 且达到触发阈值后自动发送，或按 `Enter` 时发送；输入法组合期间不会发出请求。
- **本地留存**：本地词库、配置与查词缓存始终保存在本机，不会上传。
- **译文目标语言差异**：原位截屏翻译固定请求译为简体中文（`to=zh-CHS`）；`Alt+Q` 快捷查词框的整句翻译不指定目标语，由有道接口默认规则决定。
- **本地数据与缓存**：
  - 配置、词库、24 小时查词缓存与日志保存在 `%APPDATA%\screendict\`（详见 [数据目录与配置说明](docs/configuration.md)）。
  - 单词发音 MP3 缓存在 `%TEMP%\screendict\`。
- **无额外服务端**：无账号、无云同步、无遥测统计、无自建服务端、无后台静默自动更新；仅支持在设置页手动检查更新并下载校验、替换安装。有道为非官方网页接口，若遇限流或接口变更会给出中文提示，网络异常时默认可回退 24 小时本地缓存。

## 常见问题（FAQ）

**1. ScreenDict 可以离线使用吗？**
OCR 文字识别完全在本机运行，但查词、整句翻译与在线发音需要联网访问有道接口。已查过的词/句会在本地缓存 24 小时，网络异常时可回退缓存；已下载过的单词发音也会缓存在本机临时目录。

**2. 提示「系统 OCR 不可用」怎么办？**
说明系统缺少对应的 Windows OCR 语言包。请打开 Windows **设置 → 时间和语言 → 语言和区域**，添加「英语（美国）」或对应语言并勾选安装基本输入/OCR 组件后重试。

**3. 按 `Alt+Q` 或 `Alt+Z` 没反应，或提示快捷键被占用（错误码 1409）？**
说明该组合键已被其他常驻软件（例如输入法、显卡/厂商控制中心等）全局注册。右键托盘图标打开 **设置 › 快捷键设置…** 更换为其他组合键即可。

**4. 为什么首次运行会有 Windows SmartScreen 拦截提示？**
当前个人构建未进行付费代码签名。确认来自本仓库官方 Releases 且 SHA-256 校验一致后，点击「更多信息」→「仍要运行」即可。

**5. 收藏的单词存在哪里，怎么备份或迁移？**
保存在 `%APPDATA%\screendict\vocab.json`。在托盘菜单 **设置 › 打开数据目录** 即可找到并备份该文件；也可以通过 `--data-dir <路径>` 参数指定自定义数据目录。

## 从源码构建与测试

项目不使用 NuGet 或 MSBuild，直接调用 Roslyn `csc.exe` + .NET Framework 4.8.1 + Windows SDK `Windows.winmd` 编译，产物强制输出到仓库外部目录：

```powershell
# 编译主程序 -> %TEMP%\screendict-build\ScreenDict.exe
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Target App

# 编译并运行离线回归测试 -> %TEMP%\screendict-build\Bench.exe
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Target Bench
& "$env:TEMP\screendict-build\Bench.exe" offline
```

更多配置字段、源码目录职责、发版与校验说明请参阅：
- [数据目录与配置说明 (`docs/configuration.md`)](docs/configuration.md)
- [源码构建、测试与发布指南 (`docs/development.md`)](docs/development.md)

## 许可证

本仓库当前**尚未提供开源许可证（无 `LICENSE` 文件）**。在仓库正式添加许可证前，项目源码与相关资源的版权均归作者保留。
