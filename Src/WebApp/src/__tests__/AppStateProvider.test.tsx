import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("../interop/WebViewApiClient", () => ({ apiClient: { call: vi.fn(), on: vi.fn(() => vi.fn()) } }));

import App from "../App";
import { protectionSnapshot } from "../features/protection/__tests__/fixtures";
import { finishedResults, line } from "../features/results/__tests__/fixtures";
import { apiClient } from "../interop/WebViewApiClient";
import { mockBridge } from "../test/bridge";
import { emptyFiles, idleRun, readyRun } from "../test/snapshots";
import type { FileRow, InputSnapshot, RunSnapshot } from "../types/domain";

function calls(service: string, method: string) {
  return vi.mocked(apiClient.call).mock.calls.filter(([s, m]) => s === service && m === method);
}

const sampleFile: FileRow = {
  id: "f1",
  name: "App.dll",
  path: "C:/src/App.dll",
  origin: "Added",
  kind: "Assembly",
  size: 1024,
  sizeText: "1 KB",
  included: true,
  status: "Pending",
  skipReason: null,
  outputPath: null,
  error: null,
};

const filesWithOne: InputSnapshot = {
  ...emptyFiles,
  revision: 2,
  files: [sampleFile],
  hasIncludedFiles: true,
  outputHint: "App.obfuscated.dll next to App.dll",
};

describe("AppStateProvider (H16 & M5 integration)", () => {
  beforeEach(() => {
    vi.mocked(apiClient.call).mockClear();
  });

  it("preservesLockedStateImmediatelyAcrossTabSwitches_andFetchesInitialSnapshotsOnce", async () => {
    const running: RunSnapshot = {
      ...readyRun,
      revision: 4,
      canStart: false,
      status: "Running",
      currentFile: "App.dll",
      total: 1,
    };
    mockBridge({
      "app.info": () => ({ version: "2.0.0" }),
      "files.get": () => filesWithOne,
      "settings.get": () => protectionSnapshot({ level: "Standard" }),
      "results.summary": () => ({ ...finishedResults, state: "Finished" }),
      "run.get": () => running,
      "log.get": () => ({ revision: 3, lines: [line(1, "Info", "Running line 1")] }),
    });

    render(<App />);
    await screen.findByText(/Processing App\.dll/);

    expect(calls("app", "info")).toHaveLength(1);
    expect(calls("files", "get")).toHaveLength(1);
    expect(calls("settings", "get")).toHaveLength(1);
    expect(calls("results", "summary")).toHaveLength(1);
    expect(calls("run", "get")).toHaveLength(1);
    expect(calls("log", "get")).toHaveLength(1);

    // Switch to Protection while running: controls must be locked on the very first synchronous render (no flicker).
    fireEvent.click(screen.getByTestId("nav-protection"));
    expect((screen.getByRole("button", { name: "Open…" }) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByRole("radio", { name: /^Standard/ }) as HTMLButtonElement).disabled).toBe(true);

    // Switch to Results -> Log tab -> Summary -> Log: log.get must NOT be re-fetched on tab switches.
    fireEvent.click(screen.getByTestId("nav-results"));
    fireEvent.click(screen.getByRole("tab", { name: "Log" }));
    expect(screen.getByText("Running line 1")).toBeTruthy();
    fireEvent.click(screen.getByRole("tab", { name: "Summary" }));
    fireEvent.click(screen.getByRole("tab", { name: "Log" }));

    // Switch back to Files while running: editing controls must be locked immediately on render.
    fireEvent.click(screen.getByTestId("nav-files"));
    expect((screen.getByRole("button", { name: "Add files…" }) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByRole("button", { name: "Clear" }) as HTMLButtonElement).disabled).toBe(true);

    expect(calls("app", "info")).toHaveLength(1);
    expect(calls("files", "get")).toHaveLength(1);
    expect(calls("settings", "get")).toHaveLength(1);
    expect(calls("results", "summary")).toHaveLength(1);
    expect(calls("run", "get")).toHaveLength(1);
    expect(calls("log", "get")).toHaveLength(1);
  });

  it("keepsSidebarAndPagesInSyncOnRpcReplies_withoutWaitingForPush", async () => {
    const aggressive = protectionSnapshot({ level: "Aggressive", revision: 2, dirty: true });
    const excluded: InputSnapshot = {
      ...filesWithOne,
      revision: 3,
      files: [{ ...sampleFile, included: false, status: "Skipped" }],
      hasIncludedFiles: false,
    };

    mockBridge({
      "app.info": () => ({ version: "2.0.0" }),
      "files.get": () => filesWithOne,
      "settings.get": () => protectionSnapshot({ level: "Standard" }),
      "results.summary": () => finishedResults,
      "run.get": () => idleRun,
      "log.get": () => ({ revision: 1, lines: [] }),
      "settings.applyLevel": () => aggressive,
      "files.setIncluded": () => excluded,
    });

    render(<App />);
    await screen.findByLabelText("1 file included");
    expect(screen.getByText("Standard", { selector: ".meta" })).toBeTruthy();

    // Unchecking the file updates Sidebar pill count from 1 to 0 immediately via RPC reply.
    fireEvent.click(screen.getByRole("checkbox", { name: "Include App.dll" }));
    await waitFor(() => expect(screen.getByLabelText("0 files included")).toBeTruthy());

    // Selecting Aggressive on Protection updates Sidebar level meta immediately via RPC reply.
    fireEvent.click(screen.getByTestId("nav-protection"));
    fireEvent.click(screen.getByRole("radio", { name: /^Aggressive/ }));
    await waitFor(() => expect(screen.getByText("Aggressive", { selector: ".meta" })).toBeTruthy());
  });

  it("matchesConfigNoticesByStructuredCode_withoutEnglishProse", async () => {
    const host = mockBridge({
      "app.info": () => ({ version: "2.0.0" }),
      "files.get": () => filesWithOne,
      "settings.get": () => protectionSnapshot({ level: "Standard" }),
      "results.summary": () => finishedResults,
      "run.get": () => idleRun,
      "log.get": () => ({ revision: 1, lines: [] }),
    });

    render(<App />);
    await screen.findByText("App.dll");

    host.push("files.changed", {
      ...filesWithOne,
      revision: 5,
      notices: [
        {
          level: "Warning",
          title: "Translated unknown keys title",
          message: "Translated ignored keys: foo, bar.",
          code: "config.unknownKeys",
        },
        {
          level: "Warning",
          title: "Unrelated notice",
          message: "Should stay on Files only.",
          code: "files.skipped",
        },
      ],
    });

    fireEvent.click(screen.getByTestId("nav-protection"));
    expect(screen.getByText("Translated unknown keys title")).toBeTruthy();
    expect(screen.getByText("Translated ignored keys: foo, bar.")).toBeTruthy();
    expect(screen.queryByText("Unrelated notice")).toBeNull();
  });
});
