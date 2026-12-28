import { playWordAudio, vocabDelete, vocabSave } from "../api/ipc";
import type { LookupPayload, TextPair, WordEntry } from "../types/ipc";
import {
  copyText,
  errorDetail,
  errorText,
  h,
  iconSvg,
  providerLabel,
  toast,
} from "./helpers";

const ICON_STAR =
  '<path d="M12 2.5l2.94 5.96 6.56.95-4.75 4.63 1.12 6.54L12 17.5l-5.87 3.08 1.12-6.54L2.5 9.41l6.56-.95L12 2.5z"/>';
const ICON_SPEAKER =
  '<path d="M11 5L6 9H2v6h4l5 4V5z"/><path d="M15.54 8.46a5 5 0 0 1 0 7.07"/><path d="M19.07 4.93a10 10 0 0 1 0 14.14"/>';
const ICON_CHEVRON = '<path d="M6 9l6 6 6-6"/>';
const ICON_COPY =
  '<rect x="9" y="9" width="11" height="11" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/>';
const ICON_ALERT = '<circle cx="12" cy="12" r="9"/><path d="M12 8v5"/><path d="M12 16.5h.01"/>';
const ICON_REFRESH =
  '<path d="M21 12a9 9 0 1 1-2.64-6.36"/><path d="M21 3v6h-6"/>';

export interface LookupCardOptions {
  retry?: () => void;
  onLayoutChange?: () => void;
}

export class LookupCard {
  readonly element: HTMLElement;
  private payload: LookupPayload | null = null;
  private key = "";
  private expanded = false;
  private saving = false;
  private savedOverride: { requestId: number; saved: boolean } | null = null;
  private copyTimer: number | null = null;

  constructor(private readonly options: LookupCardOptions = {}) {
    this.element = h("div", "lookup-card");
  }

  update(payload: LookupPayload): void {
    const key = `${payload.requestId}:${payload.query}:${payload.intent}`;
    if (key !== this.key) {
      this.key = key;
      this.expanded = false;
      this.savedOverride = null;
    }
    this.payload = payload;
    this.render();
  }

  destroy(): void {
    if (this.copyTimer !== null) {
      window.clearTimeout(this.copyTimer);
      this.copyTimer = null;
    }
  }

  toggleSave(): void {
    void this.handleSave(false);
  }

  saveWord(): void {
    void this.handleSave(true);
  }

  playAudio(): void {
    const p = this.payload;
    if (!p?.word) return;
    void this.playAudioFor(p, p.usAudio);
  }

  private isSaved(p: LookupPayload): boolean {
    if (this.savedOverride && this.savedOverride.requestId === p.requestId) {
      return this.savedOverride.saved;
    }
    return p.savedInVocab;
  }

  private render(): void {
    const p = this.payload;
    this.element.replaceChildren();
    if (!p) {
      this.element.className = "lookup-card";
      return;
    }
    if (p.loading) {
      this.element.className = "lookup-card is-loading";
      this.element.appendChild(this.buildLoading(p));
    } else if (p.error !== "none") {
      this.element.className = "lookup-card is-error";
      this.element.appendChild(this.buildError(p));
    } else if (p.word) {
      this.element.className = "lookup-card is-word";
      this.element.appendChild(this.buildWord(p, p.word));
    } else if (p.translation !== null) {
      this.element.className = "lookup-card is-sentence";
      this.element.appendChild(this.buildSentence(p));
    } else {
      this.element.className = "lookup-card is-empty";
      const empty = h("div", "lookup-empty");
      empty.append(
        iconSvg(ICON_ALERT, 18),
        h("span", "", p.query.trim() ? "未查到相关释义" : "请输入要查询的内容"),
      );
      this.element.appendChild(empty);
    }
    this.options.onLayoutChange?.();
  }

  private buildLoading(p: LookupPayload): HTMLElement {
    const wrap = h("div", "lookup-loading");
    const head = h("div", "loading-head");
    head.append(h("span", "spinner"), h("span", "loading-text", p.query.trim() ? `正在查询「${p.query.trim()}」…` : "正在查询…"));
    wrap.appendChild(head);
    for (const cls of ["skeleton skeleton-title", "skeleton skeleton-line", "skeleton skeleton-line short"]) {
      wrap.appendChild(h("div", cls));
    }
    return wrap;
  }

