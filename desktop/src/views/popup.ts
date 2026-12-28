import {
  lookupText,
  onPopupUpdated,
  popupGetPayload,
  windowHide,
  windowResizePopup,
} from "../api/ipc";
import { LookupCard } from "../components/LookupCard";
import {
  copyText,
  errorDetail,
  h,
  iconSvg,
  providerLabel,
  toast,
} from "../components/helpers";
import type { LookupPayload } from "../types/ipc";

const ICON_COPY =
  '<rect x="9" y="9" width="11" height="11" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/>';
const ICON_CLOSE = '<path d="M18 6L6 18"/><path d="M6 6l12 12"/>';

function clamp(value: number, min: number, max: number): number {
  return Math.max(min, Math.min(max, value));
}

export function mountPopup(root: HTMLElement): void {
  root.replaceChildren();
  const el = h("div", "popup-root");

  const topbar = h("div", "popup-topbar");
  const sourceTag = h("span", "popup-source", "查询结果");
  const actions = h("div", "popup-actions");

  const copyBtn = h("button", "icon-btn popup-copy-btn");
  copyBtn.type = "button";
  copyBtn.title = "复制内容";
  copyBtn.appendChild(iconSvg(ICON_COPY, 15));

  const closeBtn = h("button", "icon-btn popup-close-btn");
  closeBtn.type = "button";
  closeBtn.title = "关闭 (Esc)";
  closeBtn.appendChild(iconSvg(ICON_CLOSE, 15));

  actions.append(copyBtn, closeBtn);
  topbar.append(sourceTag, actions);
  el.appendChild(topbar);

  let current: LookupPayload | null = null;
  let syntheticSeq = 0;
  let retryToken = 0;
  let popupEventVersion = 0;
  let receivedEvent = false;
  let latestRequestId = 0;

  const card = new LookupCard({
    retry: () => {
      void retryLookup();
    },
    onLayoutChange: () => scheduleResize(),
  });
  el.appendChild(card.element);
  root.appendChild(el);

  function hide(): void {
    void windowHide("popup").catch((err) => toast(`关闭失败：${errorDetail(err)}`, "error"));
  }

  function updateSource(p: LookupPayload | null): void {
    const label = p ? providerLabel(p.source) : "";
    sourceTag.textContent = label || (p?.loading ? "查询中…" : "查询结果");
    sourceTag.classList.toggle("is-empty", !label);
  }

  function applyPayload(p: LookupPayload): void {
    current = p;
    updateSource(p);
    card.update(p);
    scheduleResize();
  }

  function acceptPayload(p: LookupPayload): boolean {
    if (p.requestId > 0) {
      if (p.requestId < latestRequestId) return false;
      latestRequestId = p.requestId;
    }
    applyPayload(p);
    return true;
  }

  function copyContent(): void {
    if (!current) return;
    const text = current.translation ?? current.word?.word ?? current.query;
    if (!text.trim()) return;
    void copyText(text).then((ok) => {
      if (ok) toast("已复制", "success");
      else toast("复制失败，请手动复制", "error");
    });
  }

  async function retryLookup(): Promise<void> {
    const base = current;
    if (!base) return;
    const query = base.query.trim();
    if (!query) return;
    const synthetic: LookupPayload = {
      ...base,
      requestId: -++syntheticSeq,
      loading: true,
      error: "none",
      errorMessage: "",
    };
    const token = ++retryToken;
    const eventVersion = popupEventVersion;
    applyPayload(synthetic);
    try {
      await lookupText({
        text: query,
        forceSentence: base.intent === "sentence",
        targetWindow: "popup",
        expectedRequestId: latestRequestId > 0 ? latestRequestId : undefined,
      });
    } catch (err) {
      if (token !== retryToken || popupEventVersion !== eventVersion) return;
      applyPayload({
        ...synthetic,
        requestId: -++syntheticSeq,
        loading: false,
        error: "network",
        errorMessage: `查询失败：${errorDetail(err)}`,
      });
    }
  }

  let rafId = 0;
  let lastWidth = 0;
  let lastHeight = 0;

  function scheduleResize(): void {
    if (rafId) return;
    rafId = window.requestAnimationFrame(() => {
      rafId = 0;
      resizeToContent();
    });
  }

  function resizeToContent(): void {
    const width = clamp(Math.round(window.innerWidth || 380), 320, 440);
    const height = clamp(Math.ceil(el.scrollHeight || el.getBoundingClientRect().height), 100, 520);
    if (width === lastWidth && height === lastHeight) return;
    lastWidth = width;
    lastHeight = height;
    void windowResizePopup(width, height).catch(() => {
      lastWidth = 0;
      lastHeight = 0;
    });
  }

  copyBtn.addEventListener("click", copyContent);
  closeBtn.addEventListener("click", hide);

  window.addEventListener("keydown", (e) => {
    if (e.key === "Escape") {
      e.preventDefault();
      hide();
    } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "c") {
      const selection = window.getSelection()?.toString();
      if (!selection) {
        e.preventDefault();
        copyContent();
      }
    } else if (!e.ctrlKey && !e.metaKey && !e.altKey && !e.isComposing) {
      const key = e.key.toLowerCase();
      if (key === "s") {
        e.preventDefault();
        if (e.repeat) return;
        card.saveWord();
      } else if (key === "p") {
        e.preventDefault();
        if (e.repeat) return;
        card.playAudio();
      }
    }
  });

  const observer = new ResizeObserver(() => scheduleResize());
  observer.observe(el);
  observer.observe(card.element);

  void (async () => {
    try {
      await onPopupUpdated((p) => {
        if (!acceptPayload(p)) return;
        receivedEvent = true;
        popupEventVersion++;
      });
    } catch (err) {
      toast(`监听查询更新失败：${errorDetail(err)}`, "error");
      return;
    }
    try {
      const p = await popupGetPayload();
      if (receivedEvent) return;
      if (p) acceptPayload(p);
      else {
        updateSource(null);
        card.update({
          requestId: 0,
          query: "",
          intent: "empty",
          loading: false,
          word: null,
          translation: null,
          savedInVocab: false,
          error: "none",
          errorMessage: "",
          source: "",
          usAudio: true,
        });
        scheduleResize();
      }
    } catch (err) {
      if (receivedEvent) return;
      card.update({
        requestId: -++syntheticSeq,
        query: "",
        intent: "empty",
        loading: false,
        word: null,
        translation: null,
        savedInVocab: false,
        error: "network",
        errorMessage: `获取查询结果失败：${errorDetail(err)}`,
        source: "",
        usAudio: true,
      });
      scheduleResize();
    }
  })();
}
