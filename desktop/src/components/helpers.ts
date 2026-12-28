import type { ErrorCode } from "../types/ipc";

export function h<K extends keyof HTMLElementTagNameMap>(
  tag: K,
  className?: string,
  text?: string,
): HTMLElementTagNameMap[K] {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

const ERROR_MESSAGES: Record<ErrorCode, string> = {
  none: "",
  network: "网络连接失败，请检查网络或代理设置",
  timeout: "请求超时，请稍后重试",
  parse: "响应解析失败，请稍后重试",
  notFound: "未查到相关释义",
  rateLimited: "请求过于频繁，已被限流，请稍后再试",
  ocrEmpty: "未识别到文字，请重新框选更清晰的区域",
  ocrUnavailable: "系统 OCR 不可用，请检查已安装的语言包",
  audioUnavailable: "暂无发音音频或加载失败",
  keyPoisoned: "翻译密钥已失效，请稍后重试",
  httpRejected: "翻译服务拒绝了请求，请检查配置或稍后重试",
  authFailed: "API 鉴权失败，请检查 API Key",
  configInvalid: "翻译配置无效，请在设置中检查接口地址与模型名",
};

export function errorText(code: ErrorCode, fallback?: string): string {
  return fallback?.trim() || ERROR_MESSAGES[code] || "操作失败，请稍后重试";
}

export function errorDetail(err: unknown): string {
  if (typeof err === "string") return err;
  if (err instanceof Error) return err.message;
  return String(err);
}

export function providerLabel(source: string): string {
  const s = source.trim().toLowerCase();
  if (!s) return "";
  if (s.includes("stale") || s.includes("offline")) return "离线缓存";
  if (s.includes("cache")) return "缓存";
  if (s.includes("openai") || s.includes("open_ai")) return "OpenAI";
  if (s.includes("youdao")) return "有道";
  if (s.includes("google")) return "Google";
  return source.trim();
}

export async function copyText(text: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    const ta = document.createElement("textarea");
    ta.value = text;
    ta.style.position = "fixed";
    ta.style.opacity = "0";
    document.body.appendChild(ta);
    ta.select();
    const ok = document.execCommand("copy");
    ta.remove();
    return ok;
  }
}

let toastTimer: number | null = null;

export function toast(message: string, tone: "info" | "success" | "error" = "info"): void {
  let host = document.querySelector<HTMLElement>(".toast-host");
  if (!host) {
    host = h("div", "toast-host");
    document.body.appendChild(host);
  }
  host.replaceChildren();
  const node = h("div", `toast toast-${tone}`, message);
  host.appendChild(node);
  if (toastTimer !== null) window.clearTimeout(toastTimer);
  toastTimer = window.setTimeout(() => {
    node.classList.add("toast-out");
    window.setTimeout(() => node.remove(), 180);
  }, 2200);
}

export const MOD_ALT = 0x1;
export const MOD_CONTROL = 0x2;
export const MOD_SHIFT = 0x4;
export const MOD_WIN = 0x8;

const VK_SPECIAL: Record<string, number> = {
  Space: 0x20,
  Enter: 0x0d,
  Tab: 0x09,
  Escape: 0x1b,
  Backspace: 0x08,
  Delete: 0x2e,
  Insert: 0x2d,
  Home: 0x24,
  End: 0x23,
  PageUp: 0x21,
  PageDown: 0x22,
  ArrowLeft: 0x25,
  ArrowUp: 0x26,
  ArrowRight: 0x27,
  ArrowDown: 0x28,
  PrintScreen: 0x2c,
  ScrollLock: 0x91,
  Pause: 0x13,
  CapsLock: 0x14,
  NumLock: 0x90,
  ContextMenu: 0x5d,
  NumpadAdd: 0x6b,
  NumpadSubtract: 0x6d,
  NumpadMultiply: 0x6a,
  NumpadDivide: 0x6f,
  NumpadDecimal: 0x6e,
  NumpadEnter: 0x0d,
  Semicolon: 0xba,
  Equal: 0xbb,
  Comma: 0xbc,
  Minus: 0xbd,
  Period: 0xbe,
  Slash: 0xbf,
  Backquote: 0xc0,
  BracketLeft: 0xdb,
  Backslash: 0xdc,
  BracketRight: 0xdd,
  Quote: 0xde,
};

