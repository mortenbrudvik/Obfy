import { useEffect, useLayoutEffect, useRef } from "react";

/** What committing a box came to: it held nothing new, its text reached the host, or the host did not take it in. */
export type FlushResult = "idle" | "sent" | "failed";

/** Sends what the user has typed into a box and not yet committed (a box commits when it is left). */
export type FlushEdit = () => Promise<FlushResult>;

interface PendingEntry {
  flush: FlushEdit;
  isDirty: () => boolean;
}

const pending = new Set<PendingEntry>();

/** Answers whether any mounted input currently holds an uncommitted edit. */
export function hasPendingEdits(): boolean {
  for (const entry of pending) {
    if (entry.isDirty()) return true;
  }
  return false;
}

/**
 * Deduplicates concurrent identical commits (for example, an input blur immediately followed by a navigation click
 * or global shortcut before the first RPC settles) while still allowing retries after failure or further typing.
 */
export function createCommitGuard<T>(isSame: (a: T, b: T) => boolean = Object.is) {
  let active: { value: T; promise: Promise<FlushResult> } | null = null;
  return (value: T, run: () => Promise<FlushResult>): Promise<FlushResult> => {
    if (active && isSame(active.value, value)) return active.promise;
    const promise = run().finally(() => {
      if (active?.promise === promise) active = null;
    });
    active = { value, promise };
    return promise;
  };
}

/**
 * Commits every box that holds text the host has not seen, and waits until the host has answered. Anything that acts on
 * the settings without the box being left first (a window-wide shortcut: run, save, or screen switch) calls this before it
 * asks the host, and goes ahead only unless the answer is `failed`: acting on an old value could stamp the wrong id into
 * the output or discard an edit on unmount. Answers `sent` when anything was sent, `idle` when nothing was waiting.
 */
function flushEntry(entry: PendingEntry): Promise<FlushResult> {
  try {
    return Promise.resolve(entry.flush()).catch((): FlushResult => "failed");
  } catch {
    return Promise.resolve<FlushResult>("failed");
  }
}

export async function flushPendingEdits(): Promise<FlushResult> {
  const results = await Promise.all([...pending].map(flushEntry));
  if (results.includes("failed")) return "failed";
  return results.includes("sent") ? "sent" : "idle";
}

const alwaysDirty = () => true;

/** Makes `flush` known to `flushPendingEdits` while the calling component is on the page. */
export function usePendingEdit(flush: FlushEdit, isDirty: () => boolean = alwaysDirty) {
  // Published in a layout effect, inside the commit: a shortcut pressed the moment the typed text is on screen must
  // flush that text, not the previous render's (a passive effect runs later, and on a busy machine after the next key).
  const latest = useRef(flush);
  const latestDirty = useRef(isDirty);
  useLayoutEffect(() => {
    latest.current = flush;
    latestDirty.current = isDirty;
  });

  useEffect(() => {
    const entry: PendingEntry = {
      flush: () => latest.current(),
      isDirty: () => latestDirty.current(),
    };
    pending.add(entry);
    return () => {
      pending.delete(entry);
    };
  }, []);
}
