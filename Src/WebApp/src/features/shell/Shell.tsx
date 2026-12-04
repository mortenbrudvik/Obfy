import { useEffect, useLayoutEffect, useRef, useState, type DragEvent, type ReactNode } from "react";
import AboutDialog from "../about/AboutDialog";
import ConfirmDialog from "../../components/ConfirmDialog";
import ErrorBoundary from "../../components/ErrorBoundary";
import Notice from "../../components/Notice";
import { flushPendingEdits, hasPendingEdits } from "../../hooks/pendingEdits";
import { useActionRunner } from "../../hooks/useAppAction";
import { useFileDrag } from "../../hooks/useFileDrag";
import { useReadySignal } from "../../hooks/useReadySignal";
import { useRun } from "../../hooks/useRun";
import { useShortcuts } from "../../hooks/useShortcuts";
import { api } from "../../interop/api";
import { useAppState, useOptionalAppState } from "../../state/appStateContext";
import { AppStateProvider } from "../../state/AppStateProvider";
import { strings } from "../../strings";
import type { InputNotice } from "../../types/domain";
import RunBar from "./RunBar";
import ScreenCrash from "./ScreenCrash";
import Sidebar, { type ResultsDot, type Screen } from "./Sidebar";
import "../../components/components.css";
import "./Shell.css";

/** What the host listens for (WebViewHandler.FilesDroppedMessage); the dropped files travel with it. */
const FILES_DROPPED_MESSAGE = "files.dropped";

const CONFIG_NOTICE_CODES = new Set(["config.unknownKeys", "config.loadFailed", "config.notConfiguration"]);

function isConfigNotice(notice: InputNotice): boolean {
  if (notice.code) return CONFIG_NOTICE_CODES.has(notice.code);
  return (
    notice.title === "Unknown configuration keys" ||
    notice.title === "Could not load configuration" ||
    notice.title === "Not an Obfy configuration" ||
    notice.message.startsWith("Unknown configuration keys ignored:")
  );
}

export interface ShellScreenProps {
  onOpenConfig: () => void;
  notices: InputNotice[];
}

interface ShellProps {
  screen: Screen;
  onNavigate: (screen: Screen) => void;
  /** The current screen, or a render function receiving shell-level actions and notices. */
  children: ReactNode | ((props: ShellScreenProps) => ReactNode);
}

/**
 * The window's frame: consumes the app-level `AppStateProvider` when mounted under `App`, or wraps itself in one
 * when rendered standalone in unit tests so the shell and its child screen still share live state.
 */
export default function Shell(props: ShellProps) {
  const existing = useOptionalAppState();
  if (existing) return <ShellInner {...props} />;
  return (
    <AppStateProvider>
      <ShellInner {...props} />
    </AppStateProvider>
  );
}

