import {
  onReviewPrefsUpdated,
  onReviewRefresh,
  playWordAudio,
  reviewGetSession,
  reviewGrade,
  reviewPreviewGrades,
  reviewUndo,
  vocabDelete,
  vocabList,
  windowHide,
} from "../api/ipc";
import {
  errorDetail,
  formatDays,
  formatDue,
  h,
  iconSvg,
  toast,
} from "../components/helpers";
import type {
  GradePreviewResult,
  GradeSnapshot,
  ReviewSessionPayload,
  VocabItem,
} from "../types/ipc";

const ICON_SPEAKER =
  '<path d="M11 5L6 9H2v6h4l5 4V5z"/><path d="M15.54 8.46a5 5 0 0 1 0 7.07"/><path d="M19.07 4.93a10 10 0 0 1 0 14.14"/>';
const ICON_SEARCH =
  '<circle cx="11" cy="11" r="7"/><path d="M21 21l-4.35-4.35"/>';
const ICON_UNDO =
  '<path d="M9 14L4 9l5-5"/><path d="M4 9h10a6 6 0 0 1 0 12h-3"/>';
const ICON_TRASH =
  '<path d="M3 6h18"/><path d="M8 6V4a1 1 0 0 1 1-1h6a1 1 0 0 1 1 1v2"/><path d="M19 6l-1 14a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2L5 6"/><path d="M10 11v6"/><path d="M14 11v6"/>';
const ICON_REFRESH =
  '<path d="M21 12a9 9 0 1 1-2.64-6.36"/><path d="M21 3v6h-6"/>';

type Tab = "review" | "vocab";

interface RepracticeEntry {
  addedAt: string;
  item: VocabItem;
  day: string;
}

interface UndoEntry {
  snapshot: GradeSnapshot;
  key: string;
  previousRepractice: RepracticeEntry | null;
}

function normalizeWordKey(raw: string): string {
  let text = raw.normalize("NFC").replace(/\r\n/g, "\n").replace(/\r/g, "\n");
  let prev = text;
  do {
    prev = text;
    text = text.replace(/([A-Za-z])-\s*\n\s*([A-Za-z])/g, "$1$2");
  } while (text !== prev);
  text = text
    .split("\n")
    .map((line) => line.trim())
    .filter((line) => line.length > 0)
    .join(" ")
    .replace(/\s+/g, " ")
    .trim()
    .replace(/[\u2018\u2019\u02bc]/g, "'");
  if (!text) return "";
  return text.replace(/^[\p{P}\p{S}]+|[\p{P}\p{S}]+$/gu, "").toLowerCase();
}

