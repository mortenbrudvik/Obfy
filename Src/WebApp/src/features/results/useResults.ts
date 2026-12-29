import { useCallback, useState } from "react";
import { useActionRunner } from "../../hooks/useAppAction";
import { usePushedState } from "../../hooks/usePushedState";
import { api, events } from "../../interop/api";
import { useOptionalAppState } from "../../state/appStateContext";
import { strings } from "../../strings";
import type { AnalyzeRisksResult, DecodeTraceResult, ExportResult, PickDecodeMapResult, PreviewResult, ResultsSnapshot, SymbolsPage } from "../../types/domain";

export interface UseResults {
  /** The host's view of the results; null until the first read answers. */
  results: ResultsSnapshot | null;
  /** The first read failed twice and nothing has been pushed. */
  failed: boolean;
  /**
   * Counts how many times the symbols were cleared or replaced by the host, and not when the revision rises for another
   * reason (such as choosing a preview). A symbol tree built for one generation is good as long as the generation holds,
   * so the page keys it on this and never on `revision`.
   */
  symbolsGeneration: number;
  /** Why the last export failed, until the next one. */
  error: string | null;
  /** Where the last export was saved, until the next one; null after a cancelled or failed one. */
  exportedTo: string | null;
  /** One window of the symbol tree, fetched when asked for (not part of the pushed snapshot). */
  querySymbols: (text: string | null, parentId: string | null, offset: number, limit: number) => Promise<SymbolsPage>;
  /** Decompiles one output assembly. Rejects when the host refuses the path. */
  getPreview: (path: string) => Promise<PreviewResult>;
  decodeTrace: (stackTrace: string, mapPath?: string | null) => Promise<DecodeTraceResult>;
  pickDecodeMap: () => Promise<PickDecodeMapResult>;
  analyzeRisks: () => Promise<AnalyzeRisksResult>;
  exportMap: () => Promise<void>;
  exportReport: () => Promise<void>;
}

/**
 * The results: consumes the shared `AppStateProvider` slice when available (falling back to a local subscription for
 * standalone tests). The symbol tree and decompiled text are asked for on demand and tied to `results.symbolsGeneration`.
 */
export function useResults(): UseResults {
  const ctx = useOptionalAppState();
  const local = usePushedState<ResultsSnapshot>("results", "summary", events.resultsChanged, !ctx);
  const { state: results, failed } = ctx ? ctx.results : local;

  const [exportedTo, setExportedTo] = useState<string | null>(null);
  const [act, error] = useActionRunner();
  const exportFile = (call: () => Promise<ExportResult>) =>
    act(strings.results.exportFailed, async () => {
      setExportedTo(null);
      const done = await call();
      if (done.exported) setExportedTo(done.path);
    });

  const querySymbols = useCallback(
    (text: string | null, parentId: string | null, offset: number, limit: number) => api.results.symbols(text, parentId, offset, limit),
    [],
  );
  const getPreview = useCallback((path: string) => api.preview.get(path), []);
  const decodeTrace = useCallback(
    (stackTrace: string, mapPath?: string | null) => api.results.decodeTrace(stackTrace, mapPath),
    [],
  );
  const pickDecodeMap = useCallback(() => api.results.pickDecodeMap(), []);
  const analyzeRisks = useCallback(() => api.results.analyzeRisks(), []);

  return {
    results,
    failed,
    symbolsGeneration: results?.symbolsGeneration ?? 0,
    error,
    exportedTo,
    querySymbols,
    getPreview,
    decodeTrace,
    pickDecodeMap,
    analyzeRisks,
    exportMap: async () => void (await exportFile(() => api.results.exportMap())),
    exportReport: async () => void (await exportFile(() => api.results.exportReport())),
  };
}
