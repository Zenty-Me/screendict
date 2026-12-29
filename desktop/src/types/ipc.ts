export type ErrorCode =
  | "none"
  | "network"
  | "timeout"
  | "parse"
  | "notFound"
  | "rateLimited"
  | "ocrEmpty"
  | "ocrUnavailable"
  | "audioUnavailable"
  | "keyPoisoned"
  | "httpRejected"
  | "authFailed"
  | "configInvalid";

export type LookupIntent = "empty" | "word" | "sentence";

export type TranslationProviderKind = "google" | "youdao" | "openai";

export interface TextPair {
  text: string;
  meaning: string;
}

export interface Rect {
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface WordEntry {
  word: string;
  usPhone: string;
  ukPhone: string;
  definitions: string[];
  forms: TextPair[];
  examples: TextPair[];
  synonyms: string[];
  phrases: TextPair[];
}

export interface VocabItem {
  word: string;
  phone: string;
  definitions: string[];
  context: string;
  addedAt: string;
  ease: number;
  interval: number;
  due: string;
  reps: number;
  lapses: number;
  hasBeenGraded: boolean;
}

export interface DailyUsage {
  day: string;
  newUsed: number;
  reviewUsed: number;
}

export interface GradeSnapshot {
  item: VocabItem;
  usage: DailyUsage;
}

export interface GradeReceipt {
  before: GradeSnapshot;
  after: VocabItem;
  usage: DailyUsage;
}

export interface AppSettings {
  hotkeyModifiers: number;
  hotkeyVk: number;
  quickHotkeyModifiers: number;
  quickHotkeyVk: number;
  reviewAutoAudio: boolean;
  dailyNewLimit: number;
  dailyReviewLimit: number;
  usAudio: boolean;
  outfoxSearchUserId: string;
  allowStaleCache: boolean;
  runAtStartup: boolean;
  quickLauncherX: number | null;
  quickLauncherY: number | null;
  translationProvider: TranslationProviderKind | string;
  openAiBaseUrl: string;
  openAiApiKey: string;
  openAiModel: string;
  openAiTimeoutMs: number;
}

export interface SelectionPayload {
  frameId: string;
  frameUrl: string;
  width: number;
  height: number;
  originX: number;
  originY: number;
  dpiScale: number;
}

export interface LookupPayload {
  requestId: number;
  query: string;
  intent: LookupIntent;
  loading: boolean;
  word: WordEntry | null;
  translation: string | null;
  savedInVocab: boolean;
  error: ErrorCode;
  errorMessage: string;
  source: string;
  usAudio: boolean;
}

export interface InPlaceBlockView {
  src: string;
  translation: string;
  bounds: Rect;
  lineHeight: number;
  backgroundRgba: [number, number, number, number];
  foregroundRgba: [number, number, number, number];
}

export interface InPlacePayload {
  requestId: number;
  cropId: string;
  cropUrl: string;
  cropWidth: number;
  cropHeight: number;
  dpiScale: number;
  loading: boolean;
  blocks: InPlaceBlockView[];
  sourceText: string;
  translatedText: string;
  error: ErrorCode;
  errorMessage: string;
  source: string;
}

export interface ReviewSessionPayload {
  dueItems: VocabItem[];
  totalDue: number;
  totalVocab: number;
  usage: DailyUsage;
  dailyNewLimit: number;
  dailyReviewLimit: number;
  reviewAutoAudio: boolean;
  usAudio: boolean;
  readOnly?: boolean;
  loadError?: string;
}

export interface GradePreviewResult {
  hardDays: number;
  goodDays: number;
  easyDays: number;
}

export interface AudioUrlResult {
  url: string | null;
  error: ErrorCode;
  errorMessage: string;
}

export interface AppInfo {
  version: string;
  ocrLanguage: string;
  ocrLanguages: string[];
  dataDir: string;
}

export interface OpenAiTestResult {
  ok: boolean;
  translation: string;
  errorMessage: string;
  elapsedMs: number;
}

export interface UpdateCheckResult {
  currentVersion: string;
  latestVersion: string;
  hasUpdate: boolean;
  releaseUrl: string;
  releaseNotes: string;
  canAutoUpdate: boolean;
}

export interface QuickOpenedEvent {
  usAudio: boolean;
}

export interface SettingsTabEvent {
  tab: "general" | "hotkeys" | "translation";
  autoCheckUpdate?: boolean;
}

export type ViewName =
  | "selection"
  | "popup"
  | "inplace"
  | "quick"
  | "review"
  | "settings";