  private buildError(p: LookupPayload): HTMLElement {
    const wrap = h("div", "lookup-error");
    const msg = h("div", "error-message");
    msg.append(iconSvg(ICON_ALERT, 18), h("span", "", errorText(p.error, p.errorMessage)));
    wrap.appendChild(msg);
    if (!p.query.trim()) {
      wrap.appendChild(h("div", "lookup-inline-empty", "请重新框选"));
      return wrap;
    }
    if (this.options.retry) {
      const retry = h("button", "btn btn-secondary btn-sm lookup-retry-btn");
      retry.type = "button";
      retry.append(iconSvg(ICON_REFRESH, 14), h("span", "", "重试"));
      retry.addEventListener("click", () => this.options.retry?.());
      wrap.appendChild(retry);
    }
    return wrap;
  }

  private buildWord(p: LookupPayload, word: WordEntry): HTMLElement {
    const wrap = h("div", "lookup-word");
    const head = h("div", "lookup-head");
    const title = h("div", "lookup-word-title", word.word);
    title.title = word.word;
    head.appendChild(title);

    const saved = this.isSaved(p);
    const saveBtn = h("button", `lookup-save-btn${saved ? " is-saved" : ""}`);
    saveBtn.type = "button";
    saveBtn.disabled = this.saving;
    saveBtn.title = saved ? "从词库移除" : "收藏到词库";
    saveBtn.append(iconSvg(ICON_STAR, 15), h("span", "", saved ? "已收藏" : "收藏"));
    saveBtn.addEventListener("click", () => this.toggleSave());
    head.appendChild(saveBtn);
    wrap.appendChild(head);

    const phones = h("div", "phonetics");
    const entries: Array<{ tag: string; phone: string; us: boolean }> = [
      { tag: "美", phone: word.usPhone, us: true },
      { tag: "英", phone: word.ukPhone, us: false },
    ];
    for (const entry of entries) {
      const pill = h("button", "phonetic-pill");
      pill.type = "button";
      pill.title = `播放${entry.us ? "美式" : "英式"}发音`;
      pill.append(
        h("span", "phonetic-tag", entry.tag),
        h("span", "phonetic-text", entry.phone ? `/${entry.phone}/` : "—"),
        iconSvg(ICON_SPEAKER, 14),
      );
      pill.addEventListener("click", () => void this.playAudioFor(p, entry.us));
      phones.appendChild(pill);
    }
    wrap.appendChild(phones);

    if (word.definitions.length > 0) {
      const defs = h("ul", "lookup-defs");
      for (const def of word.definitions) {
        defs.appendChild(h("li", "", def));
      }
      wrap.appendChild(defs);
    } else {
      wrap.appendChild(h("div", "lookup-inline-empty", "暂无释义"));
    }

    const hasMore =
      word.forms.length > 0 ||
      word.phrases.length > 0 ||
      word.synonyms.length > 0 ||
      word.examples.length > 0;
    if (hasMore) {
      const moreBtn = h("button", `lookup-more-btn${this.expanded ? " is-open" : ""}`);
      moreBtn.type = "button";
      moreBtn.setAttribute("aria-expanded", String(this.expanded));
      moreBtn.append(
        h("span", "", this.expanded ? "收起" : "更多释义"),
        iconSvg(ICON_CHEVRON, 14),
      );
      moreBtn.addEventListener("click", () => {
        this.expanded = !this.expanded;
        this.render();
      });
      wrap.appendChild(moreBtn);
      if (this.expanded) {
        wrap.appendChild(this.buildExtra(word));
      }
    }
    return wrap;
  }

