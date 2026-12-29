import { invoke } from "@tauri-apps/api/core";
import { listen, type UnlistenFn } from "@tauri-apps/api/event";
import type {
  AppInfo,
  AppSettings,
  AudioUrlResult,
  GradePreviewResult,
  GradeReceipt,
  GradeSnapshot,
  InPlacePayload,
  LookupPayload,
  OpenAiTestResult,
  QuickOpenedEvent,
  Rect,
  ReviewSessionPayload,
  SelectionPayload,
  SettingsTabEvent,
  UpdateCheckResult,
  VocabItem,
} from "../types/ipc";

export interface LookupTextArgs {
  text: string;
  forceSentence: boolean;
  targetWindow: string;
  useCache?: boolean;
  expectedRequestId?: number;
}

export function selectionGetPayload(): Promise<SelectionPayload | null> {
  return invoke<SelectionPayload | null>("selection_get_payload");
}

export function selectionSubmit(frameId: string, rect: Rect): Promise<void> {
  return invoke<void>("selection_submit", { frameId, rect });
}

export function selectionCancel(frameId?: string): Promise<void> {
  return invoke<void>("selection_cancel", { frameId });
}

export function popupGetPayload(): Promise<LookupPayload | null> {
  return invoke<LookupPayload | null>("popup_get_payload");
}

export function lookupText(args: LookupTextArgs): Promise<LookupPayload> {
  return invoke<LookupPayload>("lookup_text", { ...args });
}

export function lookupCancel(): Promise<void> {
  return invoke<void>("lookup_cancel");
}

export function windowHide(label: string, requestId?: number): Promise<void> {
  return invoke<void>("window_hide", { label, requestId });
}

export function windowResizePopup(width: number, height: number): Promise<void> {
  return invoke<void>("window_resize_popup", { width, height });
}

export function windowResizeQuick(height: number): Promise<void> {
  return invoke<void>("window_resize_quick", { height });
}

export function quickSavePosition(x: number, y: number): Promise<void> {
  return invoke<void>("quick_save_position", { x, y });
}

export function inplaceGetPayload(): Promise<InPlacePayload | null> {
  return invoke<InPlacePayload | null>("inplace_get_payload");
}

export function inplaceRetry(
  expectedRequestId: number,
  cropId: string,
): Promise<void> {
  return invoke<void>("inplace_retry", { expectedRequestId, cropId });
}

export function audioGetUrl(word: string, us?: boolean): Promise<AudioUrlResult> {
  return invoke<AudioUrlResult>("audio_get_url", { word, us });
}

export function vocabSave(
  word: string,
  phone: string,
  definitions: string[],
  context: string,
): Promise<boolean> {
  return invoke<boolean>("vocab_save", { word, phone, definitions, context });
}

export function vocabDelete(word: string): Promise<boolean> {
  return invoke<boolean>("vocab_delete", { word });
}

export function vocabIsSaved(word: string): Promise<boolean> {
  return invoke<boolean>("vocab_is_saved", { word });
}

export function vocabList(query?: string): Promise<VocabItem[]> {
  return invoke<VocabItem[]>("vocab_list", { query });
}

export function reviewGetSession(): Promise<ReviewSessionPayload> {
  return invoke<ReviewSessionPayload>("review_get_session");
}

export function reviewPreviewGrades(word: string): Promise<GradePreviewResult> {
  return invoke<GradePreviewResult>("review_preview_grades", { word });
}

export function reviewGrade(
  word: string,
  q: number,
  countQuota: boolean,
  expectedAddedAt?: string,
  sessionDay?: string,
): Promise<GradeReceipt> {
  return invoke<GradeReceipt>("review_grade", {
    word,
    q,
    countQuota,
    expectedAddedAt,
    sessionDay,
  });
}

export function reviewUndo(snapshot: GradeSnapshot): Promise<ReviewSessionPayload> {
  return invoke<ReviewSessionPayload>("review_undo", { snapshot });
}

export function settingsGet(): Promise<AppSettings> {
  return invoke<AppSettings>("settings_get");
}

export function settingsSave(settings: AppSettings): Promise<AppSettings> {
  return invoke<AppSettings>("settings_save", { settings });
}

export function settingsGetInfo(): Promise<AppInfo> {
  return invoke<AppInfo>("settings_get_info");
}

export function settingsTestOpenAi(
  baseUrl: string,
  apiKey: string,
  model: string,
  timeoutMs: number,
): Promise<OpenAiTestResult> {
  return invoke<OpenAiTestResult>("settings_test_openai", {
    baseUrl,
    apiKey,
    model,
    timeoutMs,
  });
}

export function updateCheck(): Promise<UpdateCheckResult> {
  return invoke<UpdateCheckResult>("update_check");
}

export function updateInstall(): Promise<void> {
  return invoke<void>("update_install");
}

export function openExternalUrl(url: string): Promise<void> {
  return invoke<void>("open_external_url", { url });
}

function subscribe<T>(event: string, handler: (payload: T) => void): Promise<UnlistenFn> {
  return listen<T>(event, (e) => handler(e.payload));
}

export function onSelectionUpdated(
  handler: (payload: SelectionPayload) => void,
): Promise<UnlistenFn> {
  return subscribe("selection:updated", handler);
}

export function onPopupUpdated(handler: (payload: LookupPayload) => void): Promise<UnlistenFn> {
  return subscribe("popup:updated", handler);
}

export function onInPlaceUpdated(handler: (payload: InPlacePayload) => void): Promise<UnlistenFn> {
  return subscribe("inplace:updated", handler);
}

export function onQuickOpened(handler: (payload: QuickOpenedEvent) => void): Promise<UnlistenFn> {
  return subscribe("quick:opened", handler);
}

export function onQuickHidden(handler: () => void): Promise<UnlistenFn> {
  return subscribe<null>("quick:hidden", () => handler());
}

export function onReviewRefresh(handler: () => void): Promise<UnlistenFn> {
  return subscribe<null>("review:refresh", () => handler());
}

export function onReviewPrefsUpdated(
  handler: (prefs: { reviewAutoAudio: boolean; usAudio: boolean }) => void,
): Promise<UnlistenFn> {
  return subscribe("review:prefs-updated", handler);
}

export function onSettingsTab(handler: (payload: SettingsTabEvent) => void): Promise<UnlistenFn> {
  return subscribe("settings:tab", handler);
}

let currentAudio: HTMLAudioElement | null = null;
let audioRequestSeq = 0;

/** Stops the current pronunciation and plays the requested word's audio. */
export async function playWordAudio(word: string, us?: boolean): Promise<boolean> {
  stopWordAudio();
  const mySeq = ++audioRequestSeq;
  const result = await audioGetUrl(word, us);
  if (mySeq !== audioRequestSeq) return false;
  if (!result.url) return false;
  const audio = new Audio(result.url);
  currentAudio = audio;
  audio.addEventListener("ended", () => {
    if (currentAudio === audio) currentAudio = null;
  });
  try {
    await audio.play();
    return true;
  } catch {
    if (currentAudio === audio) currentAudio = null;
    return false;
  }
}

export function stopWordAudio(): void {
  audioRequestSeq++;
  if (!currentAudio) return;
  currentAudio.pause();
  currentAudio.removeAttribute("src");
  currentAudio = null;
}
