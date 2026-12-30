import type {
  AboutInfo,
  AnalyzeRisksResult,
  AppInfo,
  DecodeTraceResult,
  ExportResult,
  HardwareIdResult,
  InputSnapshot,
  LicenseKeyPairResult,
  LogSnapshot,
  PickDecodeMapResult,
  PreviewResult,
  ResultsSnapshot,
  RunSnapshot,
  SettingsSnapshot,
  SignLicenseResult,
  SymbolsPage,
  VerifyLicenseResult,
} from "../types/domain";
import { apiClient } from "./WebViewApiClient";

/** The events the host pushes (Obfy.App/AppEvents.cs, Obfy.Interop/IpcNames.cs). */
export const events = {
  appRevealed: "app.revealed",
  settingsChanged: "settings.changed",
  filesChanged: "files.changed",
  logAppended: "log.appended",
  logCleared: "log.cleared",
  resultsChanged: "results.changed",
  runChanged: "run.changed",
  runCompleted: "run.completed",
} as const;

/**
 * The host decompiles the whole output module on every `preview.get`, so a large assembly takes far longer than the
 * handlers that answer in milliseconds. Five minutes still ends a call whose handler hangs.
 */
export const PREVIEW_TIMEOUT_MS = 5 * 60_000;

/** A call that waits on the user (a native file dialog): it may take as long as the user does. */
const forUser = { timeoutMs: null } as const;

function call<T>(service: string, method: string, params: object = {}, options?: { timeoutMs?: number | null }): Promise<T> {
  return apiClient.call<T>(service, method, params, options);
}

/**
 * One typed wrapper per host endpoint (Obfy.Interop/ApiRegistrations.cs), each answering the snapshot the host
 * answers with.
 */
export const api = {
  app: {
    info: () => call<AppInfo>("app", "info"),
    ready: () => call<unknown>("app", "ready"),
    /** Build and runtime facts for the About dialog (AboutInfo). No params. */
    about: () => call<AboutInfo>("app", "about"),
    /**
     * Opens the online guide in the default browser. `topic` is an id from the host's closed set (GuideLinks.cs); an
     * unknown or missing one opens the guide's start. The page never passes a URL: the host builds it.
     */
    openGuide: (topic?: string) => call<unknown>("app", "openGuide", { topic: topic ?? null }),
    /**
     * Opens an allowlisted external link in the default browser. `linkId` is an id from the host's closed set
     * ("repository", "issues", "homepage"); like `openGuide`, the page passes only an id, never a URL.
     */
    openLink: (linkId: string) => call<unknown>("app", "openLink", { linkId }),
    reportError: (screen: string, errorType: string) => call<unknown>("app", "reportError", { screen, errorType }),
  },

  settings: {
    get: () => call<SettingsSnapshot>("settings", "get"),
    /** A patch of `{ "technique.option": value }`; see SettingsSnapshot.techniques for the keys. */
    update: (patch: Record<string, unknown>) => call<SettingsSnapshot>("settings", "update", { patch }),
    applyLevel: (level: string) => call<SettingsSnapshot>("settings", "applyLevel", { level }),
    openConfig: () => call<SettingsSnapshot>("settings", "openConfig", {}, forUser),
    saveConfig: (saveAs = false) => call<SettingsSnapshot>("settings", "saveConfig", { saveAs }, forUser),
    confirmConfigDrop: () => call<SettingsSnapshot>("settings", "confirmConfigDrop"),
    cancelConfigDrop: () => call<SettingsSnapshot>("settings", "cancelConfigDrop"),
    pickSigningKey: () => call<SettingsSnapshot>("settings", "pickSigningKey", {}, forUser),
  },

  files: {
    get: () => call<InputSnapshot>("files", "get"),
    pick: () => call<InputSnapshot>("files", "pick", {}, forUser),
    remove: (id: string) => call<InputSnapshot>("files", "remove", { id }),
    clear: () => call<InputSnapshot>("files", "clear"),
    setIncluded: (id: string, included: boolean) => call<InputSnapshot>("files", "setIncluded", { id, included }),
    reveal: (id: string) => call<InputSnapshot>("files", "reveal", { id }),
    openOutput: () => call<InputSnapshot>("files", "openOutput"),
  },

  output: {
    set: (folder: string) => call<InputSnapshot>("output", "set", { folder }),
    pickFolder: () => call<InputSnapshot>("output", "pickFolder", {}, forUser),
    /** Leave a field out to leave it as it is. */
    setSymbolMap: (change: { enabled?: boolean; path?: string }) => call<InputSnapshot>("output", "setSymbolMap", change),
    pickSymbolMap: () => call<InputSnapshot>("output", "pickSymbolMap", {}, forUser),
  },

  log: {
    get: () => call<LogSnapshot>("log", "get"),
    clear: () => call<LogSnapshot>("log", "clear"),
  },

  results: {
    summary: () => call<ResultsSnapshot>("results", "summary"),
    /** One window of the symbol tree: the roots, or the children of `parentId`, filtered by `text`. */
    symbols: (text: string | null, parentId: string | null, offset: number, limit: number) =>
      call<SymbolsPage>("results", "symbols", { text, parentId, offset, limit }),
    exportMap: () => call<ExportResult>("results", "exportMap", {}, forUser),
    exportReport: () => call<ExportResult>("results", "exportReport", {}, forUser),
    decodeTrace: (stackTrace: string, mapPath?: string | null) =>
      call<DecodeTraceResult>("results", "decodeTrace", { stackTrace, mapPath: mapPath ?? null }),
    pickDecodeMap: () => call<PickDecodeMapResult>("results", "pickDecodeMap", {}, forUser),
    analyzeRisks: () => call<AnalyzeRisksResult>("results", "analyzeRisks"),
  },

  preview: {
    get: (path: string | null) => call<PreviewResult>("preview", "get", { path }, { timeoutMs: PREVIEW_TIMEOUT_MS }),
  },

  run: {
    get: () => call<RunSnapshot>("run", "get"),
    /** Answers at once with the running snapshot; throws with the reason when the run cannot start. */
    start: () => call<RunSnapshot>("run", "start"),
    cancel: () => call<RunSnapshot>("run", "cancel"),
  },

  licensing: {
    generateKeyPair: (keySizeBits = 3072) =>
      call<LicenseKeyPairResult>("licensing", "generateKeyPair", { keySizeBits }),
    sign: (params: {
      privateKeyPem: string;
      product: string;
      customer: string;
      email?: string | null;
      expiresUtc?: string | null;
      maxMajorVersion?: number | null;
      features?: string[];
      hardwareId?: string | null;
    }) => call<SignLicenseResult>("licensing", "sign", params),
    verify: (params: {
      token: string;
      publicKeyPem: string;
      expectedProduct?: string | null;
      requiredFeature?: string | null;
      currentMajorVersion?: number;
      enforceHardwareId?: boolean;
      hardwareSalt?: string | null;
    }) => call<VerifyLicenseResult>("licensing", "verify", params),
    hardwareId: (salt?: string | null) =>
      call<HardwareIdResult>("licensing", "hardwareId", { salt: salt ?? null }),
  },
};
