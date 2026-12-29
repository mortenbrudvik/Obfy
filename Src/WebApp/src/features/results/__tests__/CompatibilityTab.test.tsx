import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("../../../interop/WebViewApiClient", () => ({ apiClient: { call: vi.fn(), on: vi.fn(() => vi.fn()) } }));

import { apiClient } from "../../../interop/WebViewApiClient";
import { mockBridge } from "../../../test/bridge";
import CompatibilityTab from "../CompatibilityTab";

describe("CompatibilityTab", () => {
  beforeEach(() => {
    vi.mocked(apiClient.call).mockClear();
  });

  it("displaysDetectedFrameworksAndRisks_andAppliesOneClickExclusion", async () => {
    const updatedPatches: unknown[] = [];
    mockBridge({
      "settings.get": () => ({
        revision: 1,
        level: "Standard",
        levelSummary: "",
        techniques: [],
        errors: [],
        configPath: null,
        dirty: false,
        runtimeProfile: "Default",
        exclusions: { namespaces: [], types: ["Existing.Type"], methods: [] },
        inclusions: { namespaces: [], types: [], methods: [] },
        choices: { levels: [], algorithms: [], controlFlowModes: [], namingModes: [], runtimeProfiles: [], packingRids: [], nativeOffloadAbis: [] },
        pendingConfigDrop: false,
      }),
      "settings.update": (params) => {
        updatedPatches.push(params);
        return {};
      },
    });

    const analyzeRisks = vi
      .fn()
      .mockResolvedValueOnce({
        assemblies: [
          {
            name: "App.dll",
            path: "C:\\app\\App.dll",
            totalTypes: 12,
            totalMethods: 40,
            detectedFrameworks: [
              { framework: "Entity Framework Core", preservedTypes: 2, preservedMembers: 6, reasons: ["DbContext subclass"] },
            ],
            risks: [
              {
                severity: "High",
                category: "DynamicTypeLookup",
                location: "App.Loader.Run",
                pattern: "Type.GetType",
                targetSymbol: "App.Plugin",
                message: "Looks up App.Plugin by name.",
                suggestedExclusionKind: "type",
                suggestedExclusionPattern: "App.Plugin",
              },
            ],
            error: null,
          },
        ],
        totalFrameworks: 1,
        highCount: 1,
        mediumCount: 0,
        infoCount: 0,
      })
      .mockResolvedValueOnce({
        assemblies: [
          {
            name: "App.dll",
            path: "C:\\app\\App.dll",
            totalTypes: 12,
            totalMethods: 40,
            detectedFrameworks: [
              { framework: "Entity Framework Core", preservedTypes: 2, preservedMembers: 6, reasons: ["DbContext subclass"] },
            ],
            risks: [],
            error: null,
          },
        ],
        totalFrameworks: 1,
        highCount: 0,
        mediumCount: 0,
        infoCount: 0,
      });

    render(<CompatibilityTab analyzeRisks={analyzeRisks} />);

    expect(await screen.findByText("Entity Framework Core")).toBeTruthy();
    expect(screen.getByText("Looks up App.Plugin by name.")).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "Add exclusion" }));

    await waitFor(() => expect(updatedPatches).toHaveLength(1));
    expect(updatedPatches[0]).toEqual({ patch: { "exclusions.types": ["Existing.Type", "App.Plugin"] } });
    expect(await screen.findByText("No reflection or serialization compatibility risks detected.")).toBeTruthy();
  });
});