  private buildExtra(word: WordEntry): HTMLElement {
    const extra = h("div", "lookup-extra");
    if (word.forms.length > 0) {
      extra.appendChild(this.buildPairSection("词形变化", word.forms));
    }
    if (word.phrases.length > 0) {
      extra.appendChild(this.buildPairSection("短语", word.phrases));
    }
    if (word.synonyms.length > 0) {
      const sec = h("div", "extra-section");
      sec.appendChild(h("div", "extra-title", "同义词"));
      const chips = h("div", "chip-list");
      for (const syn of word.synonyms) {
        chips.appendChild(h("span", "chip", syn));
      }
      sec.appendChild(chips);
      extra.appendChild(sec);
    }
    if (word.examples.length > 0) {
      const sec = h("div", "extra-section");
      sec.appendChild(h("div", "extra-title", "双语例句"));
      const list = h("div", "example-list");
      for (const ex of word.examples) {
        const item = h("div", "example-item");
        item.append(h("div", "example-text", ex.text));
        if (ex.meaning) item.append(h("div", "example-meaning", ex.meaning));
        list.appendChild(item);
      }
      sec.appendChild(list);
      extra.appendChild(sec);
    }
    return extra;
  }

  private buildPairSection(title: string, pairs: TextPair[]): HTMLElement {
    const sec = h("div", "extra-section");
    sec.appendChild(h("div", "extra-title", title));
    const list = h("div", "pair-list");
    for (const pair of pairs) {
      const row = h("div", "pair-row");
      row.append(h("span", "pair-text", pair.text));
      if (pair.meaning) row.append(h("span", "pair-meaning", pair.meaning));
      list.appendChild(row);
    }
    sec.appendChild(list);
    return sec;
  }

  private buildSentence(p: LookupPayload): HTMLElement {
    const wrap = h("div", "lookup-sentence");
    const text = h("div", "sentence-text", p.translation ?? "");
    wrap.appendChild(text);

    const foot = h("div", "sentence-foot");
    const badge = providerLabel(p.source);
    if (badge) {
      foot.appendChild(h("span", "provider-badge", badge));
    } else {
      foot.appendChild(h("span", ""));
    }

    const copyBtn = h("button", "copy-btn");
    copyBtn.type = "button";
    copyBtn.append(iconSvg(ICON_COPY, 14), h("span", "", "复制"));
    copyBtn.addEventListener("click", () => void this.handleCopy(copyBtn, p.translation ?? ""));
    foot.appendChild(copyBtn);
    wrap.appendChild(foot);
    return wrap;
  }

  private async handleCopy(btn: HTMLButtonElement, text: string): Promise<void> {
    const ok = await copyText(text);
    if (!ok) {
      toast("复制失败，请手动复制", "error");
      return;
    }
    const label = btn.querySelector("span:last-child");
    if (label) label.textContent = "已复制";
    btn.classList.add("is-copied");
    if (this.copyTimer !== null) window.clearTimeout(this.copyTimer);
    this.copyTimer = window.setTimeout(() => {
      if (label) label.textContent = "复制";
      btn.classList.remove("is-copied");
      this.copyTimer = null;
    }, 1200);
  }

  private async playAudioFor(p: LookupPayload, us: boolean): Promise<void> {
    const word = p.word?.word ?? p.query.trim();
    if (!word) return;
    try {
      const ok = await playWordAudio(word, us);
      if (!ok) toast("暂无发音音频或加载失败", "error");
    } catch (err) {
      toast(`发音加载失败：${errorDetail(err)}`, "error");
    }
  }

  private async handleSave(keepIfSaved: boolean): Promise<void> {
    const p = this.payload;
    const word = p?.word;
    if (!p || !word || this.saving) return;
    const wasSaved = this.isSaved(p);
    if (wasSaved && keepIfSaved) {
      toast("已在词库中", "info");
      return;
    }
    this.saving = true;
    this.render();
    try {
      let ok = false;
      if (wasSaved) {
        ok = await vocabDelete(word.word);
      } else {
        ok = await vocabSave(
          word.word,
          word.usPhone || word.ukPhone,
          word.definitions,
          p.query.trim(),
        );
      }
      if (ok) {
        this.savedOverride = { requestId: p.requestId, saved: !wasSaved };
        toast(wasSaved ? "已移出词库" : "已收藏到词库", "success");
      } else if (wasSaved) {
        this.savedOverride = { requestId: p.requestId, saved: false };
        toast("该词已不在词库中", "info");
      } else {
        toast("收藏失败，请稍后重试", "error");
      }
    } catch (err) {
      toast(`操作失败：${errorDetail(err)}`, "error");
    } finally {
      this.saving = false;
      this.render();
    }
  }
}
