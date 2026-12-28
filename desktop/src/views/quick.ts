import { isTauri } from "@tauri-apps/api/core";
import { getCurrentWindow } from "@tauri-apps/api/window";
import {
  lookupCancel,
  lookupText,
  onQuickHidden,
  onQuickOpened,
  quickSavePosition,
  windowHide,
  windowResizeQuick,
} from "../api/ipc";
import { LookupCard } from "../components/LookupCard";
import { errorDetail, h, iconSvg, toast } from "../components/helpers";

const ICON_SEARCH =
  '<circle cx="11" cy="11" r="7"/><path d="M21 21l-4.35-4.35"/>';
const ICON_CLOSE = '<path d="M18 6L6 18"/><path d="M6 6l12 12"/>';

const CJK_RANGES: Array<[number, number]> = [
  [0x4e00, 0x9fff],
  [0x3400, 0x4dbf],
  [0xf900, 0xfaff],
  [0x20000, 0x2a6df],
  [0x2a700, 0x2b73f],
  [0x2b740, 0x2b81f],
  [0x2b820, 0x2ceaf],
  [0x2ceb0, 0x2ebef],
  [0x2ebf0, 0x2ee5f],
  [0x2f800, 0x2fa1f],
  [0x30000, 0x3134f],
  [0x31350, 0x323af],
  [0x3041, 0x3096],
  [0x309d, 0x309f],
  [0x30a1, 0x30fa],
  [0x30fc, 0x30ff],
  [0x31f0, 0x31ff],
  [0xff66, 0xff9f],
  [0x1b000, 0x1b0ff],
  [0x1b100, 0x1b12f],
  [0x1b130, 0x1b16f],
  [0xac00, 0xd7af],
  [0x1100, 0x11ff],
  [0x3130, 0x318f],
  [0xa960, 0xa97f],
  [0xd7b0, 0xd7ff],
  [0xffa0, 0xffdc],
];

function isCjkScalar(cp: number): boolean {
  return CJK_RANGES.some(([lo, hi]) => cp >= lo && cp <= hi);
}

function meetsThreshold(text: string): boolean {
  let ascii = 0;
  for (const ch of text) {
    const cp = ch.codePointAt(0);
    if (cp === undefined) continue;
    if (cp > 0x20 && cp <= 0x7e) {
      ascii++;
      if (ascii >= 2) return true;
      continue;
    }
    if (isCjkScalar(cp)) return true;
  }
  return false;
}

