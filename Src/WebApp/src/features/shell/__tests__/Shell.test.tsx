import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("../../../interop/WebViewApiClient", () => ({ apiClient: { call: vi.fn(), on: vi.fn(() => vi.fn()) } }));

import { usePendingEdit } from "../../../hooks/pendingEdits";
import { apiClient } from "../../../interop/WebViewApiClient";
import { mockBridge } from "../../../test/bridge";
import { emptyFiles, idleRun, notRunResults, readyRun, standardSettings } from "../../../test/snapshots";
import type { FileRow, RunSnapshot } from "../../../types/domain";
import Shell from "../Shell";

const file = (name: string, included: boolean): FileRow => ({
  id: name, name, path: `C:\\${name}`, origin: "Added", kind: "Assembly", size: 1, sizeText: "1 B",
  included, status: "Pending", skipReason: null, outputPath: null, error: null,
});

function startHost(run: RunSnapshot, extra: Record<string, (params: unknown) => unknown> = {}) {
  return mockBridge({
    "app.info": () => ({ version: "1.2.3" }),
    "run.get": () => run,
    "files.get": () => ({ ...emptyFiles, files: [file("a.dll", true), file("b.dll", true), file("c.dll", false)] }),
    "settings.get": () => standardSettings,
    "results.summary": () => notRunResults,
    ...extra,
  });
}

function calls(service: string, method: string) {
  return vi.mocked(apiClient.call).mock.calls.filter(([s, m]) => s === service && m === method);
}

