import { useEffect, useState } from "react";
import { api } from "../../interop/api";
import { errorMessage } from "../../interop/errorMessage";
import type { AboutInfo } from "../../types/domain";

/**
 * Reads `app.about` once each time the dialog opens. A failed read leaves `info` null and puts the reason in `error`,
 * so the dialog still draws (version-less) instead of crashing. A read in flight when the dialog closes is ignored.
 */
export function useAbout(open: boolean): { info: AboutInfo | null; error: string | null } {
  const [info, setInfo] = useState<AboutInfo | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!open) return;
    let cancelled = false;
    void (async () => {
      try {
        const result = await api.app.about();
        if (!cancelled) {
          setInfo(result);
          setError(null);
        }
      } catch (err) {
        if (!cancelled) {
          setInfo(null);
          setError(errorMessage(err));
        }
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [open]);

  return { info, error };
}