const VK_NAMES: Record<number, string> = {
  0x08: "Backspace",
  0x09: "Tab",
  0x0d: "Enter",
  0x13: "Pause",
  0x14: "CapsLock",
  0x1b: "Esc",
  0x20: "Space",
  0x21: "PageUp",
  0x22: "PageDown",
  0x23: "End",
  0x24: "Home",
  0x25: "Left",
  0x26: "Up",
  0x27: "Right",
  0x28: "Down",
  0x2c: "PrintScreen",
  0x2d: "Insert",
  0x2e: "Delete",
  0x5d: "Menu",
  0x6a: "Numpad*",
  0x6b: "Numpad+",
  0x6d: "Numpad-",
  0x6e: "Numpad.",
  0x6f: "Numpad/",
  0x90: "NumLock",
  0x91: "ScrollLock",
  0xba: ";",
  0xbb: "=",
  0xbc: ",",
  0xbd: "-",
  0xbe: ".",
  0xbf: "/",
  0xc0: "`",
  0xdb: "[",
  0xdc: "\\",
  0xdd: "]",
  0xde: "'",
};

function vkName(vk: number): string {
  if (vk >= 0x41 && vk <= 0x5a) return String.fromCharCode(vk);
  if (vk >= 0x30 && vk <= 0x39) return String.fromCharCode(vk);
  if (vk >= 0x60 && vk <= 0x69) return `Numpad${vk - 0x60}`;
  if (vk >= 0x70 && vk <= 0x87) return `F${vk - 0x70 + 1}`;
  return VK_NAMES[vk] ?? `VK_${vk}`;
}

export function formatHotkey(modifiers: number, vk: number): string {
  if (!vk) return "未设置";
  const parts: string[] = [];
  if (modifiers & MOD_CONTROL) parts.push("Ctrl");
  if (modifiers & MOD_ALT) parts.push("Alt");
  if (modifiers & MOD_SHIFT) parts.push("Shift");
  if (modifiers & MOD_WIN) parts.push("Win");
  parts.push(vkName(vk));
  return parts.join("+");
}

export function formatModifiers(modifiers: number): string {
  const parts: string[] = [];
  if (modifiers & MOD_CONTROL) parts.push("Ctrl");
  if (modifiers & MOD_ALT) parts.push("Alt");
  if (modifiers & MOD_SHIFT) parts.push("Shift");
  if (modifiers & MOD_WIN) parts.push("Win");
  return parts.length ? `${parts.join("+")}+…` : "请按下组合键…";
}

function isModifierKey(e: KeyboardEvent): boolean {
  return (
    e.key === "Control" ||
    e.key === "Shift" ||
    e.key === "Alt" ||
    e.key === "Meta" ||
    e.key === "OS"
  );
}

export interface CapturedChord {
  modifiers: number;
  vk: number;
}

export function chordFromEvent(e: KeyboardEvent): CapturedChord | null {
  if (isModifierKey(e)) return null;
  const modifiers =
    (e.altKey ? MOD_ALT : 0) |
    (e.ctrlKey ? MOD_CONTROL : 0) |
    (e.shiftKey ? MOD_SHIFT : 0) |
    (e.metaKey ? MOD_WIN : 0);

  let vk: number | undefined;
  const code = e.code;
  if (code.startsWith("Key") && code.length === 4) {
    vk = code.charCodeAt(3);
  } else if (code.startsWith("Digit") && code.length === 6) {
    vk = 0x30 + Number(code[5]);
  } else if (/^F([1-9]|1[0-9]|2[0-4])$/.test(code)) {
    vk = 0x70 + Number(code.slice(1)) - 1;
  } else if (/^Numpad[0-9]$/.test(code)) {
    vk = 0x60 + Number(code[6]);
  } else if (code in VK_SPECIAL) {
    vk = VK_SPECIAL[code];
  }
  if (vk === undefined) return null;
  return { modifiers, vk };
}

export function formatDue(iso: string): string {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return "—";
  const now = new Date();
  const sameYear = date.getFullYear() === now.getFullYear();
  const md = `${date.getMonth() + 1}月${date.getDate()}日`;
  return sameYear ? md : `${date.getFullYear()}年${md}`;
}

export function formatDays(days: number): string {
  if (days < 1) return "1天";
  if (days >= 365) return `${Math.round(days / 365)}年`;
  return `${days}天`;
}

export function iconSvg(path: string, size = 16): HTMLSpanElement {
  const span = h("span", "icon");
  span.innerHTML = `<svg width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${path}</svg>`;
  return span;
}
