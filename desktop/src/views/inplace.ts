import {
  inplaceGetPayload,
  inplaceRetry,
  onInPlaceUpdated,
  windowHide,
} from "../api/ipc";
import {
  copyText,
  errorDetail,
  errorText,
  h,
  iconSvg,
  toast,
} from "../components/helpers";
import type { InPlaceBlockView, InPlacePayload } from "../types/ipc";

const ICON_MINUS = '<path d="M5 12h14"/>';
const ICON_PLUS = '<path d="M12 5v14"/><path d="M5 12h14"/>';
const ICON_CLOSE = '<path d="M18 6L6 18"/><path d="M6 6l12 12"/>';
const ICON_COPY =
  '<rect x="9" y="9" width="11" height="11" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/>';
const ICON_REFRESH =
  '<path d="M21 12a9 9 0 1 1-2.64-6.36"/><path d="M21 3v6h-6"/>';

function clamp(value: number, min: number, max: number): number {
  return Math.max(min, Math.min(max, value));
}

function rgba(color: [number, number, number, number]): string {
  const [r, g, b, a] = color;
  return `rgba(${r}, ${g}, ${b}, ${(a / 255).toFixed(3)})`;
}

interface BlockEntry {
  el: HTMLElement;
  block: InPlaceBlockView;
}

