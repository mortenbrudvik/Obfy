import { createContext, useContext } from "react";
import type { Held } from "../features/results/logModel";
import type {
  AppInfo,
  InputSnapshot,
  LogLine,
  ResultsSnapshot,
  RunSnapshot,
  SettingsSnapshot,
} from "../types/domain";

export interface PushedSlice<T> {
  state: T | null;
  failed: boolean;
  refresh: (force?: boolean) => Promise<T | null>;
}

export interface MutableSlice<T> extends PushedSlice<T> {
  apply: (next: T) => void;
}

export type RunSlice = PushedSlice<RunSnapshot>;

export interface LogSlice {
  lines: LogLine[];
  trimmed: number;
  loadError: string | null;
  apply: (change: (held: Held) => Held, options?: { clearLoadError?: boolean }) => void;
  refresh: () => Promise<void>;
}

export interface AppStateContextValue {
  info: AppInfo | null;
  files: MutableSlice<InputSnapshot>;
  settings: MutableSlice<SettingsSnapshot>;
  results: PushedSlice<ResultsSnapshot>;
  run: RunSlice;
  log: LogSlice;
}

export const AppStateContext = createContext<AppStateContextValue | null>(null);

/** Reads the app-level state context when mounted inside `AppStateProvider`, or `null` in standalone unit tests. */
export function useOptionalAppState(): AppStateContextValue | null {
  return useContext(AppStateContext);
}

/** Reads the app-level state context; throws if mounted outside `AppStateProvider`. */
export function useAppState(): AppStateContextValue {
  const ctx = useContext(AppStateContext);
  if (!ctx) throw new Error("useAppState must be used within AppStateProvider");
  return ctx;
}