export function mountReview(root: HTMLElement): void {
  root.replaceChildren();
  const el = h("div", "review-root");

  const header = h("header", "review-header");
  const brand = h("div", "review-brand");
  brand.append(h("span", "brand-dot"), h("span", "brand-name", "ScreenDict 复习"));
  const tabs = h("div", "tabs");
  const reviewTab = h("button", "tab is-active", "今日复习");
  reviewTab.type = "button";
  const vocabTab = h("button", "tab", "词库管理");
  vocabTab.type = "button";
  tabs.append(reviewTab, vocabTab);
  header.append(brand, tabs);

  const main = h("main", "review-main");

  const reviewPane = h("section", "review-pane");
  const topRow = h("div", "review-top");
  const dueBlock = h("div", "due-block");
  const dueCount = h("span", "due-count", "0");
  const dueLabel = h("span", "due-label", "待复习");
  const totalVocabEl = h("span", "total-vocab", "");
  dueBlock.append(dueCount, dueLabel, totalVocabEl);
  const undoBtn = h("button", "btn btn-secondary btn-sm undo-btn");
  undoBtn.type = "button";
  undoBtn.append(iconSvg(ICON_UNDO, 14), h("span", "", "撤销 (Ctrl+Z)"));
  topRow.append(dueBlock, undoBtn);

  const quotaGrid = h("div", "quota-grid");
  function buildQuota(label: string, cls: string) {
    const box = h("div", "quota-item");
    const head = h("div", "quota-head");
    head.append(h("span", "quota-label", label));
    const text = h("span", "quota-text", "0 / 0");
    head.appendChild(text);
    const bar = h("div", "progress");
    const fill = h("div", `progress-fill ${cls}`);
    bar.appendChild(fill);
    box.append(head, bar);
    quotaGrid.appendChild(box);
    return { fill, text };
  }
  const newQuota = buildQuota("每日新词", "is-new");
  const reviewQuota = buildQuota("每日复习", "is-review");

  const readOnlyBanner = h("div", "review-banner is-hidden");
  const cardHost = h("div", "review-card-host");
  reviewPane.append(topRow, quotaGrid, cardHost);

  const vocabPane = h("section", "vocab-pane is-hidden");
  const searchWrap = h("div", "vocab-search-wrap");
  searchWrap.appendChild(iconSvg(ICON_SEARCH, 16));
  const searchInput = h("input", "vocab-search");
  searchInput.type = "text";
  searchInput.placeholder = "搜索词库中的单词或释义…";
  searchInput.autocomplete = "off";
  searchInput.spellcheck = false;
  searchWrap.appendChild(searchInput);
  const vocabListEl = h("div", "vocab-list");
  vocabPane.append(searchWrap, vocabListEl);

  main.append(readOnlyBanner, reviewPane, vocabPane);
  el.append(header, main);
  root.appendChild(el);

  let activeTab: Tab = "review";
  let session: ReviewSessionPayload | null = null;
  let loadingSession = true;
  let sessionError: string | null = null;
  let currentWord = "";
  let revealed = false;
  let preview: GradePreviewResult | null = null;
  let previewLoading = false;
  let previewSeq = 0;
  let sessionSeq = 0;
  let busy = false;
  let currentRefreshSeq: number | null = null;
  let refreshQueued = false;
  const undoStack: UndoEntry[] = [];
  const repractice = new Map<string, RepracticeEntry>();
  let sessionDay = "";

  let vocabItems: VocabItem[] = [];
  let vocabLoading = false;
  let vocabError: string | null = null;
  let vocabSeq = 0;
  let vocabSearchTimer: number | null = null;
  const deletingWords = new Set<string>();

  function syncDay(day: string): void {
    if (day === sessionDay) return;
    sessionDay = day;
    repractice.clear();
    undoStack.length = 0;
  }

  function isActiveRepracticeCard(key: string, addedAt: string): boolean {
    const entry = repractice.get(key);
    return !!entry && entry.addedAt === addedAt && entry.day === sessionDay;
  }

  function mergeActiveRepractice(dueItems: VocabItem[]): VocabItem[] {
    const queued = new Set(
      dueItems.map((item) => `${normalizeWordKey(item.word)}\u0000${item.addedAt}`),
    );
    const extras: VocabItem[] = [];
    for (const [key, entry] of repractice) {
      if (entry.day !== sessionDay) continue;
      if (!queued.has(`${key}\u0000${entry.addedAt}`)) {
        extras.push(entry.item);
      }
    }
    return extras.length === 0 ? dueItems : [...dueItems, ...extras];
  }

  function playAudio(word: string): void {
    const us = session?.usAudio ?? true;
    void playWordAudio(word, us)
      .then((ok) => {
        if (!ok) toast("暂无发音音频或加载失败", "error");
      })
      .catch((err) => toast(`发音加载失败：${errorDetail(err)}`, "error"));
  }

  function renderReview(): void {
    const s = session;
    dueCount.textContent = String(s?.totalDue ?? 0);
    totalVocabEl.textContent = s ? `词库共 ${s.totalVocab} 词` : "";
    undoBtn.disabled = undoStack.length === 0 || busy;
    if (s?.readOnly) {
      readOnlyBanner.textContent = s.loadError || "词库文件读取失败，当前为只读模式";
      readOnlyBanner.classList.remove("is-hidden");
    } else {
      readOnlyBanner.classList.add("is-hidden");
    }

    if (s) {
      const newPct = s.dailyNewLimit > 0 ? Math.min(100, (s.usage.newUsed / s.dailyNewLimit) * 100) : 0;
      const reviewPct =
        s.dailyReviewLimit > 0 ? Math.min(100, (s.usage.reviewUsed / s.dailyReviewLimit) * 100) : 0;
      newQuota.fill.style.width = `${newPct}%`;
      newQuota.text.textContent = `${s.usage.newUsed} / ${s.dailyNewLimit}`;
      reviewQuota.fill.style.width = `${reviewPct}%`;
      reviewQuota.text.textContent = `${s.usage.reviewUsed} / ${s.dailyReviewLimit}`;
    } else {
      newQuota.fill.style.width = "0%";
      newQuota.text.textContent = "0 / 0";
      reviewQuota.fill.style.width = "0%";
      reviewQuota.text.textContent = "0 / 0";
    }

    cardHost.replaceChildren();

    if (loadingSession && !s) {
      const box = h("div", "review-state");
      box.append(h("span", "spinner"), h("span", "", "正在加载复习计划…"));
      cardHost.appendChild(box);
      return;
    }

    if (sessionError && !s) {
      const box = h("div", "review-state is-error");
      box.append(h("span", "", `加载复习计划失败：${sessionError}`));
      const retry = h("button", "btn btn-secondary btn-sm");
      retry.type = "button";
      retry.append(iconSvg(ICON_REFRESH, 14), h("span", "", "重试"));
      retry.addEventListener("click", () => void loadSession(true));
      box.appendChild(retry);
      cardHost.appendChild(box);
      return;
    }

    if (!s) return;

    const item = s.dueItems[0];
    if (!item) {
      const done = h("div", "review-done");
      if (s.readOnly) {
        done.append(
          h("div", "done-title", "当前为只读模式"),
          h("div", "done-sub", "词库文件读取失败，暂时无法展示待复习单词。"),
        );
      } else if (s.totalVocab === 0) {
        done.append(
          h("div", "done-title", "词库还是空的"),
          h("div", "done-sub", "在查词卡片中点击「收藏」，即可在这里进行间隔复习。"),
        );
      } else if (s.totalDue > 0) {
        done.append(
          h("div", "done-title", "今日复习额度已用完"),
          h("div", "done-sub", `还有 ${s.totalDue} 个待复习单词，明天再来或调整每日复习上限。`),
        );
      } else {
        done.append(
          h("div", "done-icon", "✓"),
          h("div", "done-title", "今日复习已完成"),
          h("div", "done-sub", "待复习单词已全部完成，可切换到「词库管理」查看收藏。"),
        );
      }
      cardHost.appendChild(done);
      return;
    }

    const card = h("div", `review-card${busy ? " is-busy" : ""}`);
    const head = h("div", "review-card-head");
    const wordWrap = h("div", "review-word-wrap");
    wordWrap.appendChild(h("div", "review-word", item.word));
    const phoneRow = h("div", "review-phone-row");
    if (item.phone) {
      phoneRow.appendChild(h("span", "review-phone", `/${item.phone}/`));
    }
    const audioBtn = h("button", "phonetic-pill audio-pill");
    audioBtn.type = "button";
    audioBtn.title = "播放发音";
    audioBtn.append(h("span", "", "发音"), iconSvg(ICON_SPEAKER, 14));
    audioBtn.addEventListener("click", () => playAudio(item.word));
    phoneRow.appendChild(audioBtn);
    wordWrap.appendChild(phoneRow);
    head.appendChild(wordWrap);
    card.appendChild(head);

    if (!revealed) {
      const revealBtn = h("button", "btn btn-primary reveal-btn", "显示释义 (Space)");
      revealBtn.type = "button";
      revealBtn.disabled = busy;
      revealBtn.addEventListener("click", reveal);
      card.appendChild(revealBtn);
    } else {
      const answer = h("div", "review-answer");
      if (item.definitions.length > 0) {
        const defs = h("ul", "lookup-defs review-defs");
        for (const def of item.definitions) {
          defs.appendChild(h("li", "", def));
        }
        answer.appendChild(defs);
      } else {
        answer.appendChild(h("div", "lookup-inline-empty", "暂无释义"));
      }
      if (item.context.trim()) {
        const ctx = h("div", "review-context");
        ctx.append(h("div", "context-label", "语境"), h("div", "context-text", item.context));
        answer.appendChild(ctx);
      }

      const gradeRow = h("div", "grade-row");
      const grades: Array<{
        key: string;
        label: string;
        q: number;
        cls: string;
        days: () => number | null;
      }> = [
        {
          key: "1",
          label: "重来",
          q: 1,
          cls: "grade-again",
          days: () => preview?.hardDays ?? null,
        },
        {
          key: "2",
          label: "模糊",
          q: 3,
          cls: "grade-fuzzy",
          days: () => preview?.goodDays ?? null,
        },
        {
          key: "3",
          label: "认识",
          q: 5,
          cls: "grade-known",
          days: () => preview?.easyDays ?? null,
        },
      ];
      for (const g of grades) {
        const btn = h("button", `grade-btn ${g.cls}`);
        btn.type = "button";
        btn.disabled = busy;
        const days = g.days();
        const interval = previewLoading ? "…" : days !== null ? formatDays(days) : "—";
        btn.append(
          h("span", "grade-key", g.key),
          h("span", "grade-label", g.label),
          h("span", "grade-interval", interval),
        );
        btn.addEventListener("click", () => void grade(g.q));
        gradeRow.appendChild(btn);
      }
      answer.appendChild(gradeRow);
      card.appendChild(answer);
    }

    cardHost.appendChild(card);
  }

  async function loadPreview(word: string): Promise<void> {
    const seq = ++previewSeq;
    previewLoading = true;
    preview = null;
    renderReview();
    try {
      const res = await reviewPreviewGrades(word);
      if (seq !== previewSeq) return;
      preview = res;
    } catch (err) {
      if (seq !== previewSeq) return;
      console.warn("review_preview_grades failed", err);
      preview = null;
    }
    if (seq === previewSeq) {
      previewLoading = false;
      renderReview();
    }
  }

  function applySession(next: ReviewSessionPayload, forceReset = false): void {
    syncDay(next.usage.day);
    const nextWord = next.dueItems[0]?.word ?? "";
    if (forceReset || nextWord !== currentWord) {
      currentWord = nextWord;
      revealed = false;
      preview = null;
      previewSeq++;
      previewLoading = false;
    }
    session = next;
    loadingSession = false;
    sessionError = null;
    renderReview();
    if (activeTab === "vocab") renderVocab();
    if (nextWord) {
      void loadPreview(nextWord);
    } else {
      previewLoading = false;
    }
  }

  async function loadSession(showLoading: boolean): Promise<void> {
    const seq = ++sessionSeq;
    if (showLoading && !session) {
      loadingSession = true;
      sessionError = null;
      renderReview();
    }
    try {
      const next = await reviewGetSession();
      if (seq !== sessionSeq) return;
      applySession(next);
    } catch (err) {
      if (seq !== sessionSeq) return;
      const msg = errorDetail(err);
      if (session) {
        toast(`刷新复习计划失败：${msg}`, "error");
      } else {
        loadingSession = false;
        sessionError = msg;
        renderReview();
      }
    }
  }

  function applyRefreshedSession(next: ReviewSessionPayload, vocab: VocabItem[]): void {
    syncDay(next.usage.day);
    const vocabByKey = new Map<string, VocabItem>();
    for (const item of vocab) {
      vocabByKey.set(normalizeWordKey(item.word), item);
    }
    for (const [key, entry] of repractice) {
      const fresh = vocabByKey.get(key);
      if (!fresh || fresh.addedAt !== entry.addedAt) {
        repractice.delete(key);
        continue;
      }
      repractice.set(key, {
        addedAt: entry.addedAt,
        item: fresh,
        day: sessionDay,
      });
    }
    applySession({ ...next, dueItems: mergeActiveRepractice(next.dueItems) });
  }

  async function refreshSession(): Promise<void> {
    if (busy) {
      refreshQueued = true;
      return;
    }
    undoStack.length = 0;
    const seq = ++sessionSeq;
    currentRefreshSeq = seq;
    try {
      const [next, vocab] = await Promise.all([reviewGetSession(), vocabList()]);
      if (seq !== sessionSeq || busy) return;
      applyRefreshedSession(next, vocab);
    } catch (err) {
      if (seq !== sessionSeq || busy) return;
      const msg = errorDetail(err);
      if (session) {
        toast(`刷新复习计划失败：${msg}`, "error");
      } else {
        loadingSession = false;
        sessionError = msg;
        renderReview();
      }
    } finally {
      if (currentRefreshSeq === seq) {
        currentRefreshSeq = null;
      }
    }
  }

  function reveal(): void {
    if (!session || revealed || busy) return;
    const item = session.dueItems[0];
    if (!item) return;
    revealed = true;
    renderReview();
    if (session.reviewAutoAudio) playAudio(item.word);
  }

  async function grade(q: number): Promise<void> {
    if (!session || busy) return;
    const item = session.dueItems[0];
    if (!item) return;
    const key = normalizeWordKey(item.word);
    const activeRepractice = isActiveRepracticeCard(key, item.addedAt);
    const previousRepractice = repractice.get(key) ?? null;
    if (currentRefreshSeq !== null && currentRefreshSeq === sessionSeq) {
      refreshQueued = true;
    }
    currentRefreshSeq = null;
    sessionSeq++;
    busy = true;
    renderReview();
    try {
      const receipt = await reviewGrade(
        item.word,
        q,
        !activeRepractice,
        item.addedAt,
        sessionDay,
      );
      const dayRolled = receipt.usage.day !== sessionDay;
      if (dayRolled) syncDay(receipt.usage.day);
      undoStack.push({
        snapshot: receipt.before,
        key,
        previousRepractice:
          dayRolled || !previousRepractice ? null : { ...previousRepractice },
      });
      if (q === 1) {
        repractice.set(key, {
          addedAt: item.addedAt,
          item: receipt.after,
          day: sessionDay,
        });
      } else {
        repractice.delete(key);
      }
      const remaining = session.dueItems.slice(1);
      if (q === 1) {
        remaining.splice(Math.min(2, remaining.length), 0, receipt.after);
      }
      let nextSession: ReviewSessionPayload = {
        ...session,
        dueItems: remaining,
        totalDue: activeRepractice ? session.totalDue : Math.max(0, session.totalDue - 1),
        usage: receipt.usage,
      };
      if (remaining.length === 0) {
        try {
          nextSession = await reviewGetSession();
        } catch (err) {
          toast(`刷新复习计划失败：${errorDetail(err)}`, "error");
        }
      }
      applySession(nextSession, true);
    } catch (err) {
      const msg = errorDetail(err);
      toast(`评分失败：${msg}`, "error");
      if (msg.includes("日期") || msg.includes("变更")) {
        refreshQueued = true;
      }
    } finally {
      busy = false;
      renderReview();
      if (refreshQueued) {
        refreshQueued = false;
        void refreshSession();
      }
    }
  }

  async function undo(): Promise<void> {
    if (undoStack.length === 0 || busy) return;
    const entry = undoStack[undoStack.length - 1];
    if (currentRefreshSeq !== null && currentRefreshSeq === sessionSeq) {
      refreshQueued = true;
    }
    currentRefreshSeq = null;
    sessionSeq++;
    busy = true;
    renderReview();
    try {
      const next = await reviewUndo(entry.snapshot);
      undoStack.pop();
      const dayChanged = next.usage.day !== sessionDay;
      syncDay(next.usage.day);
      if (!dayChanged && entry.previousRepractice) {
        repractice.set(entry.key, { ...entry.previousRepractice, day: sessionDay });
      } else {
        repractice.delete(entry.key);
      }
      applySession({ ...next, dueItems: mergeActiveRepractice(next.dueItems) }, true);
    } catch (err) {
      const msg = errorDetail(err);
      toast(`撤销失败：${msg}`, "error");
      if (msg.includes("昨天") || msg.includes("跨日")) {
        undoStack.length = 0;
        repractice.clear();
        refreshQueued = false;
        void loadSession(false);
      }
    } finally {
      busy = false;
      renderReview();
      if (refreshQueued) {
        refreshQueued = false;
        void refreshSession();
      }
    }
  }

  async function removeVocab(word: string): Promise<void> {
    if (deletingWords.has(word)) return;
    deletingWords.add(word);
    try {
      const ok = await vocabDelete(word);
      if (ok) {
        toast(`已删除「${word}」`, "success");
        undoStack.length = 0;
        repractice.delete(normalizeWordKey(word));
        renderReview();
        void loadVocab(searchInput.value, false);
        void refreshSession();
      } else {
        toast("删除失败，请稍后重试", "error");
      }
    } catch (err) {
      toast(`删除失败：${errorDetail(err)}`, "error");
    } finally {
      deletingWords.delete(word);
    }
  }

  function renderVocab(): void {
    vocabListEl.replaceChildren();
    if (vocabLoading) {
      const box = h("div", "review-state");
      box.append(h("span", "spinner"), h("span", "", "正在加载词库…"));
      vocabListEl.appendChild(box);
      return;
    }
    if (vocabError) {
      const box = h("div", "review-state is-error");
      box.append(h("span", "", `加载词库失败：${vocabError}`));
      const retry = h("button", "btn btn-secondary btn-sm");
      retry.type = "button";
      retry.append(iconSvg(ICON_REFRESH, 14), h("span", "", "重试"));
      retry.addEventListener("click", () => void loadVocab(searchInput.value, true));
      box.appendChild(retry);
      vocabListEl.appendChild(box);
      return;
    }
    if (vocabItems.length === 0) {
      const query = searchInput.value.trim();
      const box = h("div", "review-state");
      const emptyText = query
        ? `未找到匹配「${query}」的词条`
        : session?.readOnly
          ? session.loadError || "词库文件读取失败，当前为只读模式"
          : "词库为空，在查词卡片中点击收藏即可加入。";
      box.append(h("span", "", emptyText));
      vocabListEl.appendChild(box);
      return;
    }

    for (const item of vocabItems) {
      const row = h("div", "vocab-item");
      const main = h("div", "vocab-main");
      const head = h("div", "vocab-item-head");
      head.appendChild(h("span", "vocab-word", item.word));
      if (item.phone) {
        head.appendChild(h("span", "vocab-phone", `/${item.phone}/`));
      }
      main.appendChild(head);
      if (item.definitions.length > 0) {
        main.appendChild(h("div", "vocab-defs", item.definitions.join("；")));
      }
      const meta = h(
        "div",
        "vocab-meta",
        `下次复习：${formatDue(item.due)} · 已复习 ${item.reps} 次`,
      );
      main.appendChild(meta);

      const actions = h("div", "vocab-actions");
      const audioBtn = h("button", "icon-btn");
      audioBtn.type = "button";
      audioBtn.title = "播放发音";
      audioBtn.appendChild(iconSvg(ICON_SPEAKER, 15));
      audioBtn.addEventListener("click", () => playAudio(item.word));

      const delBtn = h("button", "icon-btn danger");
      delBtn.type = "button";
      delBtn.title = "从词库删除";
      delBtn.disabled = deletingWords.has(item.word);
      delBtn.appendChild(iconSvg(ICON_TRASH, 15));
      delBtn.addEventListener("click", () => void removeVocab(item.word));

      actions.append(audioBtn, delBtn);
      row.append(main, actions);
      vocabListEl.appendChild(row);
    }
  }

  async function loadVocab(query: string, showLoading: boolean): Promise<void> {
    const seq = ++vocabSeq;
    if (showLoading) {
      vocabLoading = true;
      vocabError = null;
      renderVocab();
    }
    try {
      const items = await vocabList(query.trim() || undefined);
      if (seq !== vocabSeq) return;
      vocabItems = items;
      vocabLoading = false;
      vocabError = null;
      renderVocab();
    } catch (err) {
      if (seq !== vocabSeq) return;
      vocabLoading = false;
      vocabError = errorDetail(err);
      renderVocab();
    }
  }

  function switchTab(tab: Tab): void {
    activeTab = tab;
    reviewTab.classList.toggle("is-active", tab === "review");
    vocabTab.classList.toggle("is-active", tab === "vocab");
    reviewPane.classList.toggle("is-hidden", tab !== "review");
    vocabPane.classList.toggle("is-hidden", tab !== "vocab");
    if (tab === "vocab") {
      void loadVocab(searchInput.value, vocabItems.length === 0);
    }
  }

  reviewTab.addEventListener("click", () => switchTab("review"));
  vocabTab.addEventListener("click", () => switchTab("vocab"));
  undoBtn.addEventListener("click", () => void undo());

  searchInput.addEventListener("input", () => {
    if (vocabSearchTimer !== null) window.clearTimeout(vocabSearchTimer);
    vocabSearchTimer = window.setTimeout(() => {
      vocabSearchTimer = null;
      void loadVocab(searchInput.value, false);
    }, 150);
  });

  window.addEventListener("keydown", (e) => {
    const target = e.target as HTMLElement | null;
    const typing =
      !!target &&
      (target.tagName === "INPUT" ||
        target.tagName === "TEXTAREA" ||
        target.isContentEditable);
    if (typing) {
      if (target === searchInput && e.key === "Enter" && !e.isComposing) {
        e.preventDefault();
        if (vocabSearchTimer !== null) {
          window.clearTimeout(vocabSearchTimer);
          vocabSearchTimer = null;
        }
        void loadVocab(searchInput.value, true);
      }
      return;
    }
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "z") {
      e.preventDefault();
      void undo();
      return;
    }
    if (e.key === "Escape") {
      e.preventDefault();
      void windowHide("review").catch((err) =>
        toast(`关闭失败：${errorDetail(err)}`, "error"),
      );
      return;
    }
    if (activeTab !== "review") return;
    if (e.ctrlKey || e.metaKey || e.altKey) return;
    if (e.key === " " || e.key === "Enter") {
      e.preventDefault();
      if (!revealed) reveal();
      return;
    }
    if (e.key.toLowerCase() === "p") {
      e.preventDefault();
      const item = session?.dueItems[0];
      if (item) playAudio(item.word);
      return;
    }
    if (!session || !revealed) return;
    if (e.key === "1") {
      e.preventDefault();
      void grade(1);
    } else if (e.key === "2") {
      e.preventDefault();
      void grade(3);
    } else if (e.key === "3") {
      e.preventDefault();
      void grade(5);
    }
  });

  renderReview();
  renderVocab();
  void loadSession(true);

  void onReviewRefresh(() => {
    void refreshSession();
    if (activeTab === "vocab") {
      void loadVocab(searchInput.value, false);
    }
  }).catch((err) => {
    toast(`监听复习刷新失败：${errorDetail(err)}`, "error");
  });

  void onReviewPrefsUpdated((prefs) => {
    if (!session) return;
    session.reviewAutoAudio = prefs.reviewAutoAudio;
    session.usAudio = prefs.usAudio;
  }).catch((err) => {
    toast(`监听复习偏好更新失败：${errorDetail(err)}`, "error");
  });
}
