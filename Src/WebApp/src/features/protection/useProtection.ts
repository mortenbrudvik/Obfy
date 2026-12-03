import { useCallback, useState } from "react";
import { flushPendingEdits } from "../../hooks/pendingEdits";
import { useActionRunner } from "../../hooks/useAppAction";
import { useReconciledState } from "../../hooks/usePushedState";
import { api, events } from "../../interop/api";
import { useOptionalAppState } from "../../state/appStateContext";
import { strings } from "../../strings";
import type { SettingsPatch, SettingsSnapshot } from "../../types/domain";
import { createPatchQueue } from "./patchQueue";

export interface UseProtection {
  /** The host's view of the settings; null until the first read answers. */
  settings: SettingsSnapshot | null;
  /** The first read failed twice and nothing has been pushed. */
  failed: boolean;
  /** Why the last action failed, until the next one succeeds or settings change externally. */
  error: string | null;
  applyLevel: (level: string) => Promise<boolean>;
  /** Answers whether the host took the change in. */
  update: (patch: SettingsPatch) => Promise<boolean>;
  setRuntimeProfile: (profile: string) => Promise<boolean>;
  openConfig: () => Promise<boolean>;
  saveConfig: () => Promise<boolean>;
  saveConfigAs: () => Promise<boolean>;
  pickSigningKey: () => Promise<boolean>;
}

/**
 * The protection settings: consumes the shared `AppStateProvider` slice when available (falling back to a local
 * subscription for standalone tests), and uses `useActionRunner(settings?.revision)` so slow failures cannot overwrite
 * newer state and error banners reset cleanly on external `settings.changed` pushes.
 */
export function useProtection(): UseProtection {
  const ctx = useOptionalAppState();
  const local = useReconciledState<SettingsSnapshot>("settings", "get", events.settingsChanged, !ctx);
  const { state: settings, failed, apply: applySettings } = ctx ? ctx.settings : local;

  const [runAction, error] = useActionRunner(settings?.revision);

  // One error for the whole page: the next action that works clears it, and stale failures after revision changes are dropped.
  const act = useCallback(
    (label: string, call: () => Promise<SettingsSnapshot>) => async (): Promise<boolean> =>
      runAction(label, async () => {
        applySettings(await call());
      }),
    [runAction, applySettings],
  );

  // Changes go to the host one at a time, so a fast run of them (typing, a slider) cannot be applied out of order.
  const [update] = useState(() =>
    createPatchQueue((patch: SettingsPatch) => act(strings.protection.failed.update, () => api.settings.update(patch))()),
  );

  // What is typed in a box is saved too, not only what the host last heard.
  const save = (saveAs: boolean) =>
    act(strings.protection.failed.save, async () => {
      if ((await flushPendingEdits()) === "failed") throw new Error(strings.protection.failed.pending);
      return api.settings.saveConfig(saveAs);
    });

  return {
    settings,
    failed,
    error,
    update,
    applyLevel: (level) => act(strings.protection.failed.level, () => api.settings.applyLevel(level))(),
    setRuntimeProfile: (profile) => update({ runtimeProfile: profile }),
    openConfig: act(strings.protection.failed.config, () => api.settings.openConfig()),
    saveConfig: save(false),
    saveConfigAs: save(true),
    pickSigningKey: act(strings.protection.failed.key, () => api.settings.pickSigningKey()),
  };
}