export function mountQuick(root: HTMLElement): void {
  root.replaceChildren();
  const el = h("div", "quick-root");

  const bar = h("div", "quick-bar");
  const dragHandle = h("div", "quick-drag");
  dragHandle.setAttribute("data-tauri-drag-region", "");
  dragHandle.title = "拖动窗口";
  for (let i = 0; i < 6; i++) {
    dragHandle.appendChild(h("span", "drag-dot"));
  }

  const inputWrap = h("div", "quick-input-wrap");
  inputWrap.appendChild(iconSvg(ICON_SEARCH, 18));
  const input = h("input", "quick-input");
  input.type = "text";
  input.placeholder = "输入单词或句子，Enter 查词，Shift+Enter 翻译整句";
  input.autocomplete = "off";
  input.spellcheck = false;
  input.setAttribute("autocapitalize", "off");
  const clearBtn = h("button", "icon-btn quick-clear");
  clearBtn.type = "button";
  clearBtn.title = "清空 (Esc)";
  clearBtn.appendChild(iconSvg(ICON_CLOSE, 14));
  inputWrap.append(input, clearBtn);
  bar.append(dragHandle, inputWrap);

  const resultWrap = h("div", "quick-result is-hidden");
  const card = new LookupCard({
    retry: () => {
      if (lastQuery) void runLookup(lastQuery, lastForceSentence);
    },
    onLayoutChange: () => scheduleResize(),
  });
  resultWrap.appendChild(card.element);

  el.append(bar, resultWrap);
  root.appendChild(el);

  let composing = false;
  let debounceTimer: number | null = null;
  let querySeq = 0;
  let lookupActive = false;
  let lastQuery = "";
  let lastForceSentence = false;
  let lastUsAudio = true;
  let saveTimer: number | null = null;
  let rafId = 0;
  let lastWindowHeight = 0;
  let wordVisible = false;

  function scheduleResize(): void {
    if (rafId) return;
    rafId = window.requestAnimationFrame(() => {
      rafId = 0;
      resizeToContent();
    });
  }

  function resizeToContent(): void {
    const barHeight = bar.getBoundingClientRect().height || 58;
    const resultHeight = resultWrap.classList.contains("is-hidden") ? 0 : resultWrap.scrollHeight;
    const target = Math.min(480, Math.max(58, Math.ceil(barHeight + resultHeight)));
    if (target === lastWindowHeight) return;
    lastWindowHeight = target;
    void windowResizeQuick(target).catch(() => {
      lastWindowHeight = 0;
    });
  }

  function hide(): void {
    void windowHide("quick").catch((err) => toast(`关闭失败：${errorDetail(err)}`, "error"));
  }

  function showResult(): void {
    resultWrap.classList.remove("is-hidden");
    scheduleResize();
  }

  function hideResult(): void {
    resultWrap.classList.add("is-hidden");
    wordVisible = false;
    scheduleResize();
  }

  function clearDebounce(): void {
    if (debounceTimer !== null) {
      window.clearTimeout(debounceTimer);
      debounceTimer = null;
    }
  }

  function cancelActiveLookup(): void {
    if (!lookupActive) return;
    lookupActive = false;
    void lookupCancel().catch((err) => console.warn("lookup_cancel failed", err));
  }

  function invalidateLookup(): void {
    querySeq++;
    cancelActiveLookup();
  }

  function updateClearVisibility(): void {
    clearBtn.classList.toggle("is-visible", input.value.length > 0);
  }

  function resetResult(): void {
    clearDebounce();
    invalidateLookup();
    hideResult();
    lastQuery = "";
  }

  async function runLookup(text: string, forceSentence: boolean): Promise<void> {
    const seq = ++querySeq;
    lastQuery = text;
    lastForceSentence = forceSentence;
    const wasActive = lookupActive;
    lookupActive = true;
    wordVisible = false;
    showResult();
    card.update({
      requestId: -seq,
      query: text,
      intent: forceSentence ? "sentence" : "word",
      loading: true,
      word: null,
      translation: null,
      savedInVocab: false,
      error: "none",
      errorMessage: "",
      source: "",
      usAudio: lastUsAudio,
    });
    scheduleResize();
    try {
      if (wasActive) {
        await lookupCancel().catch((err) => console.warn("lookup_cancel failed", err));
        if (seq !== querySeq) return;
      }
      const result = await lookupText({
        text,
        forceSentence,
        targetWindow: "quick",
      });
      if (seq !== querySeq) return;
      lookupActive = false;
      lastUsAudio = result.usAudio;
      wordVisible = result.word !== null;
      card.update(result);
      scheduleResize();
    } catch (err) {
      if (seq !== querySeq) return;
      lookupActive = false;
      wordVisible = false;
      card.update({
        requestId: -seq,
        query: text,
        intent: forceSentence ? "sentence" : "word",
        loading: false,
        word: null,
        translation: null,
        savedInVocab: false,
        error: "network",
        errorMessage: `查询失败：${errorDetail(err)}`,
        source: "",
        usAudio: lastUsAudio,
      });
      scheduleResize();
    }
  }

  function handleInput(): void {
    updateClearVisibility();
    clearDebounce();
    querySeq++;
    cancelActiveLookup();
    const text = input.value.trim();
    if (text !== lastQuery) {
      hideResult();
      lastQuery = "";
    }
    if (composing) return;
    if (!text) {
      resetResult();
      return;
    }
    if (!meetsThreshold(text)) {
      hideResult();
      lastQuery = "";
      return;
    }
    debounceTimer = window.setTimeout(() => {
      debounceTimer = null;
      if (composing) return;
      void runLookup(input.value.trim(), false);
    }, 350);
  }

  function closeQuick(): void {
    resetResult();
    input.value = "";
    updateClearVisibility();
    composing = false;
    hide();
  }

  input.addEventListener("compositionstart", () => {
    composing = true;
    clearDebounce();
    querySeq++;
    cancelActiveLookup();
    if (input.value.trim() !== lastQuery) {
      hideResult();
      lastQuery = "";
    }
  });
  input.addEventListener("compositionend", () => {
    composing = false;
    handleInput();
  });
  input.addEventListener("input", handleInput);

  input.addEventListener("keydown", (e) => {
    if (e.isComposing || composing) return;
    if (e.key === "Enter") {
      e.preventDefault();
      clearDebounce();
      const text = input.value.trim();
      if (!text) return;
      void runLookup(text, e.shiftKey);
    } else if (e.key === "Escape") {
      e.preventDefault();
      closeQuick();
    }
  });

  clearBtn.addEventListener("click", () => {
    closeQuick();
  });

  window.addEventListener("keydown", (e) => {
    if (e.isComposing || composing) return;
    if (wordVisible && (e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey) {
      const key = e.key.toLowerCase();
      if (key === "s") {
        e.preventDefault();
        if (e.repeat) return;
        card.saveWord();
        return;
      }
      if (key === "p") {
        e.preventDefault();
        if (e.repeat) return;
        card.playAudio();
        return;
      }
    }
    if (e.key === "Escape" && document.activeElement !== input) {
      e.preventDefault();
      closeQuick();
    }
  });

  window.addEventListener("focus", () => {
    input.focus();
  });

  void onQuickOpened((event) => {
    lastUsAudio = event.usAudio;
    input.focus();
    input.select();
    scheduleResize();
  }).catch((err) => {
    toast(`监听快捷查词失败：${errorDetail(err)}`, "error");
  });

  void onQuickHidden(() => {
    resetResult();
    composing = false;
  }).catch((err) => {
    toast(`监听快捷查词隐藏失败：${errorDetail(err)}`, "error");
  });

  if (isTauri()) {
    void getCurrentWindow()
      .onMoved(({ payload }) => {
        if (saveTimer !== null) window.clearTimeout(saveTimer);
        saveTimer = window.setTimeout(() => {
          saveTimer = null;
          void quickSavePosition(payload.x, payload.y).catch((err) => {
            console.warn("quick_save_position failed", err);
          });
        }, 250);
      })
      .catch((err) => {
        console.warn("onMoved unavailable", err);
      });
  }

  updateClearVisibility();
  scheduleResize();
  window.requestAnimationFrame(() => {
    input.focus();
    input.select();
  });
}
