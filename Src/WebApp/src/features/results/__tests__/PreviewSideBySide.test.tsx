import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import PreviewTab from "../PreviewTab";

describe("PreviewTab side-by-side inspector", () => {
  it("renders before/after panes with line expansion badge and toggles back to obfuscated-only view", async () => {
    const outPath = "C:/out/MyApp.dll";
    const getPreview = vi.fn(async () => ({
      path: outPath,
      text: "line1\nline2\nline3\nline4\nline5\nline6",
      error: null,
      originalPath: "C:/in/MyApp.dll",
      originalText: "orig1\norig2",
      originalError: null,
      hasPreview: true,
    }));

    render(
      <PreviewTab
        paths={[outPath]}
        selectedPath={outPath}
        getPreview={getPreview}
      />,
    );

    const split = await screen.findByTestId("preview-side-by-side");
    expect(split.textContent).toContain("Original (Before)");
    expect(split.textContent).toContain("Obfuscated (After)");
    expect(split.textContent).toContain("orig1");
    expect(split.textContent).toContain("line6");
    expect(screen.getByTestId("preview-diff-stats").textContent).toContain("2 → 6 lines (3.0x)");

    fireEvent.click(screen.getByRole("button", { name: "Obfuscated Only" }));
    expect(screen.queryByTestId("preview-side-by-side")).toBeNull();
    expect(screen.getByRole("region").textContent).toContain("line6");
  });
});
