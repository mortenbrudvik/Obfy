import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useAppAction } from "../../hooks/useAppAction";
import { useWebViewEvent } from "../../hooks/useWebViewEvent";
import { api, events } from "../../interop/api";
import { failure } from "../../interop/errorMessage";
import { useOptionalAppState, type LogSlice } from "../../state/appStateContext";
import { strings } from "../../strings";
import type { LogAppended, LogLine, LogSnapshot } from "../../types/domain";
import { appendBatch, emptyLog, replaceLog, type Held } from "./logModel";

export interface UseLog {
  /** The latest lines the page keeps (see `MAX_LOG_LINES`), oldest first. */
  lines: LogLine[];
  /** How many older lines the page let go of to stay within that bound. */
  trimmed: number;
  /** Why reading the initial log failed, until cleared or reloaded. */
  loadError: string | null;
  /** Why the last clear failed, until the next one. */
  error: string | null;
  clear: () => Promise<void>;
}

/**
 * Shared log subscription + `log.get` loader used by `AppStateProvider` and as a standalone fallback for `useLog`.
 * Pass `enabled = false` when reading from `AppStateProvider` to avoid duplicate RPCs and event listeners.
 */
export function useLogState(enabled = true): LogSlice {
  const [held, setHeld] = useState<Held>(emptyLog);
  const [loadError, setLoadError] = useState<string | null>(null);
  const loaded = useRef(false);
  const early = useRef<((held: Held) => Held)[]>([]);
  const mountedRef = useRef(true);
  const loadSeqRef = useRef(0);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  const apply = useCallback((change: (held: Held) => Held, options?: { clearLoadError?: boolean }) => {
    if (options?.clearLoadError) setLoadError(null);
    if (loaded.current) setHeld(change);
    else early.current.push(change);
  }, []);

  const loadFromHost = useCallback(async (isActive: () => boolean) => {
    const seq = ++loadSeqRef.current;
    try {
      const initial = await api.log.get();
      if (!isActive() || loadSeqRef.current !== seq) return;
      loaded.current = true;
      setLoadError(null);
      const pending = early.current;
      early.current = [];
      setHeld((current) => pending.reduce((acc, change) => change(acc), initial ? replaceLog(current, initial) : current));
    } catch (err) {
      if (!isActive() || loadSeqRef.current !== seq) return;
      loaded.current = true;
      setLoadError(failure(strings.results.logView.loadFailed, err));
      const pending = early.current;
      early.current = [];
      setHeld((current) => pending.reduce((acc, change) => change(acc), current));
    }
  }, []);

  useEffect(() => {
    if (!enabled) return;
    let cancelled = false;
    loaded.current = false;
    early.current = [];
    void loadFromHost(() => !cancelled && mountedRef.current);
    return () => {
      cancelled = true;
    };
  }, [enabled, loadFromHost]);

  const refresh = useCallback(() => loadFromHost(() => mountedRef.current), [loadFromHost]);

  useWebViewEvent<LogAppended>(enabled ? events.logAppended : null, (batch) =>
    apply((current) => appendBatch(current, batch)),
  );
  useWebViewEvent<LogSnapshot>(enabled ? events.logCleared : null, (snapshot) =>
    apply((current) => replaceLog(current, snapshot), { clearLoadError: true }),
  );

  return useMemo(
    () => ({ lines: held.lines, trimmed: held.trimmed, loadError, apply, refresh }),
    [held.lines, held.trimmed, loadError, apply, refresh],
  );
}

/**
 * The run log: read once with `log.get`, then kept current by `log.appended` (batches of new lines) and `log.cleared`.
 * Consumes the shared `AppStateProvider` slice when mounted inside it, or falls back to a local subscription for standalone tests.
 */
export function useLog(): UseLog {
  const ctx = useOptionalAppState();
  const local = useLogState(!ctx);
  const slice = ctx ? ctx.log : local;

  // A failed clear is shown, not left as an unhandled rejection.
  const [runClear, error] = useAppAction(async () => {
    const snapshot = await api.log.clear();
    slice.apply((current) => replaceLog(current, snapshot), { clearLoadError: true });
  }, strings.results.logView.clearFailed);
  const clear = useCallback(async () => {
    await runClear();
  }, [runClear]);

  return { lines: slice.lines, trimmed: slice.trimmed, loadError: slice.loadError, error, clear };
}
