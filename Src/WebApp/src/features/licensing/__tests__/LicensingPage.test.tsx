import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

vi.mock("../../../interop/WebViewApiClient", () => ({
  apiClient: { call: vi.fn(), on: vi.fn(() => vi.fn()) },
}));

import { apiClient } from "../../../interop/WebViewApiClient";
import { mockBridge } from "../../../test/bridge";
import LicensingPage from "../LicensingPage";

describe("LicensingPage", () => {
  it("generates keys, computes HWID, signs a token, and verifies it offline", async () => {
    vi.mocked(apiClient.call).mockClear();
    mockBridge({
      "licensing.generateKeyPair": () => ({
        privateKeyPem: "-----BEGIN PRIVATE KEY-----\nPRIV\n-----END PRIVATE KEY-----",
        publicKeyPem: "-----BEGIN PUBLIC KEY-----\nPUB\n-----END PUBLIC KEY-----",
        keySizeBits: 3072,
      }),
      "licensing.hardwareId": () => ({ hardwareId: "hwid:abcdef0123456789abcdef0123456789" }),
      "licensing.sign": () => ({ token: "OBFYLIC1.abc.def" }),
      "licensing.verify": () => ({
        isValid: true,
        failureReason: "None",
        failureMessage: null,
        product: "MyApp",
        customer: "Acme Corp",
        email: null,
        issuedUtc: "2026-12-30T00:00:00Z",
        expiresUtc: "2027-12-31T00:00:00Z",
        maxMajorVersion: 2,
        features: ["pro"],
        hardwareId: "hwid:abcdef0123456789abcdef0123456789",
      }),
    });

    render(<LicensingPage />);

    const generateBtn = screen.getByRole("button", { name: "Generate Keypair" });
    expect(generateBtn.className).toContain("btn primary");
    expect(generateBtn.className).not.toContain("btn-primary");
    expect((screen.getByRole("button", { name: "Copy license token" }) as HTMLButtonElement).disabled).toBe(true);

    fireEvent.click(generateBtn);
    await screen.findByText(/Generated fresh RSA-3072 keypair/i);

    fireEvent.click(screen.getByRole("button", { name: "This Machine HWID" }));
    await screen.findByDisplayValue("hwid:abcdef0123456789abcdef0123456789");

    fireEvent.click(screen.getByRole("button", { name: "Sign License" }));
    await screen.findByDisplayValue("OBFYLIC1.abc.def");
    expect((screen.getByRole("button", { name: "Copy license token" }) as HTMLButtonElement).disabled).toBe(false);

    fireEvent.click(screen.getByRole("button", { name: "Verify Token" }));
    const result = await screen.findByTestId("verify-result");
    expect(result.textContent).toContain("VALID LICENSE");
    expect(result.textContent).toContain("Acme Corp");

    const calls = vi.mocked(apiClient.call).mock.calls;
    expect(calls.some(([svc, m]) => svc === "licensing" && m === "generateKeyPair")).toBe(true);
    expect(calls.some(([svc, m]) => svc === "licensing" && m === "sign")).toBe(true);
    expect(calls.some(([svc, m]) => svc === "licensing" && m === "verify")).toBe(true);
  });
});
