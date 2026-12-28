import { isTauri } from "@tauri-apps/api/core";
import { getCurrentWindow } from "@tauri-apps/api/window";
import {
  lookupCancel,
  lookupText,
  onQuickOpened,
  quickSavePosition,
  windowHide,
} from "../api/ipc";
import { LookupCard } from "../components/LookupCard";
import { errorDetail, h, iconSvg, toast } from "../components/helpers";

const ICON_SEARCH =
  '<circle cx="11" cy="11" r="7"/><path d="M21 21l-4.35-4.35"/>';
const ICON_CLOSE = '<path d="M18 6L6 18"/><path d="M6 6l12 12"/>';

function meetsThreshold(text: string): boolean {
  const cjk = text.match(/[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]/g);
  if (cjk && cjk.length >= 1) return true;
  const ascii = text.match(/[\x21-\x7e]/g);
  return !!ascii && ascii.length >= 2;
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
  });
  resultWrap.appendChild(card.element);

  el.append(bar, resultWrap);
  root.appendChild(el);

  let composing = false;
  let debounceTimer: number | null = null;
  let requestSeq = 0;
  let lastQuery = "";
  let lastForceSentence = false;
  let lastUsAudio = true;
  let saveTimer: number | null = null;

  function hide(): void {
    void windowHide("quick").catch((err) => toast(`关闭失败：${errorDetail(err)}`, "error"));
  }

  function showResult(): void {
    resultWrap.classList.remove("is-hidden");
  }

  function hideResult(): void {
    resultWrap.classList.add("is-hidden");
  }

  function clearDebounce(): void {
    if (debounceTimer !== null) {
      window.clearTimeout(debounceTimer);
      debounceTimer = null;
    }
  }

  function cancelLookup(): void {
    requestSeq++;
    void lookupCancel().catch((err) => console.warn("lookup_cancel failed", err));
  }

  function updateClearVisibility(): void {
    clearBtn.classList.toggle("is-visible", input.value.length > 0);
  }

  function resetResult(): void {
    clearDebounce();
    cancelLookup();
    hideResult();
    lastQuery = "";
  }

  async function runLookup(text: string, forceSentence: boolean): Promise<void> {
    const seq = ++requestSeq;
    lastQuery = text;
    lastForceSentence = forceSentence;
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
    try {
      await lookupCancel().catch((err) => console.warn("lookup_cancel failed", err));
      if (seq !== requestSeq) return;
      const result = await lookupText({
        text,
        forceSentence,
        targetWindow: "quick",
      });
      if (seq !== requestSeq) return;
      lastUsAudio = result.usAudio;
      card.update(result);
    } catch (err) {
      if (seq !== requestSeq) return;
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
    }
  }

  function handleInput(): void {
    updateClearVisibility();
    if (composing) return;
    const text = input.value.trim();
    clearDebounce();
    if (!text) {
      resetResult();
      return;
    }
    if (!meetsThreshold(text)) {
      cancelLookup();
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

  function clearInput(): void {
    input.value = "";
    updateClearVisibility();
    resetResult();
    input.focus();
  }

  input.addEventListener("compositionstart", () => {
    composing = true;
    clearDebounce();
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
      if (input.value.length > 0) {
        clearInput();
      } else {
        resetResult();
        hide();
      }
    }
  });

  clearBtn.addEventListener("click", clearInput);

  window.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && document.activeElement !== input) {
      e.preventDefault();
      if (input.value.length > 0) clearInput();
      else {
        resetResult();
        hide();
      }
    }
  });

  window.addEventListener("focus", () => {
    input.focus();
  });

  void onQuickOpened((event) => {
    lastUsAudio = event.usAudio;
    input.focus();
    input.select();
  }).catch((err) => {
    toast(`监听快捷查词失败：${errorDetail(err)}`, "error");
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
  window.requestAnimationFrame(() => {
    input.focus();
    input.select();
  });
}