export function mountInPlace(root: HTMLElement): void {
  root.replaceChildren();
  const el = h("div", "inplace-root");

  const toolbar = h("div", "inplace-toolbar");
  toolbar.setAttribute("data-tauri-drag-region", "");
  const title = h("div", "inplace-title", "截图翻译");
  title.setAttribute("data-tauri-drag-region", "");
  toolbar.appendChild(title);

  const modeToggle = h("div", "mode-toggle");
  const originalBtn = h("button", "mode-btn", "原文");
  originalBtn.type = "button";
  originalBtn.title = "显示原文 (Tab)";
  const translationBtn = h("button", "mode-btn", "译文");
  translationBtn.type = "button";
  translationBtn.title = "显示译文 (Tab)";
  modeToggle.append(originalBtn, translationBtn);
  toolbar.appendChild(modeToggle);

  const zoomGroup = h("div", "zoom-group");
  const zoomOut = h("button", "icon-btn zoom-btn");
  zoomOut.type = "button";
  zoomOut.title = "缩小";
  zoomOut.appendChild(iconSvg(ICON_MINUS, 14));
  const zoomLabel = h("button", "zoom-label", "100%");
  zoomLabel.type = "button";
  zoomLabel.title = "重置为 100%";
  const zoomIn = h("button", "icon-btn zoom-btn");
  zoomIn.type = "button";
  zoomIn.title = "放大";
  zoomIn.appendChild(iconSvg(ICON_PLUS, 14));
  zoomGroup.append(zoomOut, zoomLabel, zoomIn);
  toolbar.appendChild(zoomGroup);

  const copyBtn = h("button", "toolbar-btn");
  copyBtn.type = "button";
  copyBtn.title = "复制全部译文 (C)";
  copyBtn.append(iconSvg(ICON_COPY, 14), h("span", "", "复制译文"));
  toolbar.appendChild(copyBtn);

  const retryBtn = h("button", "toolbar-btn");
  retryBtn.type = "button";
  retryBtn.title = "重试翻译";
  retryBtn.append(iconSvg(ICON_REFRESH, 14), h("span", "", "重试"));
  toolbar.appendChild(retryBtn);

  const closeBtn = h("button", "icon-btn toolbar-close");
  closeBtn.type = "button";
  closeBtn.title = "关闭 (Esc)";
  closeBtn.appendChild(iconSvg(ICON_CLOSE, 15));
  toolbar.appendChild(closeBtn);

  const errorBanner = h("div", "inplace-error is-hidden");
  const errorTextEl = h("span", "inplace-error-text", "");
  const errorRetry = h("button", "btn btn-danger btn-sm", "重试");
  errorRetry.type = "button";
  errorBanner.append(errorTextEl, errorRetry);

  const stage = h("div", "inplace-stage");
  const crop = h("div", "inplace-crop");
  const img = h("img", "inplace-image");
  img.draggable = false;
  img.alt = "";
  const overlay = h("div", "inplace-overlay");
  const shimmer = h("div", "inplace-shimmer is-hidden");
  shimmer.append(h("span", "spinner spinner-light"), h("span", "", "正在翻译…"));
  crop.append(img, overlay, shimmer);
  stage.appendChild(crop);

  el.append(toolbar, errorBanner, stage);
  root.appendChild(el);

  let payload: InPlacePayload | null = null;
  let showOriginal = false;
  let zoom = 1;
  let entries: BlockEntry[] = [];
  let fitRaf = 0;
  let latestRequestId = 0;
  let currentCropId: string | null = null;
  let retryInFlight = false;

  function hide(): void {
    void windowHide("inplace", payload?.requestId).catch((err) =>
      toast(`关闭失败：${errorDetail(err)}`, "error"),
    );
  }

  function showError(message: string): void {
    errorTextEl.textContent = message;
    errorBanner.classList.remove("is-hidden");
  }

  function hideError(): void {
    errorBanner.classList.add("is-hidden");
  }

  function blockText(block: InPlaceBlockView): string {
    if (showOriginal) return block.src;
    return block.translation || block.src;
  }

  function fitAll(): void {
    fitRaf = 0;
    if (!payload) return;
    const cropHeight = payload.cropHeight || 1;
    const displayHeight = crop.clientHeight || 1;
    const ratio = displayHeight / cropHeight;
    for (const entry of entries) {
      const { el: node, block } = entry;
      const boxW = node.clientWidth;
      const boxH = node.clientHeight;
      if (boxW <= 0 || boxH <= 0) continue;
      const linePx = Math.max(8, block.lineHeight * ratio);
      let size = Math.max(8, Math.min(boxH * 0.82, linePx * 0.82));
      node.style.fontSize = `${size}px`;
      let guard = 0;
      while (
        (node.scrollHeight > boxH + 0.5 || node.scrollWidth > boxW + 0.5) &&
        size > 7 &&
        guard < 60
      ) {
        size = Math.max(7, size - 0.5);
        node.style.fontSize = `${size}px`;
        guard++;
      }
    }
  }

  function scheduleFit(): void {
    if (fitRaf) return;
    fitRaf = window.requestAnimationFrame(fitAll);
  }

  function renderBlocks(): void {
    overlay.replaceChildren();
    entries = [];
    if (!payload) return;
    const cropW = payload.cropWidth || 1;
    const cropH = payload.cropHeight || 1;
    for (const block of payload.blocks) {
      const node = h("div", "inplace-block", blockText(block));
      node.style.left = `${(block.bounds.x / cropW) * 100}%`;
      node.style.top = `${(block.bounds.y / cropH) * 100}%`;
      node.style.width = `${(block.bounds.width / cropW) * 100}%`;
      node.style.height = `${(block.bounds.height / cropH) * 100}%`;
      node.style.background = rgba(block.backgroundRgba);
      node.style.color = rgba(block.foregroundRgba);
      overlay.appendChild(node);
      entries.push({ el: node, block });
    }
    scheduleFit();
  }

  function updateBlockTexts(): void {
    for (const entry of entries) {
      entry.el.textContent = blockText(entry.block);
    }
    scheduleFit();
  }

  function updateShimmer(): void {
    shimmer.classList.toggle("is-hidden", showOriginal || !payload?.loading);
  }

  function updateModeButtons(): void {
    originalBtn.classList.toggle("is-active", showOriginal);
    translationBtn.classList.toggle("is-active", !showOriginal);
    overlay.classList.toggle("is-hidden", showOriginal);
    updateShimmer();
  }

  function applyZoom(): void {
    if (!payload) return;
    const scale = payload.dpiScale > 0 ? payload.dpiScale : 1;
    const baseW = payload.cropWidth / scale;
    const baseH = payload.cropHeight / scale;
    crop.style.width = `${baseW * zoom}px`;
    crop.style.height = `${baseH * zoom}px`;
    zoomLabel.textContent = `${Math.round(zoom * 100)}%`;
    scheduleFit();
  }

  function setZoom(next: number): void {
    zoom = Math.round(clamp(next, 0.5, 2.5) * 100) / 100;
    applyZoom();
  }

  function applyPayload(next: InPlacePayload): void {
    const isNewCrop = next.cropId !== "" && next.cropId !== currentCropId;
    if (next.cropId !== currentCropId) {
      showOriginal = false;
    }
    if (isNewCrop) {
      zoom = 1;
      stage.scrollTo(0, 0);
      currentCropId = next.cropId;
    }
    payload = next;
    updateShimmer();
    if (next.error !== "none") {
      showError(errorText(next.error, next.errorMessage));
    } else {
      hideError();
    }
    if (next.cropUrl && (isNewCrop || img.getAttribute("src") !== next.cropUrl)) {
      img.src = next.cropUrl;
    }
    applyZoom();
    renderBlocks();
    updateModeButtons();
  }

  function acceptPayload(next: InPlacePayload): void {
    if (next.requestId > 0) {
      if (next.requestId < latestRequestId) return;
      latestRequestId = next.requestId;
    }
    retryInFlight = false;
    applyPayload(next);
  }

  function toggleMode(): void {
    showOriginal = !showOriginal;
    updateModeButtons();
    updateBlockTexts();
  }

  function copyAll(): void {
    if (!payload) return;
    const text =
      payload.translatedText.trim() ||
      payload.blocks.map((b) => b.translation).filter(Boolean).join("\n");
    if (!text) {
      toast("暂无译文可复制", "info");
      return;
    }
    void copyText(text).then((ok) => {
      if (ok) toast("已复制全部译文", "success");
      else toast("复制失败，请手动复制", "error");
    });
  }

  function reloadPayload(): void {
    hideError();
    void inplaceGetPayload()
      .then((p) => {
        if (p) acceptPayload(p);
        else showError("未获取到截图翻译数据");
      })
      .catch((err) => {
        showError(`获取截图翻译数据失败：${errorDetail(err)}`);
      });
  }

  function retry(): void {
    if (!payload) {
      reloadPayload();
      return;
    }
    if (retryInFlight) return;
    retryInFlight = true;
    const targetReqId = payload.requestId;
    const targetCropId = payload.cropId;
    payload = { ...payload, loading: true };
    hideError();
    updateShimmer();
    void inplaceRetry(targetReqId, targetCropId)
      .catch((err) => {
        if (
          !payload ||
          payload.requestId !== targetReqId ||
          payload.cropId !== targetCropId
        ) {
          return;
        }
        payload = { ...payload, loading: false };
        updateShimmer();
        showError(`重试失败：${errorDetail(err)}`);
      })
      .finally(() => {
        retryInFlight = false;
      });
  }

  originalBtn.addEventListener("click", () => {
    if (!showOriginal) toggleMode();
  });
  translationBtn.addEventListener("click", () => {
    if (showOriginal) toggleMode();
  });
  zoomOut.addEventListener("click", () => setZoom(zoom - 0.1));
  zoomIn.addEventListener("click", () => setZoom(zoom + 0.1));
  zoomLabel.addEventListener("click", () => setZoom(1));
  copyBtn.addEventListener("click", copyAll);
  retryBtn.addEventListener("click", retry);
  errorRetry.addEventListener("click", retry);
  closeBtn.addEventListener("click", hide);

  stage.addEventListener(
    "wheel",
    (e) => {
      e.preventDefault();
      setZoom(zoom + (e.deltaY < 0 ? 0.1 : -0.1));
    },
    { passive: false },
  );

  img.addEventListener("error", () => {
    showError("无法加载截屏图片");
  });

  window.addEventListener("keydown", (e) => {
    if (e.key === "Escape") {
      e.preventDefault();
      hide();
    } else if (e.key === "Tab" && !e.ctrlKey && !e.altKey && !e.metaKey) {
      e.preventDefault();
      toggleMode();
    } else if (e.key.toLowerCase() === "c" && !e.ctrlKey && !e.metaKey && !e.altKey) {
      e.preventDefault();
      copyAll();
    }
  });

  window.addEventListener("resize", scheduleFit);

  updateModeButtons();
  applyZoom();

  let receivedEvent = false;
  void (async () => {
    try {
      await onInPlaceUpdated((p) => {
        receivedEvent = true;
        acceptPayload(p);
      });
    } catch (err) {
      showError(`监听翻译更新失败：${errorDetail(err)}`);
      return;
    }
    try {
      const p = await inplaceGetPayload();
      if (receivedEvent) return;
      if (p) acceptPayload(p);
      else showError("未获取到截图翻译数据");
    } catch (err) {
      if (!receivedEvent) showError(`获取截图翻译数据失败：${errorDetail(err)}`);
    }
  })();
}
