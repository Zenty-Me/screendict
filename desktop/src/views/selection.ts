import {
  onSelectionUpdated,
  selectionCancel,
  selectionGetPayload,
  selectionSubmit,
} from "../api/ipc";
import { errorDetail, h } from "../components/helpers";
import type { SelectionPayload } from "../types/ipc";

export function mountSelection(root: HTMLElement): void {
  root.replaceChildren();
  const el = h("div", "selection-root");
  const img = h("img", "selection-frame");
  img.draggable = false;
  img.alt = "";

  const crosshair = h("div", "selection-crosshair is-hidden");
  const dimTop = h("div", "selection-dim");
  const dimBottom = h("div", "selection-dim");
  const dimLeft = h("div", "selection-dim");
  const dimRight = h("div", "selection-dim");
  const selBox = h("div", "selection-box is-hidden");
  const badge = h("div", "selection-badge is-hidden");
  const hint = h("div", "selection-hint", "拖动框选要翻译的区域 · 右键或 Esc 取消");
  const errorBox = h("div", "selection-error is-hidden");

  el.append(
    img,
    crosshair,
    dimTop,
    dimBottom,
    dimLeft,
    dimRight,
    selBox,
    badge,
    hint,
    errorBox,
  );
  root.appendChild(el);

  let payload: SelectionPayload | null = null;
  let imageReady = false;
  let dragging = false;
  let submitting = false;
  let startX = 0;
  let startY = 0;
  let curX = 0;
  let curY = 0;

  function scaleX(): number {
    const rect = img.getBoundingClientRect();
    const width = rect.width || window.innerWidth || 1;
    return payload ? payload.width / width : 1;
  }

  function scaleY(): number {
    const rect = img.getBoundingClientRect();
    const height = rect.height || window.innerHeight || 1;
    return payload ? payload.height / height : 1;
  }

  function selectionCssRect(): { x: number; y: number; w: number; h: number } {
    const x = Math.min(startX, curX);
    const y = Math.min(startY, curY);
    return { x, y, w: Math.abs(curX - startX), h: Math.abs(curY - startY) };
  }

  function setRectStyle(node: HTMLElement, x: number, y: number, w: number, h: number): void {
    node.style.left = `${x}px`;
    node.style.top = `${y}px`;
    node.style.width = `${w}px`;
    node.style.height = `${h}px`;
  }

  function resetSelection(): void {
    dragging = false;
    selBox.classList.add("is-hidden");
    badge.classList.add("is-hidden");
    dimTop.style.cssText = "left:0;top:0;width:100%;height:100%";
    dimBottom.style.cssText = "display:none";
    dimLeft.style.cssText = "display:none";
    dimRight.style.cssText = "display:none";
  }

  function hideSelectionBox(): void {
    selBox.classList.add("is-hidden");
    badge.classList.add("is-hidden");
  }

  function renderSelection(): void {
    const { x, y, w, h } = selectionCssRect();
    if (w <= 0 || h <= 0) {
      hideSelectionBox();
      return;
    }
    const vw = el.clientWidth;
    const vh = el.clientHeight;
    const sx = scaleX();
    const sy = scaleY();

    selBox.classList.remove("is-hidden");
    setRectStyle(selBox, x, y, w, h);

    setRectStyle(dimTop, 0, 0, vw, Math.max(0, y));
    setRectStyle(dimBottom, 0, y + h, vw, Math.max(0, vh - (y + h)));
    setRectStyle(dimLeft, 0, y, Math.max(0, x), h);
    setRectStyle(dimRight, x + w, y, Math.max(0, vw - (x + w)), h);
    dimTop.style.display = "";
    dimBottom.style.display = "";
    dimLeft.style.display = "";
    dimRight.style.display = "";

    const physW = Math.round(w * sx);
    const physH = Math.round(h * sy);
    badge.textContent = `${physW} × ${physH}`;
    badge.classList.remove("is-hidden");
    const badgeW = 96;
    const badgeH = 26;
    const bx = Math.min(Math.max(8, x + w + 8), Math.max(8, vw - badgeW - 8));
    const by = y + h + 8 + badgeH > vh - 8 ? Math.max(8, y - badgeH - 8) : y + h + 8;
    badge.style.left = `${bx}px`;
    badge.style.top = `${by}px`;
  }

  function showError(message: string): void {
    errorBox.textContent = message;
    errorBox.classList.remove("is-hidden");
  }

  function clearError(): void {
    errorBox.classList.add("is-hidden");
  }

  function applyPayload(next: SelectionPayload): void {
    if (payload?.frameId !== next.frameId) {
      imageReady = false;
    }
    payload = next;
    submitting = false;
    hint.textContent = "拖动框选要翻译的区域 · 右键或 Esc 取消";
    hint.classList.remove("is-hidden");
    clearError();
    resetSelection();
    crosshair.classList.add("is-hidden");
    img.dataset.frameId = next.frameId;
    img.src = next.frameUrl;
    img.classList.remove("is-hidden");
  }

  function cancel(): void {
    void selectionCancel(payload?.frameId).catch((err) =>
      showError(`取消失败：${errorDetail(err)}`),
    );
  }

  img.addEventListener("load", () => {
    if (!payload || img.dataset.frameId !== payload.frameId) return;
    imageReady = true;
    clearError();
  });
  img.addEventListener("error", () => {
    if (!payload || img.dataset.frameId !== payload.frameId) return;
    imageReady = false;
    showError("无法加载截屏画面，请按 Esc 取消后重试");
  });

  el.addEventListener("pointerdown", (e) => {
    if (e.button !== 0 || submitting || !payload || !imageReady) return;
    e.preventDefault();
    dragging = true;
    crosshair.classList.add("is-hidden");
    startX = e.clientX;
    startY = e.clientY;
    curX = e.clientX;
    curY = e.clientY;
    renderSelection();
  });

  window.addEventListener("pointermove", (e) => {
    if (!dragging && !submitting) {
      crosshair.style.transform = `translate3d(${e.clientX}px, ${e.clientY}px, 0)`;
      crosshair.classList.remove("is-hidden");
    }
    if (!dragging) return;
    curX = e.clientX;
    curY = e.clientY;
    renderSelection();
  });

  window.addEventListener("pointerleave", () => {
    crosshair.classList.add("is-hidden");
  });

  window.addEventListener("pointerup", (e) => {
    if (!dragging) return;
    if (e.button !== 0) return;
    dragging = false;
    curX = e.clientX;
    curY = e.clientY;
    const { x, y, w, h } = selectionCssRect();
    if (w < 4 || h < 4) {
      resetSelection();
      return;
    }
    if (!payload || !imageReady || submitting) {
      resetSelection();
      return;
    }
    const sx = scaleX();
    const sy = scaleY();
    const left = Math.max(0, Math.min(payload.width - 1, Math.round(x * sx)));
    const top = Math.max(0, Math.min(payload.height - 1, Math.round(y * sy)));
    const right = Math.max(left + 1, Math.min(payload.width, Math.round((x + w) * sx)));
    const bottom = Math.max(top + 1, Math.min(payload.height, Math.round((y + h) * sy)));
    const rect = { x: left, y: top, width: right - left, height: bottom - top };

    const submittedFrameId = payload.frameId;
    submitting = true;
    hint.textContent = "正在识别选区文字…";
    void selectionSubmit(submittedFrameId, rect).catch((err) => {
      if (payload?.frameId !== submittedFrameId) return;
      submitting = false;
      hint.textContent = "拖动框选要翻译的区域 · 右键或 Esc 取消";
      resetSelection();
      showError(`提交选区失败：${errorDetail(err)}`);
    });
  });

  el.addEventListener("contextmenu", (e) => {
    e.preventDefault();
    cancel();
  });

  window.addEventListener("keydown", (e) => {
    if (e.key === "Escape") {
      e.preventDefault();
      cancel();
    }
  });

  resetSelection();
  img.classList.add("is-hidden");
  hint.textContent = "正在准备截屏…";

  let receivedEvent = false;
  void (async () => {
    try {
      await onSelectionUpdated((p) => {
        receivedEvent = true;
        applyPayload(p);
      });
    } catch (err) {
      showError(`监听截屏更新失败：${errorDetail(err)}`);
      return;
    }
    try {
      const p = await selectionGetPayload();
      if (receivedEvent) return;
      if (p) applyPayload(p);
      else showError("未获取到截屏数据，请按 Esc 取消后重试");
    } catch (err) {
      if (!receivedEvent) showError(`获取截屏失败：${errorDetail(err)}`);
    }
  })();
}
