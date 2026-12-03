import { useCallback, useEffect, useRef, useState } from "react";
import { apiClient } from "../interop/WebViewApiClient";
import { useWebViewEvent } from "./useWebViewEvent";

/** How long to wait before reading once more after the first read failed (the host may still be starting). */
export const READ_RETRY_DELAY_MS = 1000;

/** The revision a snapshot carries (every state the host pushes has one, except the app info), if it has one. */
function revisionOf(snapshot: unknown): number | null {
  const revision = (snapshot as { revision?: unknown } | null)?.revision;
  return typeof revision === "number" ? revision : null;
}

/** A push or reply is stale when it reflects an older revision than the snapshot held: it was sent before it and overtaken on the way. */
function isStale(held: unknown, incoming: unknown): boolean {
  const heldRevision = revisionOf(held);
  const incomingRevision = revisionOf(incoming);
  return heldRevision !== null && incomingRevision !== null && incomingRevision < heldRevision;
}

export interface ReconciledState<T> {
  state: T | null;
  failed: boolean;
  /** Applies an RPC reply when it is not older than the snapshot already held. */
  apply: (next: T) => void;
  /** Re-reads `service.method` and reconciles any strictly newer revision, or replaces equal/newer revisions when `force` is true while still rejecting strictly older ones. */
  refresh: (force?: boolean) => Promise<T | null>;
}

/**
 * Shared state reconciliation for a host-owned snapshot: reads `service.method` once on mount (retrying once on
 * failure), subscribes to `event` when non-null, and reconciles out-of-order pushes or RPC replies by revision.
 * Pass `enabled = false` when consuming a parent store slice so hooks stay unconditional with zero duplicate calls.
 */
export function useReconciledState<T>(
  service: string,
  method: string,
  event: string | null,
  enabled = true,
): ReconciledState<T> {
  const [state, setState] = useState<T | null>(null);
  const [readFailed, setReadFailed] = useState(false);
  // A pushed state or RPC reply is always newer than the initial read started on mount, even if that read finishes later.
  const pushed = useRef(false);
  const stateRef = useRef<T | null>(null);

  useEffect(() => {
    if (!enabled) return;
    let cancelled = false;
    let retry: ReturnType<typeof setTimeout> | undefined;
    pushed.current = false;

    const read = (attempt: number) => {
      apiClient
        .call<T | null>(service, method, {})
        .then((initial) => {
          if (!cancelled && !pushed.current && initial) {
            stateRef.current = initial;
            setState(initial);
          }
        })
        .catch(() => {
          if (cancelled || pushed.current) return;
          if (attempt === 1) {
            retry = setTimeout(() => {
              if (!cancelled && !pushed.current) read(2);
            }, READ_RETRY_DELAY_MS);
          } else {
            setReadFailed(true);
          }
        });
    };
    read(1);

    return () => {
      cancelled = true;
      clearTimeout(retry);
    };
  }, [service, method, enabled]);

  useWebViewEvent<T>(enabled ? event : null, (changed) => {
    pushed.current = true;
    const held = stateRef.current;
    stateRef.current = isStale(held, changed) ? held : changed;
    setState((current) => (isStale(current, changed) ? current : changed));
  });

  const apply = useCallback((next: T) => {
    pushed.current = true;
    const held = stateRef.current;
    if (isStale(held, next)) return;
    stateRef.current = next;
    setState((current) => (isStale(current, next) ? current : next));
  }, []);

  const refresh = useCallback(async (force = false): Promise<T | null> => {
    try {
      const fetched = await apiClient.call<T | null>(service, method, {});
      if (!fetched) return stateRef.current;
      const held = stateRef.current;
      const heldRev = revisionOf(held);
      const fetchedRev = revisionOf(fetched);
      if (force ? isStale(held, fetched) : held !== null && heldRev !== null && fetchedRev !== null && fetchedRev <= heldRev) {
        return held;
      }
      pushed.current = true;
      stateRef.current = fetched;
      setState((current) => {
        if (force) return isStale(current, fetched) ? current : fetched;
        const curRev = revisionOf(current);
        if (current !== null && curRev !== null && fetchedRev !== null && fetchedRev <= curRev) return current;
        return fetched;
      });
      return fetched;
    } catch {
      return stateRef.current;
    }
  }, [service, method]);

  return { state, failed: readFailed && state === null, apply, refresh };
}

/**
 * State the .NET side owns and pushes: read once on mount with `service.method`, then kept current by `event` (null for
 * a state the host never pushes). A push that reflects an older revision than the one held is dropped: pushes can reach
 * the page out of order, and an old one must never replace the final state. `state` is null until known. A read that
 * fails is tried once more after a short delay; if that fails too, `failed` is true until a push makes the state known.
 * A read that answers null leaves it unknown without failing: the next push will tell.
 */
export function usePushedState<T>(
  service: string,
  method: string,
  event: string | null,
  enabled = true,
): { state: T | null; failed: boolean } {
  const { state, failed } = useReconciledState<T>(service, method, event, enabled);
  return { state, failed };
}