function ShellInner({ screen, onNavigate, children }: ShellProps) {
  const { info, files: filesSlice, settings: settingsSlice, results: resultsSlice, log: logSlice } = useAppState();
  const files = filesSlice.state;
  const filesFailed = filesSlice.failed;
  const currentSettings = settingsSlice.state;
  const settingsFailed = settingsSlice.failed;
  const results = resultsSlice.state;
  const resultsFailed = resultsSlice.failed;

  const screenRef = useRef(screen);
  useLayoutEffect(() => {
    screenRef.current = screen;
  });

  const navSeqRef = useRef(0);
  const navigatingRef = useRef(false);
  const pendingScreenRef = useRef<Screen>(screen);
  const navigateImmediate = (target: Screen) => {
    navSeqRef.current += 1;
    navigatingRef.current = false;
    onNavigate(target);
  };

  useEffect(() => {
    navSeqRef.current += 1;
    navigatingRef.current = false;
  }, [screen]);

  const { run, failed, error: runError, start, cancel, refresh: refreshRun } = useRun({
    // The run's end is a cue, not state: a clean run opens its results.
    onCompleted: (final) => {
      if (final.status === "Done" && final.failed === 0) navigateImmediate("results");
    },
  });

  // The host shows its window once the page has something to draw: each snapshot is in, or its read gave up.
  useReadySignal(
    (run !== null || failed) && (files !== null || filesFailed) && (currentSettings !== null || settingsFailed) && (results !== null || resultsFailed),
  );

  const running = run?.status === "Running";
  const pendingConfigDrop = Boolean(currentSettings?.pendingConfigDrop);

  // A shortcut's failure is shown on whatever screen is open, so it goes when the user moves on, the state changes,
  // or another shell action runs.
  const staleAfter = [screen, files?.revision, currentSettings?.revision].join("|");
  const [runAction, shortcutError] = useActionRunner(staleAfter);
  const [runConfigDropAction, configDropError] = useActionRunner(
    [pendingConfigDrop, currentSettings?.revision].join("|"),
  );

  const addFiles = () =>
    runAction(strings.shell.addFilesFailed, async () => {
      filesSlice.apply(await api.files.pick());
    });
  // Text typed into a box is committed when the box is left, which a shortcut does not do: it is sent first, and the
  // host has it before it is asked to save or to run.
  const saveConfig = (saveAs: boolean) =>
    runAction(strings.shell.saveConfigFailed, async () => {
      if ((await flushPendingEdits()) === "failed") throw new Error(strings.protection.failed.pending);
      settingsSlice.apply(await api.settings.saveConfig(saveAs));
    });
  const openConfig = () =>
    runAction(strings.shell.openConfigFailed, async () => {
      settingsSlice.apply(await api.settings.openConfig());
    });
  const confirmConfigDrop = () =>
    runConfigDropAction(strings.shell.openConfigFailed, async () => {
      settingsSlice.apply(await api.settings.confirmConfigDrop());
    });
  const cancelConfigDrop = () =>
    runConfigDropAction(strings.shell.cancelConfigDropFailed, async () => {
      settingsSlice.apply(await api.settings.cancelConfigDrop());
    });
  const [confirmOpenConfig, setConfirmOpenConfig] = useState(false);
  const [aboutOpen, setAboutOpen] = useState(false);

  // The web area takes the OS drop, so the page receives it and hands the files to the host, which reads their paths and
  // applies the rules (a run refuses them with a notice). The overlay is shown while a drag of files is over the window.
  const { dragging, onDragEnter, onDragOver, onDragLeave, end: endDrag } = useFileDrag();
  const onDrop = (event: DragEvent) => {
    event.preventDefault();
    endDrag();
    const dropped = Array.from(event.dataTransfer.files);
    if (dropped.length > 0) window.chrome?.webview?.postMessageWithAdditionalObjects(FILES_DROPPED_MESSAGE, dropped);
  };

  // A run is blocked until a typed value (a watermark id) reaches the host, so the block is judged after it was sent.
  // In a layout effect, like the shortcut handlers: a Ctrl+Enter right after the run state arrives must judge that state.
  const latestRun = useRef(run);
  useLayoutEffect(() => {
    latestRun.current = run;
  });
  const startingRef = useRef(false);
  const startAfterPendingEdits = async () => {
    if (startingRef.current) return;
    startingRef.current = true;
    try {
      const flushed = await flushPendingEdits();
      if (flushed === "failed") return;
      const currentRun = flushed === "sent" ? await refreshRun() : latestRun.current;
      if (currentRun?.canStart) await start();
    } finally {
      startingRef.current = false;
    }
  };

  // Flush pending edits before switching screens (including F1 Guide) so uncommitted input values aren't discarded on unmount.
  const navigateWithFlush = (next: Screen) => {
    if (next === screen || !hasPendingEdits()) {
      navigateImmediate(next);
      return;
    }
    pendingScreenRef.current = next;
    if (navigatingRef.current) return;
    const seq = ++navSeqRef.current;
    navigatingRef.current = true;
    void (async () => {
      try {
        const flushed = await flushPendingEdits();
        if (!mountedRef.current || navSeqRef.current !== seq) return;
        if (flushed === "failed") return;
        onNavigate(pendingScreenRef.current);
      } finally {
        if (navSeqRef.current === seq) navigatingRef.current = false;
      }
    })();
  };

  const requestOpenConfig = () => {
    if (running || pendingConfigDrop) return;
    if (currentSettings?.dirty) {
      setConfirmOpenConfig(true);
    } else {
      void openConfig();
    }
  };

  useShortcuts({
    obfuscate: running ? undefined : () => void startAfterPendingEdits(),
    cancel: running ? () => void cancel() : undefined,
    guide: () => navigateWithFlush("guide"),
    addFiles: running ? undefined : () => void addFiles(),
    saveConfig: () => void saveConfig(false),
    saveConfigAs: () => void saveConfig(true),
    openConfig: running ? undefined : requestOpenConfig,
  });

  // Trying a broken screen again removes the button that had focus: focus goes to the content area, where the screen is.
  const contentRef = useRef<HTMLElement>(null);
  const mountedRef = useRef(true);
  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  const fileCount = files?.files.length ?? 0;
  const includedCount = files?.files.filter((file) => file.included).length ?? 0;
  const level = currentSettings?.level ?? null;
  const resultsDot: ResultsDot = running ? "running" : results?.state === "Finished" ? "done" : "none";
  const configNotices = files?.notices?.filter(isConfigNotice) ?? [];

  return (
    <div className="shell" onDragEnter={onDragEnter} onDragOver={onDragOver} onDragLeave={onDragLeave} onDrop={onDrop}>
      {dragging && (
        <div className={`drop-overlay${running ? " blocked" : ""}`} data-testid="drop-overlay" aria-hidden="true">
          <span>{running ? strings.shell.dropOverlayRunning : strings.shell.dropOverlay}</span>
        </div>
      )}
      <Sidebar
        screen={screen}
        onNavigate={navigateWithFlush}
        includedCount={includedCount}
        fileCount={fileCount}
        level={level}
        results={resultsDot}
        version={info?.version ?? null}
        onOpenAbout={() => setAboutOpen(true)}
      />
      <div className="main">
        <main className="content" ref={contentRef} tabIndex={-1}>
          {shortcutError && <Notice tone="error">{shortcutError}</Notice>}
          {/* A screen that throws is replaced by its own message here, so the sidebar, the run bar and the shortcuts stay.
              Keyed on the screen: moving to another one starts it afresh. */}
          <ErrorBoundary
            key={screen}
            screen={screen}
            fallback={(retry) => {
              const failingScreen = screen;
              return (
                <ScreenCrash
                  screen={screen}
                  onRetry={() => {
                    void Promise.all([
                      filesSlice.refresh(true),
                      settingsSlice.refresh(true),
                      resultsSlice.refresh(true),
                      refreshRun(true),
                      logSlice.refresh(),
                    ]).finally(() => {
                      if (!mountedRef.current || screenRef.current !== failingScreen) return;
                      retry();
                      contentRef.current?.focus();
                    });
                  }}
                />
              );
            }}
          >
            {typeof children === "function" ? children({ onOpenConfig: requestOpenConfig, notices: configNotices }) : children}
          </ErrorBoundary>
        </main>
        <RunBar
          run={run}
          unreachable={failed}
          fileCount={fileCount}
          includedCount={includedCount}
          level={level}
          error={runError}
          onStart={() => void startAfterPendingEdits()}
          onCancel={() => void cancel()}
        />
      </div>
      <ConfirmDialog
        open={pendingConfigDrop || confirmOpenConfig}
        title={pendingConfigDrop ? strings.protection.confirmDropConfig.title : strings.protection.confirmOpenConfig.title}
        message={pendingConfigDrop ? strings.protection.confirmDropConfig.body : strings.protection.confirmOpenConfig.body}
        confirmLabel={
          pendingConfigDrop ? strings.protection.confirmDropConfig.confirm : strings.protection.confirmOpenConfig.confirm
        }
        cancelLabel={
          pendingConfigDrop ? strings.protection.confirmDropConfig.cancel : strings.protection.confirmOpenConfig.cancel
        }
        confirmDisabled={pendingConfigDrop && running}
        error={pendingConfigDrop ? configDropError : null}
        onCancel={() => {
          if (pendingConfigDrop) {
            setConfirmOpenConfig(false);
            void cancelConfigDrop();
          } else {
            setConfirmOpenConfig(false);
          }
        }}
        onConfirm={() => {
          if (pendingConfigDrop) {
            if (running) return;
            setConfirmOpenConfig(false);
            void confirmConfigDrop();
          } else {
            setConfirmOpenConfig(false);
            if (!running) void openConfig();
          }
        }}
      />
      <AboutDialog open={aboutOpen} onClose={() => setAboutOpen(false)} />
    </div>
  );
}
