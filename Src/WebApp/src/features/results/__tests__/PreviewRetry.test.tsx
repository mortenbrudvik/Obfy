import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ApiTimeoutError } from "../../../interop/WebViewApiClient";
import type { PreviewResult } from "../../../types/domain";
import PreviewTab from "../PreviewTab";

const paths = ["C:/out/MyApp.dll"];
const decompiled = (text: string): PreviewResult => ({ path: paths[0], text, error: null, hasPreview: text.length > 0 });

describe("PreviewTab", () => {
  it("offersToTryAgain_whenTheDecompileDidNotAnswer_andShowsTheTextOnceItDoes", async () => {
    const getPreview = vi
      .fn<(path: string) => Promise<PreviewResult>>()
      .mockRejectedValueOnce(new ApiTimeoutError("preview", "get"))
      .mockResolvedValueOnce(decompiled("class MyApp {}"));
    render(<PreviewTab paths={paths} selectedPath={paths[0]} getPreview={getPreview} />);

    // Choosing the same assembly again changes nothing, so the error must carry its own way out.
    expect((await screen.findByRole("alert")).textContent).toContain("did not answer in time");
    fireEvent.click(screen.getByRole("button", { name: "Try again" }));

    expect(await screen.findByText("class MyApp {}")).toBeTruthy();
    expect(screen.queryByRole("alert")).toBeNull();
    expect(getPreview).toHaveBeenCalledTimes(2);
    expect(getPreview).toHaveBeenLastCalledWith(paths[0]);
  });

  it("offersToTryAgain_whenTheHostReportsAnError", async () => {
    const getPreview = vi
      .fn<(path: string) => Promise<PreviewResult>>()
      .mockResolvedValueOnce({ path: paths[0], text: "", error: "The assembly could not be read.", hasPreview: false })
      .mockResolvedValueOnce(decompiled("class MyApp {}"));
    render(<PreviewTab paths={paths} selectedPath={paths[0]} getPreview={getPreview} />);

    expect((await screen.findByRole("alert")).textContent).toContain("could not be read");
    fireEvent.click(screen.getByRole("button", { name: "Try again" }));

    expect(await screen.findByText("class MyApp {}")).toBeTruthy();
  });

  it("saysItIsDecompiling_whileTheHostWorks_andDropsTheNoticeWhenItIsDone", async () => {
    let finish!: (result: PreviewResult) => void;
    const getPreview = vi.fn(() => new Promise<PreviewResult>((resolve) => (finish = resolve)));
    render(<PreviewTab paths={paths} selectedPath={paths[0]} getPreview={getPreview} />);

    expect((await screen.findByRole("status")).textContent).toBe("Decompiling…");

    finish(decompiled("class MyApp {}"));

    expect(await screen.findByText("class MyApp {}")).toBeTruthy();
    expect(screen.queryByRole("status")).toBeNull();
  });

  it("hasNoTryAgain_whenTheDecompileWorked", async () => {
    const getPreview = vi.fn(() => Promise.resolve(decompiled("class MyApp {}")));
    render(<PreviewTab paths={paths} selectedPath={paths[0]} getPreview={getPreview} />);

    await screen.findByText("class MyApp {}");

    expect(screen.queryByRole("button", { name: "Try again" })).toBeNull();
  });

  it("resetsSelectionAndClearsStalePreview_whenPathsChangeWhileMounted", async () => {
    const run1Paths = ["C:/run1/App.dll", "C:/run1/Lib.dll"];
    const run2Paths = ["C:/run2/Other.dll"];
    const getPreview = vi.fn(
      async (path: string): Promise<PreviewResult> => ({ path, text: `// ${path}`, error: null, hasPreview: true }),
    );
    const { rerender } = render(<PreviewTab paths={run1Paths} selectedPath={null} symbolsGeneration={1} getPreview={getPreview} />);

    fireEvent.change(screen.getByRole("combobox", { name: "Output assembly" }), { target: { value: run1Paths[0] } });
    expect(await screen.findByText(`// ${run1Paths[0]}`)).toBeTruthy();

    rerender(<PreviewTab paths={run2Paths} selectedPath={null} symbolsGeneration={1} getPreview={getPreview} />);

    expect(screen.queryByText(`// ${run1Paths[0]}`)).toBeNull();
    expect((screen.getByRole("combobox", { name: "Output assembly" }) as HTMLSelectElement).value).toBe("");
    expect(getPreview).toHaveBeenCalledTimes(1);
  });

  it("resetsAndClearsStalePreview_whenSymbolsGenerationAdvancesEvenWithIdenticalPaths", async () => {
    const getPreview = vi.fn(
      async (path: string): Promise<PreviewResult> => ({ path, text: `// gen ${getPreview.mock.calls.length}`, error: null, hasPreview: true }),
    );
    const { rerender } = render(<PreviewTab paths={paths} selectedPath={null} symbolsGeneration={1} getPreview={getPreview} />);

    fireEvent.change(screen.getByRole("combobox", { name: "Output assembly" }), { target: { value: paths[0] } });
    expect(await screen.findByText("// gen 1")).toBeTruthy();

    // Host echoes selectedPath for the same generation: must not re-decompile.
    rerender(<PreviewTab paths={paths} selectedPath={paths[0]} symbolsGeneration={1} getPreview={getPreview} />);
    expect(getPreview).toHaveBeenCalledTimes(1);

    // New run completes with identical path and bumped symbolsGeneration: old preview must clear.
    rerender(<PreviewTab paths={paths} selectedPath={null} symbolsGeneration={2} getPreview={getPreview} />);
    expect(screen.queryByText("// gen 1")).toBeNull();
    expect((screen.getByRole("combobox", { name: "Output assembly" }) as HTMLSelectElement).value).toBe("");
  });

  it("keepsTheUsersNewerSelection_whenADelayedSelectedPathArrivesWithoutContextChange", async () => {
    const twoPaths = ["C:/out/A.dll", "C:/out/B.dll"];
    let resolveB!: (result: PreviewResult) => void;
    const getPreview = vi.fn((path: string) => {
      if (path === twoPaths[1]) return new Promise<PreviewResult>((resolve) => (resolveB = resolve));
      return new Promise<PreviewResult>(() => {});
    });

    const { rerender } = render(<PreviewTab paths={twoPaths} selectedPath={null} symbolsGeneration={1} getPreview={getPreview} />);
    const select = screen.getByRole("combobox", { name: "Output assembly" }) as HTMLSelectElement;

    fireEvent.change(select, { target: { value: twoPaths[0] } });
    fireEvent.change(select, { target: { value: twoPaths[1] } });
    expect(select.value).toBe(twoPaths[1]);

    // Delayed results.changed echoes the earlier selection "A" without changing paths or symbolsGeneration.
    rerender(<PreviewTab paths={twoPaths} selectedPath={twoPaths[0]} symbolsGeneration={1} getPreview={getPreview} />);
    expect(select.value).toBe(twoPaths[1]);

    resolveB({ path: twoPaths[1], text: "class B {}", error: null, hasPreview: true });
    expect(await screen.findByText("class B {}")).toBeTruthy();
    expect(select.value).toBe(twoPaths[1]);
  });

  it("refetchesPreview_whenPathsChangeAndChosenRemainsTheSamePath", async () => {
    const initialPaths = ["C:/out/A.dll"];
    const updatedPaths = ["C:/out/A.dll", "C:/out/B.dll"];
    const getPreview = vi
      .fn<(path: string) => Promise<PreviewResult>>()
      .mockResolvedValueOnce({ path: initialPaths[0], text: "// first run", error: null, hasPreview: true })
      .mockResolvedValueOnce({ path: initialPaths[0], text: "// second run", error: null, hasPreview: true });

    const { rerender } = render(
      <PreviewTab paths={initialPaths} selectedPath={initialPaths[0]} symbolsGeneration={1} getPreview={getPreview} />,
    );
    expect(await screen.findByText("// first run")).toBeTruthy();

    rerender(<PreviewTab paths={updatedPaths} selectedPath={initialPaths[0]} symbolsGeneration={1} getPreview={getPreview} />);

    expect(await screen.findByText("// second run")).toBeTruthy();
    expect(screen.queryByRole("status")).toBeNull();
    expect(getPreview).toHaveBeenCalledTimes(2);
  });
});
