import { describe, expect, it } from "vitest";
import type { IndexHtmlTransformContext } from "vite";

import { CONTENT_SECURITY_POLICY, contentSecurityPolicy } from "../../build/contentSecurityPolicy";

describe("contentSecurityPolicy", () => {
  it("forbids network requests with connect-src 'none' in Release CSP", () => {
    const directives = CONTENT_SECURITY_POLICY.split(";").map((d) => d.trim());

    expect(directives).toContain("default-src 'self'");
    expect(directives).toContain("script-src 'self'");
    expect(directives).toContain("style-src 'self'");
    expect(directives).toContain("connect-src 'none'");
    expect(directives).toContain("object-src 'none'");
    expect(directives).toContain("base-uri 'none'");
    expect(directives).toContain("form-action 'none'");
  });

  it("injects the CSP meta tag into head-prepend on build only", () => {
    const plugin = contentSecurityPolicy();
    expect(plugin.apply).toBe("build");

    const transform = plugin.transformIndexHtml;
    expect(typeof transform).toBe("function");
    if (typeof transform !== "function") return;

    const tags = transform.call(
      {} as never,
      "<html><head></head><body></body></html>",
      {} as IndexHtmlTransformContext,
    );
    expect(tags).toEqual([
      {
        tag: "meta",
        attrs: { "http-equiv": "Content-Security-Policy", content: CONTENT_SECURITY_POLICY },
        injectTo: "head-prepend",
      },
    ]);
  });
});
