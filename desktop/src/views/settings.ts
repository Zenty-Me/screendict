import {
  onSettingsTab,
  openExternalUrl,
  settingsGet,
  settingsGetInfo,
  settingsSave,
  settingsTestOpenAi,
  updateCheck,
  updateInstall,
} from "../api/ipc";
import {
  chordFromEvent,
  errorDetail,
  formatHotkey,
  formatModifiers,
  h,
  iconSvg,
  MOD_ALT,
  MOD_CONTROL,
  MOD_SHIFT,
  MOD_WIN,
  toast,
} from "../components/helpers";
import type {
  AppInfo,
  AppSettings,
  OpenAiTestResult,
  SettingsTabEvent,
  TranslationProviderKind,
  UpdateCheckResult,
} from "../types/ipc";

const ICON_REFRESH =
  '<path d="M21 12a9 9 0 1 1-2.64-6.36"/><path d="M21 3v6h-6"/>';
const ICON_KEYBOARD =
  '<rect x="2" y="5" width="20" height="14" rx="2"/><path d="M6 9h.01M10 9h.01M14 9h.01M18 9h.01M8 13h8M8 17h.01M12 17h.01M16 17h.01"/>';

type Tab = SettingsTabEvent["tab"];
type CaptureTarget = "capture" | "quick";

const TAB_TITLES: Record<Tab, string> = {
  general: "常规",
  hotkeys: "快捷键",
  translation: "翻译源",
};

const OPENAI_TIMEOUT_DEFAULT = 15000;
const OPENAI_TIMEOUT_MIN = 4000;
const OPENAI_TIMEOUT_MAX = 60000;

function normalizeTimeout(value: number): number {
  if (!Number.isFinite(value) || value <= 0) return OPENAI_TIMEOUT_DEFAULT;
  return Math.min(OPENAI_TIMEOUT_MAX, Math.max(OPENAI_TIMEOUT_MIN, value));
}

