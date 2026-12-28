import "./styles/tokens.css";
import "./styles/base.css";
import type { ViewName } from "./types/ipc";
import { mountInPlace } from "./views/inplace";
import { mountPopup } from "./views/popup";
import { mountQuick } from "./views/quick";
import { mountReview } from "./views/review";
import { mountSelection } from "./views/selection";
import { mountSettings } from "./views/settings";

const MOUNTERS: Record<ViewName, (root: HTMLElement) => void> = {
  selection: mountSelection,
  popup: mountPopup,
  inplace: mountInPlace,
  quick: mountQuick,
  review: mountReview,
  settings: mountSettings,
};

function resolveView(): ViewName {
  const raw = new URLSearchParams(window.location.search).get("view");
  if (raw && Object.prototype.hasOwnProperty.call(MOUNTERS, raw)) {
    return raw as ViewName;
  }
  return "settings";
}

const view = resolveView();
document.body.dataset.view = view;
document.body.classList.add(`view-${view}`);

const app = document.getElementById("app");
if (app) {
  MOUNTERS[view](app);
}
