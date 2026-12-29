import * as assert from "node:assert/strict";
import { describe, it } from "node:test";
import { buildConfigGenerateArgs, buildObfuscateArgs, normalizeInputs, resolveCliPath } from "../args";

describe("normalizeInputs", () => {
  it("accepts a single trimmed input string", () => {
    assert.deepEqual(normalizeInputs("  MyApp.sln  "), ["MyApp.sln"]);
  });

  it("accepts an array of inputs and drops blank entries", () => {
    assert.deepEqual(normalizeInputs(["A.dll", "  ", "B.dll"]), ["A.dll", "B.dll"]);
  });

  it("throws when input is missing or whitespace", () => {
    assert.throws(() => normalizeInputs(undefined), /requires an 'input'/);
    assert.throws(() => normalizeInputs("   "), /non-empty path/);
    assert.throws(() => normalizeInputs([]), /at least one non-empty path/);
    assert.throws(() => normalizeInputs(["  "]), /at least one non-empty path/);
  });
});

describe("resolveCliPath", () => {
  it("prefers task override, then workspace setting, then default 'obfy'", () => {
    assert.equal(resolveCliPath("C:\\tools\\obfy.exe", "/usr/local/bin/obfy"), "C:\\tools\\obfy.exe");
    assert.equal(resolveCliPath("  ", "/usr/local/bin/obfy"), "/usr/local/bin/obfy");
    assert.equal(resolveCliPath(undefined, " "), "obfy");
    assert.equal(resolveCliPath(), "obfy");
  });
});

describe("buildObfuscateArgs", () => {
  it("builds args for a config-backed task and omits --level when config is set", () => {
    const args = buildObfuscateArgs({
      type: "obfy",
      input: "MyApp.sln",
      config: "obfy.json",
      level: "aggressive",
      output: "dist/obfuscated",
    });

    assert.deepEqual(args, ["MyApp.sln", "-c", "obfy.json", "-o", "dist/obfuscated"]);
  });

  it("includes --level when no config file is provided", () => {
    const args = buildObfuscateArgs({
      type: "obfy",
      input: "bin/Release/MyApp.dll",
      level: "aggressive",
    });

    assert.deepEqual(args, ["bin/Release/MyApp.dll", "-l", "aggressive"]);
  });

  it("supports multiple inputs and all optional flags", () => {
    const args = buildObfuscateArgs({
      type: "obfy",
      input: ["App.dll", "Lib.dll"],
      level: "standard",
      output: "out",
      merge: true,
      dryRun: true,
      incremental: true,
      map: "out/symbols.json",
      report: "out/report.html",
      verbose: true,
      noLogo: true,
      extraArgs: ["--preserve-public", "--virtualize"],
    });

    assert.deepEqual(args, [
      "App.dll",
      "Lib.dll",
      "-l",
      "standard",
      "-o",
      "out",
      "--merge",
      "--dry-run",
      "--incremental",
      "--map",
      "out/symbols.json",
      "--report",
      "out/report.html",
      "--verbose",
      "--no-logo",
      "--preserve-public",
      "--virtualize",
    ]);
  });

  it("rejects an unsupported level value", () => {
    assert.throws(
      () =>
        buildObfuscateArgs({
          type: "obfy",
          input: "MyApp.dll",
          level: "extreme" as never,
        }),
      /Unsupported Obfy level/,
    );
  });
});

describe("buildConfigGenerateArgs", () => {
  it("builds default generate args", () => {
    assert.deepEqual(buildConfigGenerateArgs(), ["config", "generate"]);
  });

  it("includes output, level, and --force when set", () => {
    assert.deepEqual(
      buildConfigGenerateArgs({ output: "obfy.json", level: "aggressive", force: true }),
      ["config", "generate", "-o", "obfy.json", "-l", "aggressive", "--force"],
    );
  });
});
