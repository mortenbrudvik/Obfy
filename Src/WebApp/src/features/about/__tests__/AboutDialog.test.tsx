import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("../../../interop/WebViewApiClient", () => ({ apiClient: { call: vi.fn(), on: vi.fn(() => vi.fn()) } }));

import { apiClient } from "../../../interop/WebViewApiClient";
import { strings } from "../../../strings";
import { mockBridge } from "../../../test/bridge";
import AboutDialog from "../AboutDialog";

const aboutInfo = { version: "9.9.9", runtime: ".NET 10.0.0", os: "Windows (X64)" };

function startHost(extra: Record<string, (params: unknown) => unknown> = {}) {
  return mockBridge({
    "app.about": () => aboutInfo,
    "app.openGuide": () => ({}),
    "app.openLink": () => ({}),
    ...extra,
  });
}

function calls(service: string, method: string) {
  return vi.mocked(apiClient.call).mock.calls.filter(([s, m]) => s === service && m === method);
}

describe("AboutDialog", () => {
  beforeEach(() => {
    vi.mocked(apiClient.call).mockReset();
    startHost();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("showsTheVersion_fromAppAbout_whenOpen", async () => {
    render(<AboutDialog open onClose={vi.fn()} />);

    // The version shows both in the pill and the build-details table once `app.about` answers.
    expect((await screen.findAllByText("9.9.9")).length).toBeGreaterThan(0);
    expect(calls("app", "about")).toHaveLength(1);
    expect(screen.getByText(".NET 10.0.0")).toBeTruthy();
    expect(screen.getByText("Windows (X64)")).toBeTruthy();
  });

  it("opensTheGuide_throughTheHost_withoutATopicOrAUrl", async () => {
    render(<AboutDialog open onClose={vi.fn()} />);

    fireEvent.click(await screen.findByRole("button", { name: strings.about.links.guide }));

    await waitFor(() => expect(apiClient.call).toHaveBeenCalledWith("app", "openGuide", { topic: null }, undefined));
  });

  it("opensTheRepository_issues_andHomepage_links_byAllowlistedId", async () => {
    render(<AboutDialog open onClose={vi.fn()} />);

    fireEvent.click(await screen.findByRole("button", { name: strings.about.links.repository }));
    await waitFor(() => expect(apiClient.call).toHaveBeenCalledWith("app", "openLink", { linkId: "repository" }, undefined));

    fireEvent.click(screen.getByRole("button", { name: strings.about.links.issues }));
    await waitFor(() => expect(apiClient.call).toHaveBeenCalledWith("app", "openLink", { linkId: "issues" }, undefined));

    fireEvent.click(screen.getByRole("button", { name: strings.about.author }));
    await waitFor(() => expect(apiClient.call).toHaveBeenCalledWith("app", "openLink", { linkId: "homepage" }, undefined));
  });

  it("copiesTheBuildDetails_andFlipsTheLabelToCopied", async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText } });

    render(<AboutDialog open onClose={vi.fn()} />);

    fireEvent.click(await screen.findByRole("button", { name: strings.about.copy }));

    await waitFor(() => expect(writeText).toHaveBeenCalledTimes(1));
    expect(writeText.mock.calls[0][0]).toContain("Obfy 9.9.9");
    expect(await screen.findByRole("button", { name: strings.about.copied })).toBeTruthy();
  });

  it("closesOnEscape", async () => {
    const onClose = vi.fn();
    render(<AboutDialog open onClose={onClose} />);
    await screen.findByRole("dialog");

    fireEvent.keyDown(window, { key: "Escape" });

    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("closesOnTheCloseButton", async () => {
    const onClose = vi.fn();
    render(<AboutDialog open onClose={onClose} />);

    // Both the title-bar X and the footer button are named "Close"; clicking either closes the dialog.
    const closers = await screen.findAllByRole("button", { name: strings.about.close });
    fireEvent.click(closers[closers.length - 1]);

    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("rendersNothing_andDoesNotReadAppAbout_whenClosed", () => {
    render(<AboutDialog open={false} onClose={vi.fn()} />);

    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.queryByText(strings.about.title)).toBeNull();
    expect(calls("app", "about")).toHaveLength(0);
  });
});