export function mountSettings(root: HTMLElement): void {
  root.replaceChildren();
  const el = h("div", "settings-root");

  const nav = h("aside", "settings-nav");
  const brand = h("div", "settings-brand");
  brand.append(h("span", "brand-dot"), h("span", "brand-name", "ScreenDict 设置"));
  const tabsNav = h("nav", "settings-tabs");
  const tabButtons: Record<Tab, HTMLButtonElement> = {
    general: h("button", "settings-tab is-active", "常规"),
    hotkeys: h("button", "settings-tab", "快捷键"),
    translation: h("button", "settings-tab", "翻译源"),
  };
  for (const key of ["general", "hotkeys", "translation"] as Tab[]) {
    tabButtons[key].type = "button";
    tabButtons[key].addEventListener("click", () => setTab(key));
    tabsNav.appendChild(tabButtons[key]);
  }
  const versionEl = h("div", "settings-version", "");
  nav.append(brand, tabsNav, versionEl);

  const content = h("main", "settings-content");
  const header = h("header", "settings-header");
  const titleEl = h("h1", "settings-title", TAB_TITLES.general);
  const saveBtn = h("button", "btn btn-primary save-btn");
  saveBtn.type = "button";
  saveBtn.textContent = "保存设置";
  saveBtn.addEventListener("click", () => void save());
  header.append(titleEl, saveBtn);

  const body = h("div", "settings-body");
  content.append(header, body);
  el.append(nav, content);
  root.appendChild(el);

  let draft: AppSettings | null = null;
  let info: AppInfo | null = null;
  let loading = true;
  let loadError: string | null = null;
  let saving = false;
  let activeTab: Tab = "general";
  let captureTarget: CaptureTarget | null = null;
  let hotkeyError: string | null = null;
  let testingOpenAi = false;
  let testResult: OpenAiTestResult | null = null;
  let testSeq = 0;
  let checkingUpdate = false;
  let pendingAutoCheckUpdate = false;
  let updateResult: UpdateCheckResult | null = null;
  let updateError: string | null = null;
  let installingUpdate = false;
  let updateStatus: string | null = null;
  let installError: string | null = null;

  function updateSaveButton(): void {
    saveBtn.disabled = loading || saving || !draft;
    saveBtn.textContent = saving ? "保存中…" : "保存设置";
  }

  function setTab(tab: Tab): void {
    if (tab !== "general" && tab !== "hotkeys" && tab !== "translation") return;
    activeTab = tab;
    captureTarget = null;
    hotkeyError = null;
    for (const key of ["general", "hotkeys", "translation"] as Tab[]) {
      tabButtons[key].classList.toggle("is-active", key === tab);
    }
    titleEl.textContent = TAB_TITLES[tab];
    renderBody();
  }

  function settingRow(label: string, desc: string, control: HTMLElement): HTMLDivElement {
    const row = h("div", "setting-row");
    const text = h("div", "setting-text");
    text.append(h("div", "setting-label", label), h("div", "setting-desc", desc));
    const ctrl = h("div", "setting-control");
    ctrl.appendChild(control);
    row.append(text, ctrl);
    return row;
  }

  function section(title: string, children: HTMLElement[]): HTMLElement {
    const sec = h("section", "settings-section");
    sec.appendChild(h("h2", "section-title", title));
    const card = h("div", "section-card");
    for (const child of children) card.appendChild(child);
    sec.appendChild(card);
    return sec;
  }

  function toggle(checked: boolean, onChange: (value: boolean) => void): HTMLLabelElement {
    const label = h("label", "switch");
    const input = document.createElement("input");
    input.type = "checkbox";
    input.checked = checked;
    input.addEventListener("change", () => onChange(input.checked));
    const track = h("span", "switch-track");
    track.appendChild(h("span", "switch-thumb"));
    label.append(input, track);
    return label;
  }

  function textInput(
    value: string,
    onChange: (value: string) => void,
    options: { placeholder?: string; type?: string; className?: string } = {},
  ): HTMLInputElement {
    const input = h("input", `text-input${options.className ? ` ${options.className}` : ""}`);
    input.type = options.type ?? "text";
    input.value = value;
    if (options.placeholder) input.placeholder = options.placeholder;
    input.autocomplete = "off";
    input.spellcheck = false;
    input.addEventListener("input", () => onChange(input.value));
    return input;
  }

  function numberInput(
    value: number,
    min: number,
    step: number,
    onChange: (value: number) => void,
    max?: number,
  ): HTMLInputElement {
    const input = h("input", "text-input number-input");
    input.type = "number";
    input.min = String(min);
    if (max !== undefined) input.max = String(max);
    input.step = String(step);
    let current = value;
    input.value = String(current);
    input.addEventListener("change", () => {
      const n = Number(input.value);
      if (Number.isFinite(n) && n >= min && (max === undefined || n <= max)) {
        current = Math.floor(n);
        input.value = String(current);
        onChange(current);
      } else {
        input.value = String(current);
      }
    });
    return input;
  }

  function renderGeneral(s: AppSettings): void {
    const behavior = section("启动与行为", [
      settingRow(
        "开机自动启动",
        "登录系统后自动在后台运行 ScreenDict",
        toggle(s.runAtStartup, (v) => {
          s.runAtStartup = v;
        }),
      ),
      settingRow(
        "优先美式发音",
        "关闭后优先使用英式发音",
        toggle(s.usAudio, (v) => {
          s.usAudio = v;
        }),
      ),
      settingRow(
        "复习时自动发音",
        "翻开复习卡片时自动播放单词发音",
        toggle(s.reviewAutoAudio, (v) => {
          s.reviewAutoAudio = v;
        }),
      ),
      settingRow(
        "离线时使用过期缓存",
        "网络不可用时仍显示之前的翻译结果",
        toggle(s.allowStaleCache, (v) => {
          s.allowStaleCache = v;
        }),
      ),
    ]);

    const plan = section("每日复习计划", [
      settingRow(
        "每日新词上限",
        "每天最多引入的新词数量，设为 0 表示暂停新词",
        numberInput(s.dailyNewLimit, 0, 1, (v) => {
          s.dailyNewLimit = v;
        }),
      ),
      settingRow(
        "每日复习上限",
        "每天最多复习的旧词数量，设为 0 表示暂停复习",
        numberInput(s.dailyReviewLimit, 0, 1, (v) => {
          s.dailyReviewLimit = v;
        }),
      ),
    ]);

    const aboutRows: HTMLElement[] = [];
    if (info) {
      aboutRows.push(
        settingRow("当前版本", `ScreenDict ${info.version}`, h("span", "info-value", `v${info.version}`)),
        settingRow(
          "OCR 语言",
          "系统文字识别使用的语言",
          h("span", "info-value", info.ocrLanguage),
        ),
        settingRow(
          "数据目录",
          "词库、缓存与设置文件的存放位置",
          h("span", "info-value path-value", info.dataDir),
        ),
      );
    }

    const updateRow = h("div", "setting-row update-row");
    const updateText = h("div", "setting-text");
    updateText.append(
      h("div", "setting-label", "检查更新"),
      h("div", "setting-desc", "从 GitHub Releases 检查、校验并安装新版本"),
    );
    const updateControl = h("div", "setting-control update-control");
    const checkBtn = h("button", "btn btn-secondary btn-sm");
    checkBtn.type = "button";
    checkBtn.disabled = checkingUpdate || installingUpdate;
    checkBtn.append(iconSvg(ICON_REFRESH, 14), h("span", "", checkingUpdate ? "检查中…" : "检查更新"));
    checkBtn.addEventListener("click", () => void checkUpdate());
    updateControl.appendChild(checkBtn);
    updateRow.append(updateText, updateControl);
    aboutRows.push(updateRow);

    if (updateError) {
      const errBox = h("div", "update-box is-error", `检查更新失败：${updateError}`);
      aboutRows.push(errBox);
    } else if (updateResult) {
      const box = h("div", `update-box${updateResult.hasUpdate ? " has-update" : ""}`);
      const summary = updateResult.hasUpdate
        ? `发现新版本 v${updateResult.latestVersion}（当前 v${updateResult.currentVersion}）`
        : `已是最新版本 v${updateResult.currentVersion}`;
      box.appendChild(h("div", "update-summary", summary));
      if (updateResult.releaseNotes.trim()) {
        box.appendChild(h("div", "update-notes", updateResult.releaseNotes));
      }
      if (updateResult.hasUpdate) {
        const actions = h("div", "update-actions");
        if (updateResult.canAutoUpdate) {
          const installBtn = h(
            "button",
            "btn btn-primary btn-sm",
            installingUpdate ? "正在更新…" : "立即更新",
          );
          installBtn.type = "button";
          installBtn.disabled = installingUpdate || checkingUpdate;
          installBtn.addEventListener("click", () => void installUpdate());
          actions.appendChild(installBtn);
        }
        if (updateResult.releaseUrl) {
          const dlBtn = h(
            "button",
            `btn ${updateResult.canAutoUpdate ? "btn-secondary" : "btn-primary"} btn-sm`,
            "前往 GitHub 下载",
          );
          dlBtn.type = "button";
          dlBtn.addEventListener("click", () => {
            void openExternalUrl(updateResult!.releaseUrl).catch((err) => {
              toast(`打开链接失败：${errorDetail(err)}`, "error");
            });
          });
          actions.appendChild(dlBtn);
        }
        if (actions.childElementCount > 0) box.appendChild(actions);
        if (!updateResult.canAutoUpdate) {
          box.appendChild(
            h(
              "div",
              "update-hint",
              "此版本未提供自动更新校验信息，请前往 GitHub 手动下载安装。",
            ),
          );
        }
        if (updateStatus) {
          box.appendChild(h("div", "update-status", updateStatus));
        }
        if (installError) {
          box.appendChild(h("div", "update-error", `更新失败：${installError}`));
        }
      }
      aboutRows.push(box);
    }

    const about = section("关于", aboutRows);
    body.append(behavior, plan, about);
  }

  function renderHotkeys(s: AppSettings): void {
    const rows: HTMLElement[] = [];
    const defs: Array<{
      target: CaptureTarget;
      title: string;
      desc: string;
      mods: number;
      vk: number;
    }> = [
      {
        target: "capture",
        title: "划词翻译",
        desc: "框选屏幕区域并识别文字",
        mods: s.hotkeyModifiers,
        vk: s.hotkeyVk,
      },
      {
        target: "quick",
        title: "快捷查词",
        desc: "呼出快捷输入框查询单词",
        mods: s.quickHotkeyModifiers,
        vk: s.quickHotkeyVk,
      },
    ];

    for (const def of defs) {
      const btn = h("button", `hotkey-btn hotkey-${def.target}-btn`);
      btn.type = "button";
      if (captureTarget === def.target) {
        btn.classList.add("is-capturing");
        btn.textContent = "请按下组合键…";
      } else {
        btn.append(iconSvg(ICON_KEYBOARD, 14), h("span", "", formatHotkey(def.mods, def.vk)));
      }
      btn.addEventListener("click", () => {
        captureTarget = captureTarget === def.target ? null : def.target;
        hotkeyError = null;
        renderBody();
      });
      rows.push(settingRow(def.title, def.desc, btn));
    }

    if (hotkeyError) {
      rows.push(h("div", "hotkey-error", hotkeyError));
    }
    rows.push(
      h(
        "div",
        "settings-note",
        "点击快捷键按钮后按下新的组合键，需至少包含 Ctrl、Alt 或 Shift 之一；按 Esc 取消。",
      ),
    );
    body.appendChild(section("全局快捷键", rows));
  }

  function renderTranslation(s: AppSettings): void {
    const providerBox = h("div", "provider-options");
    const providers: Array<{
      value: TranslationProviderKind;
      label: string;
      desc: string;
    }> = [
      {
        value: "google",
        label: "Google 翻译",
        desc: "单词与句子翻译，失败时自动回退到有道翻译",
      },
      {
        value: "youdao",
        label: "有道翻译",
        desc: "使用有道翻译接口",
      },
      {
        value: "openai",
        label: "OpenAI 兼容 / 本地 LLM",
        desc: "使用自定义 OpenAI 兼容接口进行翻译",
      },
    ];
    for (const p of providers) {
      const label = h("label", `provider-option${s.translationProvider === p.value ? " is-selected" : ""}`);
      const input = document.createElement("input");
      input.type = "radio";
      input.name = "translation-provider";
      input.value = p.value;
      input.checked = s.translationProvider === p.value;
      input.addEventListener("change", () => {
        if (!input.checked) return;
        s.translationProvider = p.value;
        testSeq++;
        testingOpenAi = false;
        testResult = null;
        renderBody();
      });
      const text = h("div", "provider-text");
      text.append(h("div", "provider-label", p.label), h("div", "provider-desc", p.desc));
      label.append(input, text);
      providerBox.appendChild(label);
    }
    const rows: HTMLElement[] = [providerBox];

    if (s.translationProvider === "openai") {
      rows.push(
        settingRow(
          "接口地址",
          "OpenAI 兼容接口，通常以 /v1 结尾，例如 http://127.0.0.1:11434/v1",
          textInput(
            s.openAiBaseUrl,
            (v) => {
              s.openAiBaseUrl = v;
              invalidateOpenAiTest();
            },
            { placeholder: "https://api.openai.com/v1", className: "wide-input" },
          ),
        ),
        settingRow(
          "API Key",
          "仅保存在本机，本地模型可留空",
          textInput(
            s.openAiApiKey,
            (v) => {
              s.openAiApiKey = v;
              invalidateOpenAiTest();
            },
            { placeholder: "sk-…", type: "password", className: "wide-input" },
          ),
        ),
        settingRow(
          "模型名称",
          "例如 gpt-4o-mini、qwen2.5:7b",
          textInput(
            s.openAiModel,
            (v) => {
              s.openAiModel = v;
              invalidateOpenAiTest();
            },
            { placeholder: "gpt-4o-mini", className: "wide-input" },
          ),
        ),
        settingRow(
          "请求超时",
          "单位毫秒，范围 4000–60000",
          numberInput(s.openAiTimeoutMs, OPENAI_TIMEOUT_MIN, 500, (v) => {
            s.openAiTimeoutMs = Math.min(OPENAI_TIMEOUT_MAX, v);
            invalidateOpenAiTest();
          }, OPENAI_TIMEOUT_MAX),
        ),
      );

      const testRow = h("div", "setting-row");
      const testText = h("div", "setting-text");
      testText.append(
        h("div", "setting-label", "测试连接"),
        h("div", "setting-desc", "使用当前填写的配置发送一次翻译请求"),
      );
      const testControl = h("div", "setting-control");
      const testBtn = h("button", "btn btn-secondary btn-sm openai-test-btn");
      testBtn.type = "button";
      testBtn.disabled = testingOpenAi;
      testBtn.textContent = testingOpenAi ? "测试中…" : "测试连接";
      testBtn.addEventListener("click", () => void testOpenAi());
      testControl.appendChild(testBtn);
      testRow.append(testText, testControl);
      rows.push(testRow);

      if (testResult) {
        const resultBox = h("div", `openai-test-result ${testResult.ok ? "is-ok" : "is-error"}`);
        if (testResult.ok) {
          resultBox.append(
            h("div", "test-summary", `连接成功 · ${testResult.elapsedMs}ms`),
            h("div", "test-translation", testResult.translation),
          );
        } else {
          resultBox.append(
            h("div", "test-summary", "连接失败"),
            h("div", "test-error", testResult.errorMessage || "未知错误"),
          );
        }
        rows.push(resultBox);
      }
    } else {
      rows.push(
        h(
          "div",
          "settings-note",
          s.translationProvider === "google"
            ? "Google 翻译不可用时会自动回退到有道翻译。"
            : "有道翻译作为备用翻译服务，单词与句子均可用。",
        ),
      );
    }

    body.appendChild(section("翻译服务", rows));
  }

  function renderBody(): void {
    updateSaveButton();
    versionEl.textContent = info ? `版本 v${info.version}` : "";
    body.replaceChildren();

    if (loading) {
      const box = h("div", "settings-state");
      box.append(h("span", "spinner"), h("span", "", "正在加载设置…"));
      body.appendChild(box);
      return;
    }
    if (loadError || !draft) {
      const box = h("div", "settings-state is-error");
      box.appendChild(h("span", "", `加载设置失败：${loadError ?? "未知错误"}`));
      const retry = h("button", "btn btn-secondary btn-sm");
      retry.type = "button";
      retry.append(iconSvg(ICON_REFRESH, 14), h("span", "", "重试"));
      retry.addEventListener("click", () => void init());
      box.appendChild(retry);
      body.appendChild(box);
      return;
    }

    if (activeTab === "general") renderGeneral(draft);
    else if (activeTab === "hotkeys") renderHotkeys(draft);
    else renderTranslation(draft);

    if (saving) {
      body
        .querySelectorAll<HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement | HTMLButtonElement>(
          "input, select, textarea, .hotkey-btn",
        )
        .forEach((control) => {
          control.disabled = true;
        });
    }
  }

  async function init(): Promise<void> {
    loading = true;
    loadError = null;
    renderBody();
    try {
      const [settings, appInfo] = await Promise.all([settingsGet(), settingsGetInfo()]);
      draft = { ...settings, openAiTimeoutMs: normalizeTimeout(settings.openAiTimeoutMs) };
      info = appInfo;
      loading = false;
    } catch (err) {
      loading = false;
      loadError = errorDetail(err);
    }
    renderBody();
    maybeAutoCheckUpdate();
  }

  function maybeAutoCheckUpdate(): void {
    if (!pendingAutoCheckUpdate || loading || !draft) return;
    pendingAutoCheckUpdate = false;
    void checkUpdate();
  }

  async function save(): Promise<void> {
    if (!draft || saving || loading) return;
    if (draft.dailyNewLimit < 0 || draft.dailyReviewLimit < 0) {
      setTab("general");
      toast("每日复习上限不能小于 0", "error");
      return;
    }
    if (
      draft.translationProvider === "openai" &&
      (draft.openAiTimeoutMs < OPENAI_TIMEOUT_MIN || draft.openAiTimeoutMs > OPENAI_TIMEOUT_MAX)
    ) {
      setTab("translation");
      toast("OpenAI 请求超时需在 4000–60000 毫秒之间", "error");
      return;
    }
    saving = true;
    captureTarget = null;
    renderBody();
    try {
      const saved = await settingsSave({ ...draft });
      Object.assign(draft, { ...saved, openAiTimeoutMs: normalizeTimeout(saved.openAiTimeoutMs) });
      toast("设置已保存", "success");
    } catch (err) {
      toast(`保存失败：${errorDetail(err)}`, "error");
    } finally {
      saving = false;
      renderBody();
    }
  }

  function invalidateOpenAiTest(): void {
    testSeq++;
    testResult = null;
    if (testingOpenAi) {
      testingOpenAi = false;
      const btn = body.querySelector<HTMLButtonElement>(".openai-test-btn");
      if (btn) {
        btn.disabled = false;
        btn.textContent = "测试连接";
      }
    }
    body.querySelector(".openai-test-result")?.remove();
  }

  async function testOpenAi(): Promise<void> {
    if (!draft || testingOpenAi) return;
    const seq = ++testSeq;
    testingOpenAi = true;
    testResult = null;
    renderBody();
    try {
      const result = await settingsTestOpenAi(
        draft.openAiBaseUrl.trim(),
        draft.openAiApiKey.trim(),
        draft.openAiModel.trim(),
        draft.openAiTimeoutMs,
      );
      if (seq !== testSeq) return;
      testResult = result;
    } catch (err) {
      if (seq !== testSeq) return;
      testResult = {
        ok: false,
        translation: "",
        errorMessage: errorDetail(err),
        elapsedMs: 0,
      };
    }
    testingOpenAi = false;
    renderBody();
  }

  async function checkUpdate(): Promise<void> {
    if (checkingUpdate || installingUpdate) return;
    checkingUpdate = true;
    updateError = null;
    updateResult = null;
    installError = null;
    updateStatus = null;
    renderBody();
    try {
      updateResult = await updateCheck();
    } catch (err) {
      updateError = errorDetail(err);
    }
    checkingUpdate = false;
    renderBody();
  }

  async function installUpdate(): Promise<void> {
    if (installingUpdate) return;
    installingUpdate = true;
    installError = null;
    updateStatus = "正在下载并安装更新，完成后将自动重启…";
    renderBody();
    try {
      await updateInstall();
      updateStatus = "更新已下载，正在重启…";
      installingUpdate = false;
    } catch (err) {
      installingUpdate = false;
      updateStatus = null;
      installError = errorDetail(err);
    }
    renderBody();
  }

  window.addEventListener("keydown", (e) => {
    if (!captureTarget || !draft || saving) return;
    e.preventDefault();
    e.stopPropagation();

    if (e.key === "Escape") {
      captureTarget = null;
      hotkeyError = null;
      renderBody();
      return;
    }

    const chord = chordFromEvent(e);
    if (e.key === "ContextMenu" || e.code === "ContextMenu" || chord?.vk === 0x5d) {
      hotkeyError = "不支持菜单键，请使用其他按键";
      renderBody();
      return;
    }
    if (!chord) {
      const btn = body.querySelector<HTMLButtonElement>(".hotkey-btn.is-capturing");
      if (btn) {
        const mods =
          (e.altKey ? MOD_ALT : 0) |
          (e.ctrlKey ? MOD_CONTROL : 0) |
          (e.shiftKey ? MOD_SHIFT : 0) |
          (e.metaKey ? MOD_WIN : 0);
        btn.textContent = formatModifiers(mods);
      }
      return;
    }

    if (chord.modifiers === 0) {
      hotkeyError = "快捷键至少需要 Ctrl、Alt 或 Shift 中的一个修饰键";
      renderBody();
      return;
    }
    if ((chord.modifiers & (MOD_CONTROL | MOD_ALT | MOD_SHIFT)) === 0) {
      hotkeyError = "不支持仅使用 Win 键的组合，请至少包含 Ctrl、Alt 或 Shift";
      renderBody();
      return;
    }

    const isCapture = captureTarget === "capture";
    const otherMods = isCapture ? draft.quickHotkeyModifiers : draft.hotkeyModifiers;
    const otherVk = isCapture ? draft.quickHotkeyVk : draft.hotkeyVk;
    if (chord.modifiers === otherMods && chord.vk === otherVk) {
      hotkeyError = "不能与另一个快捷键重复，请换一个组合键";
      renderBody();
      return;
    }

    if (isCapture) {
      draft.hotkeyModifiers = chord.modifiers;
      draft.hotkeyVk = chord.vk;
    } else {
      draft.quickHotkeyModifiers = chord.modifiers;
      draft.quickHotkeyVk = chord.vk;
    }
    captureTarget = null;
    hotkeyError = null;
    renderBody();
  });

  const query = new URLSearchParams(window.location.search);
  const initialTab = query.get("tab");
  if (initialTab === "general" || initialTab === "hotkeys" || initialTab === "translation") {
    setTab(initialTab);
  }
  if (query.get("autoCheckUpdate") === "1") {
    pendingAutoCheckUpdate = true;
  }

  renderBody();
  void init();

  void onSettingsTab((payload) => {
    if (payload.autoCheckUpdate) {
      setTab("general");
      pendingAutoCheckUpdate = true;
      maybeAutoCheckUpdate();
    } else {
      setTab(payload.tab);
    }
  }).catch((err) => {
    toast(`监听设置页切换失败：${errorDetail(err)}`, "error");
  });
}
