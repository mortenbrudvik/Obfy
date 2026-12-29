import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import DecodeTraceTab from "../DecodeTraceTab";

describe("DecodeTraceTab", () => {
  it("decodesStackTraceAgainstCurrentRun_andAllowsPickingExternalMap", async () => {
    const decodeTrace = vi.fn().mockResolvedValue({
      decodedText: "   at App.Service.Run()",
      totalFrames: 1,
      resolvedFrames: 1,
      ambiguousFrames: 0,
      unmappedFrames: 0,
      mapSource: "Current run",
    });
    const pickDecodeMap = vi.fn().mockResolvedValue({
      picked: true,
      path: "C:\\maps\\release.map.json",
    });

    render(
      <DecodeTraceTab
        hasCurrentRunSymbols={true}
        decodeTrace={decodeTrace}
        pickDecodeMap={pickDecodeMap}
      />,
    );

    const textarea = screen.getByLabelText("Obfuscated stack trace");
    fireEvent.change(textarea, { target: { value: "   at a.A.b()" } });
    fireEvent.click(screen.getByRole("button", { name: "Decode" }));

    await waitFor(() => expect(decodeTrace).toHaveBeenCalledWith("   at a.A.b()", null));
    expect((await screen.findByTestId("decoded-trace-output")).textContent).toContain("at App.Service.Run()");
    expect(screen.getByText("1 resolved · 0 ambiguous · 0 unmapped")).toBeTruthy();

    // Pick an external map file and re-decode with it.
    fireEvent.click(screen.getByRole("button", { name: "Choose map file…" }));
    expect(await screen.findByText("Using map: C:\\maps\\release.map.json")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Decode" }));
    await waitFor(() => expect(decodeTrace).toHaveBeenCalledWith("   at a.A.b()", "C:\\maps\\release.map.json"));

    // Clear resets input and output.
    fireEvent.click(screen.getByRole("button", { name: "Clear" }));
    expect((textarea as HTMLTextAreaElement).value).toBe("");
    expect(screen.queryByTestId("decoded-trace-output")).toBeNull();
  });
});