describe("Shell", () => {
  beforeEach(() => {
    vi.mocked(apiClient.call).mockClear();
  });

  it("showsTheSidebarFacts_andTheRunBarSummary", async () => {
    startHost(readyRun);

    render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);

    expect(await screen.findByText("2 of 3 files · Standard · Output: App.obfuscated.dll next to App.dll")).toBeTruthy();
    expect(screen.getByLabelText("2 files included").textContent).toBe("2");
    expect(screen.getByText("Standard", { selector: ".meta" })).toBeTruthy();
    expect(screen.getByRole("img", { name: "no results yet" })).toBeTruthy();
    expect(screen.getByText("Obfy 1.2.3")).toBeTruthy();
  });

  it("startsARun_onCtrlEnter_whenItCanStart", async () => {
    startHost(readyRun, { "run.start": () => ({ ...readyRun, status: "Running" }) });
    render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);
    await screen.findByText(/2 of 3 files/);

    fireEvent.keyDown(window, { key: "Enter", ctrlKey: true });

    await waitFor(() => expect(calls("run", "start")).toHaveLength(1));
  });

  it("doesNotStart_onCtrlEnter_whenBlocked", async () => {
    startHost(idleRun);
    render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);
    await screen.findByText("Add at least one included file.");

    fireEvent.keyDown(window, { key: "Enter", ctrlKey: true });

    expect(calls("run", "start")).toHaveLength(0);
  });

  it("cancelsTheRun_onEscape_whileRunning_only", async () => {
    const running: RunSnapshot = { ...readyRun, canStart: false, status: "Running", currentFile: "a.dll", total: 2, progress: 10 };
    const host = startHost(readyRun, { "run.cancel": () => running });
    render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);
    await screen.findByText(/2 of 3 files/);

    fireEvent.keyDown(window, { key: "Escape" });
    expect(calls("run", "cancel")).toHaveLength(0);

    host.push("run.changed", running);
    await screen.findByText(/Processing a\.dll/);
    fireEvent.keyDown(window, { key: "Escape" });

    await waitFor(() => expect(calls("run", "cancel")).toHaveLength(1));
  });

  it("showsAFailedStart_asAnAlert", async () => {
    startHost(readyRun, { "run.start": () => { throw new Error("Add at least one included file."); } });
    render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);
    await screen.findByText(/2 of 3 files/);

    fireEvent.click(screen.getByRole("button", { name: "Obfuscate" }));

    expect((await screen.findByRole("alert")).textContent).toBe("Could not start the run (Add at least one included file).");
  });

  it("opensResults_whenARunCompletesCleanly_butNotWhenItFailsOrIsCancelled", async () => {
    const onNavigate = vi.fn();
    const host = startHost(readyRun);
    render(<Shell screen="files" onNavigate={onNavigate}>content</Shell>);
    await screen.findByText(/2 of 3 files/);

    // run.completed repeats the revision of the run.changed before it: it is a cue, whatever its revision.
    const cancelled: RunSnapshot = { ...readyRun, revision: 9, status: "Cancelled" };
    host.push("run.changed", cancelled);
    host.push("run.completed", cancelled);
    const failedRun: RunSnapshot = { ...readyRun, revision: 10, status: "Done", failed: 1 };
    host.push("run.changed", failedRun);
    host.push("run.completed", failedRun);
    expect(onNavigate).not.toHaveBeenCalled();

    const done: RunSnapshot = { ...readyRun, revision: 11, status: "Done", progress: 100 };
    host.push("run.changed", done);
    host.push("run.completed", done);

    expect(onNavigate).toHaveBeenCalledExactlyOnceWith("results");
  });

  it("addsFiles_onCtrlO_andSavesAndOpensConfig_onCtrlSAndCtrlL", async () => {
    startHost(readyRun, { "files.pick": () => emptyFiles, "settings.saveConfig": () => standardSettings, "settings.openConfig": () => standardSettings });
    render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);
    await screen.findByText(/2 of 3 files/);

    fireEvent.keyDown(window, { key: "o", ctrlKey: true });
    fireEvent.keyDown(window, { key: "s", ctrlKey: true });
    fireEvent.keyDown(window, { key: "l", ctrlKey: true });

    await waitFor(() => {
      expect(calls("files", "pick")).toHaveLength(1);
      expect(calls("settings", "saveConfig")).toHaveLength(1);
      expect(calls("settings", "openConfig")).toHaveLength(1);
    });
  });

  /** A drag carrying files, as the browser exposes it to dragenter/dragover/dragleave/drop. */
  const filesDrag = (files: File[] = []) => ({ dataTransfer: { types: ["Files"], files, dropEffect: "none" } });

  function installWebView() {
    const postMessageWithAdditionalObjects = vi.fn();
    window.chrome = { webview: { postMessageWithAdditionalObjects } as unknown as NonNullable<Window["chrome"]>["webview"] };
    return postMessageWithAdditionalObjects;
  }

  afterEach(() => {
    delete window.chrome;
  });

  it("showsTheDropOverlay_whileFilesAreDraggedOverThePage_andHidesItWhenTheyLeave", async () => {
    startHost(readyRun);
    const { container } = render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);
    await screen.findByText(/2 of 3 files/);
    const shell = container.querySelector(".shell")!;
    expect(screen.queryByTestId("drop-overlay")).toBeNull();

    fireEvent.dragEnter(shell, filesDrag());
    expect(screen.getByTestId("drop-overlay").textContent).toBe("Drop files to add them");

    // Crossing into a child fires leave and enter: the overlay stays.
    const child = shell.querySelector("main")!;
    fireEvent.dragEnter(child, filesDrag());
    fireEvent.dragLeave(shell, filesDrag());
    expect(screen.getByTestId("drop-overlay")).toBeTruthy();

    fireEvent.dragLeave(child, filesDrag());
    expect(screen.queryByTestId("drop-overlay")).toBeNull();
  });

  it("ignoresADragThatCarriesNoFiles", async () => {
    startHost(readyRun);
    const { container } = render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);
    await screen.findByText(/2 of 3 files/);

    fireEvent.dragEnter(container.querySelector(".shell")!, { dataTransfer: { types: ["text/plain"], files: [] } });

    expect(screen.queryByTestId("drop-overlay")).toBeNull();
  });

  it("copiesOnDragOver_soThePageTakesTheDrop", async () => {
    startHost(readyRun);
    const { container } = render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);
    await screen.findByText(/2 of 3 files/);
    const drag = filesDrag();

    const notCancelled = fireEvent.dragOver(container.querySelector(".shell")!, drag);

    expect(notCancelled).toBe(false);
    expect(drag.dataTransfer.dropEffect).toBe("copy");
  });

  it("postsTheDroppedFilesToTheHost_andHidesTheOverlay", async () => {
    startHost(readyRun);
    const post = installWebView();
    const { container } = render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);
    await screen.findByText(/2 of 3 files/);
    const shell = container.querySelector(".shell")!;
    const files = [new File(["x"], "a.dll"), new File(["y"], "b.dll")];

    fireEvent.dragEnter(shell, filesDrag(files));
    const notCancelled = fireEvent.drop(shell, filesDrag(files));

    expect(notCancelled).toBe(false);
    expect(post).toHaveBeenCalledExactlyOnceWith("files.dropped", files);
    expect(screen.queryByTestId("drop-overlay")).toBeNull();
  });

  it("postsNothing_whenTheDropCarriesNoFiles", async () => {
    startHost(readyRun);
    const post = installWebView();
    const { container } = render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);
    await screen.findByText(/2 of 3 files/);

    fireEvent.drop(container.querySelector(".shell")!, filesDrag([]));

    expect(post).not.toHaveBeenCalled();
  });

  it("saysFilesCannotBeAdded_inTheDropOverlay_whileARunGoes_andStillHandsTheDropToTheHost", async () => {
    const running: RunSnapshot = { ...readyRun, canStart: false, status: "Running", currentFile: "a.dll", total: 2, progress: 10 };
    startHost(running);
    const post = installWebView();
    const { container } = render(<Shell screen="files" onNavigate={vi.fn()}>content</Shell>);
    await screen.findByText(/Processing a\.dll/);
    const shell = container.querySelector(".shell")!;

    fireEvent.dragEnter(shell, filesDrag());
    expect(screen.getByTestId("drop-overlay").textContent).toBe("Files can't be added while a run is in progress");

    // The host's one rule (the run lock) decides; the page does not.
    const files = [new File(["x"], "a.dll")];
    fireEvent.drop(shell, filesDrag(files));
    expect(post).toHaveBeenCalledExactlyOnceWith("files.dropped", files);
  });

  it("navigatesToLatestTargetB_whenUserClicksAAndThenBWhileFlushIsInFlight", async () => {
    let releaseFlush!: (result: "sent") => void;
    const flush = vi.fn(
      () =>
        new Promise<"sent">((resolve) => {
          releaseFlush = resolve;
        }),
    );
    function DirtyChild() {
      usePendingEdit(flush, () => true);
      return <div>dirty</div>;
    }

    const onNavigate = vi.fn();
    startHost(readyRun);
    render(
      <Shell screen="files" onNavigate={onNavigate}>
        <DirtyChild />
      </Shell>,
    );
    await screen.findByText("dirty");

    fireEvent.click(screen.getByTestId("nav-protection"));
    fireEvent.click(screen.getByTestId("nav-guide"));
    expect(flush).toHaveBeenCalledTimes(1);
    expect(onNavigate).not.toHaveBeenCalled();

    await act(async () => {
      releaseFlush("sent");
    });

    await waitFor(() => expect(onNavigate).toHaveBeenCalledExactlyOnceWith("guide"));
  });

  it("doesNotYankUserBackToA_whenRunCompletedNavigatesToResultsMidFlush", async () => {
    let releaseFlush!: (result: "sent") => void;
    const flush = vi.fn(
      () =>
        new Promise<"sent">((resolve) => {
          releaseFlush = resolve;
        }),
    );
    function DirtyChild() {
      usePendingEdit(flush, () => true);
      return <div>dirty</div>;
    }

    const onNavigate = vi.fn();
    const host = startHost(readyRun);
    render(
      <Shell screen="files" onNavigate={onNavigate}>
        <DirtyChild />
      </Shell>,
    );
    await screen.findByText("dirty");

    fireEvent.click(screen.getByTestId("nav-protection"));
    expect(flush).toHaveBeenCalledTimes(1);

    const done: RunSnapshot = { ...readyRun, revision: 12, status: "Done", failed: 0, progress: 100 };
    act(() => {
      host.push("run.changed", done);
      host.push("run.completed", done);
    });
    expect(onNavigate).toHaveBeenCalledExactlyOnceWith("results");

    await act(async () => {
      releaseFlush("sent");
    });

    expect(onNavigate).toHaveBeenCalledExactlyOnceWith("results");
  });

  it("supersedesInFlightFlush_onImmediateNavigationAndUnmount", async () => {
    let releaseFlush!: (result: "sent") => void;
    let dirty = true;
    const flush = vi.fn(
      () =>
        new Promise<"sent">((resolve) => {
          releaseFlush = resolve;
        }),
    );
    function DirtyChild() {
      usePendingEdit(flush, () => dirty);
      return <div>dirty</div>;
    }

    const onNavigate = vi.fn();
    startHost(readyRun);
    const { unmount } = render(
      <Shell screen="files" onNavigate={onNavigate}>
        <DirtyChild />
      </Shell>,
    );
    await screen.findByText("dirty");

    fireEvent.click(screen.getByTestId("nav-protection"));
    expect(flush).toHaveBeenCalledTimes(1);

    // Edit becomes clean mid-flush; clicking guide navigates immediately and supersedes stale flush target "protection".
    dirty = false;
    fireEvent.click(screen.getByTestId("nav-guide"));
    expect(onNavigate).toHaveBeenCalledExactlyOnceWith("guide");

    await act(async () => {
      releaseFlush("sent");
    });
    expect(onNavigate).toHaveBeenCalledExactlyOnceWith("guide");

    // Unmounting mid-flush also suppresses post-await navigation.
    onNavigate.mockClear();
    dirty = true;
    let releaseSecond!: (result: "sent") => void;
    flush.mockImplementationOnce(
      () =>
        new Promise<"sent">((resolve) => {
          releaseSecond = resolve;
        }),
    );
    fireEvent.click(screen.getByTestId("nav-protection"));
    unmount();
    await act(async () => {
      releaseSecond("sent");
    });
    expect(onNavigate).not.toHaveBeenCalled();
  });

  it("handlesRejectedFlushHandlerCleanly_withoutUnhandledRejection_onNavigateAndStart", async () => {
    const flush = vi.fn(async () => {
      throw new Error("flush rejected");
    });
    function DirtyChild() {
      usePendingEdit(flush, () => true);
      return <div>dirty</div>;
    }

    const onNavigate = vi.fn();
    startHost(readyRun, { "run.start": () => ({ ...readyRun, status: "Running" }) });
    render(
      <Shell screen="files" onNavigate={onNavigate}>
        <DirtyChild />
      </Shell>,
    );
    await screen.findByText("dirty");

    fireEvent.click(screen.getByTestId("nav-protection"));
    await waitFor(() => expect(flush).toHaveBeenCalledTimes(1));
    expect(onNavigate).not.toHaveBeenCalled();

    fireEvent.click(screen.getByTestId("run-button"));
    await waitFor(() => expect(flush).toHaveBeenCalledTimes(2));
    expect(calls("run", "start")).toHaveLength(0);
  });

  it("refreshesLogOnErrorBoundaryRetry_andSkipsFocusIfScreenSwitchedMidRetry", async () => {
    const consoleSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    let releaseLog!: (value: { revision: number; lines: never[] }) => void;
    let logCalls = 0;
    startHost(readyRun, {
      "log.get": () => {
        logCalls += 1;
        if (logCalls === 1) return { revision: 1, lines: [] };
        return new Promise<{ revision: number; lines: never[] }>((resolve) => {
          releaseLog = resolve;
        });
      },
    });

    function CrashOnResults({ screen }: { screen: "results" | "files" }) {
      if (screen === "results") throw new Error("boom");
      return <button type="button">Files ready</button>;
    }

    try {
      const { rerender } = render(
        <Shell screen="results" onNavigate={vi.fn()}>
          <CrashOnResults screen="results" />
        </Shell>,
      );

      const retryButton = await screen.findByRole("button", { name: "Try again" });
      fireEvent.click(retryButton);
      await waitFor(() => expect(calls("log", "get")).toHaveLength(2));

      // User switches to another screen and focuses a control there before retry finishes.
      rerender(
        <Shell screen="files" onNavigate={vi.fn()}>
          <CrashOnResults screen="files" />
        </Shell>,
      );
      const filesBtn = await screen.findByRole("button", { name: "Files ready" });
      filesBtn.focus();
      expect(document.activeElement).toBe(filesBtn);

      await act(async () => {
        releaseLog({ revision: 2, lines: [] });
      });

      // Focus must remain on the new screen's control instead of being stolen by <main>.
      expect(document.activeElement).toBe(filesBtn);
    } finally {
      consoleSpy.mockRestore();
    }
  });
});
