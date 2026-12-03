import { useMemo, type ReactNode } from "react";
import { useLogState } from "../features/results/useLog";
import { usePushedState, useReconciledState } from "../hooks/usePushedState";
import { events } from "../interop/api";
import type {
  AppInfo,
  InputSnapshot,
  ResultsSnapshot,
  RunSnapshot,
  SettingsSnapshot,
} from "../types/domain";
import { AppStateContext, type AppStateContextValue } from "./appStateContext";

/**
 * Single app-level store holding all host-owned snapshots and push subscriptions (`app.info`, `files`, `settings`,
 * `results`, `run`, and `log`). Mounted above `Shell` so screen switches share live state with zero flicker or duplicate RPCs.
 */
export function AppStateProvider({ children }: { children: ReactNode }) {
  // The version never changes while the app runs, so nothing is pushed for it.
  const { state: info } = usePushedState<AppInfo>("app", "info", null);
  const { state: filesState, failed: filesFailed, apply: applyFiles, refresh: refreshFiles } = useReconciledState<InputSnapshot>(
    "files",
    "get",
    events.filesChanged,
  );
  const { state: settingsState, failed: settingsFailed, apply: applySettings, refresh: refreshSettings } = useReconciledState<SettingsSnapshot>(
    "settings",
    "get",
    events.settingsChanged,
  );
  const { state: resultsState, failed: resultsFailed, refresh: refreshResults } = useReconciledState<ResultsSnapshot>(
    "results",
    "summary",
    events.resultsChanged,
  );
  const { state: runState, failed: runFailed, refresh: refreshRun } = useReconciledState<RunSnapshot>(
    "run",
    "get",
    events.runChanged,
  );
  const log = useLogState();

  const value = useMemo<AppStateContextValue>(
    () => ({
      info,
      files: { state: filesState, failed: filesFailed, apply: applyFiles, refresh: refreshFiles },
      settings: { state: settingsState, failed: settingsFailed, apply: applySettings, refresh: refreshSettings },
      results: { state: resultsState, failed: resultsFailed, refresh: refreshResults },
      run: { state: runState, failed: runFailed, refresh: refreshRun },
      log,
    }),
    [
      info,
      filesState,
      filesFailed,
      applyFiles,
      refreshFiles,
      settingsState,
      settingsFailed,
      applySettings,
      refreshSettings,
      resultsState,
      resultsFailed,
      refreshResults,
      runState,
      runFailed,
      refreshRun,
      log,
    ],
  );

  return <AppStateContext.Provider value={value}>{children}</AppStateContext.Provider>;
}
