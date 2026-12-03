import { useActionRunner } from "../../hooks/useAppAction";
import { useReconciledState } from "../../hooks/usePushedState";
import { api, events } from "../../interop/api";
import { useOptionalAppState } from "../../state/appStateContext";
import { strings } from "../../strings";
import type { InputSnapshot } from "../../types/domain";

export interface UseInput {
  /** The host's view of the file list and output row; null until the first read answers. */
  input: InputSnapshot | null;
  /** The first read failed twice and nothing has been pushed. */
  failed: boolean;
  /** Why the last action failed, until the next one. */
  error: string | null;
  pick: () => Promise<void>;
  clear: () => Promise<void>;
  remove: (ids: string[]) => Promise<void>;
  setIncluded: (id: string, included: boolean) => Promise<void>;
  reveal: (id: string) => Promise<void>;
  openOutput: () => Promise<void>;
  openConfig: () => Promise<void>;
  /** Answers whether the host took the folder in. */
  setOutput: (folder: string) => Promise<boolean>;
  pickFolder: () => Promise<void>;
  pickSymbolMap: () => Promise<void>;
  /** Answers whether the host took the change in. */
  setSymbolMap: (change: { enabled?: boolean; path?: string }) => Promise<boolean>;
}

/**
 * The file list and the output row: consumes the shared `AppStateProvider` slice when available (falling back to a
 * local subscription for standalone tests), and applies each RPC reply when it is at least as new as held state.
 */
export function useInput(): UseInput {
  const ctx = useOptionalAppState();
  const local = useReconciledState<InputSnapshot>("files", "get", events.filesChanged, !ctx);
  const { state: input, failed, apply: applyInput } = ctx ? ctx.files : local;

  const [act, error] = useActionRunner();

  return {
    input,
    failed,
    error,
    pick: async () => void (await act(strings.files.failed.pick, async () => applyInput(await api.files.pick()))),
    clear: async () => void (await act(strings.files.failed.clear, async () => applyInput(await api.files.clear()))),
    remove: async (ids) =>
      void (await act(strings.files.failed.remove, async () => {
        for (const id of ids) applyInput(await api.files.remove(id));
      })),
    setIncluded: async (id, included) =>
      void (await act(strings.files.failed.include, async () => applyInput(await api.files.setIncluded(id, included)))),
    reveal: async (id) => void (await act(strings.files.failed.reveal, async () => applyInput(await api.files.reveal(id)))),
    openOutput: async () => void (await act(strings.files.failed.reveal, async () => applyInput(await api.files.openOutput()))),
    openConfig: async () =>
      void (await act(strings.files.failed.config, async () => {
        await api.settings.openConfig();
      })),
    setOutput: (folder) => act(strings.files.failed.output, async () => applyInput(await api.output.set(folder))),
    pickFolder: async () => void (await act(strings.files.failed.output, async () => applyInput(await api.output.pickFolder()))),
    pickSymbolMap: async () => void (await act(strings.files.failed.output, async () => applyInput(await api.output.pickSymbolMap()))),
    setSymbolMap: (change) => act(strings.files.failed.output, async () => applyInput(await api.output.setSymbolMap(change))),
  };
}
