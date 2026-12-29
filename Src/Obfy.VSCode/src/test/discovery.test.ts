import * as assert from "node:assert/strict";
import * as path from "node:path";
import { describe, it } from "node:test";
import { discoverWorkspaceTasks, findMatchingConfig, isSupportedInputFile } from "../discovery";

const root = path.resolve("/workspace/demo");
const p = (...segments: string[]) => path.join(root, ...segments);

describe("isSupportedInputFile", () => {
  it("accepts all supported Obfy input extensions case-insensitively", () => {
    for (const file of ["App.dll", "App.EXE", "Program.cs", "App.sln", "App.slnx", "App.csproj", "App.vbproj", "App.fsproj"]) {
      assert.equal(isSupportedInputFile(file), true, file);
    }
  });

  it("rejects unsupported extensions", () => {
    for (const file of ["README.md", "obfy.json", "package.json", "notes.txt"]) {
      assert.equal(isSupportedInputFile(file), false, file);
    }
  });
});

describe("findMatchingConfig", () => {
  it("prefers a config next to the target over the workspace root config", () => {
    const configs = [p("obfy.json"), p("src", "App", "obfy.json")];
    const match = findMatchingConfig(root, p("src", "App", "App.csproj"), configs, "obfy.json");
    assert.equal(match, "src/App/obfy.json");
  });

  it("falls back to workspace root config when no sibling exists", () => {
    const configs = [p("obfy.json")];
    const match = findMatchingConfig(root, p("src", "Lib", "Lib.csproj"), configs, "obfy.json");
    assert.equal(match, "obfy.json");
  });

  it("returns undefined when no matching config exists", () => {
    const configs = [p("other", "obfy.json")];
    const match = findMatchingConfig(root, p("src", "Lib", "Lib.csproj"), configs, "obfy.json");
    assert.equal(match, undefined);
  });
});

describe("discoverWorkspaceTasks", () => {
  it("orders solutions ahead of projects and emits obfuscate + dry-run tasks per target", () => {
    const targets = [
      p("src", "Lib", "Lib.csproj"),
      p("Demo.sln"),
      p("src", "App", "App.csproj"),
      p("src", "App", "Program.cs"),
    ];
    const configs = [p("obfy.json"), p("src", "App", "obfy.json")];

    const tasks = discoverWorkspaceTasks(root, targets, configs, {
      defaultConfig: "obfy.json",
      defaultLevel: "standard",
      defaultOutput: "obfy-out",
    });

    assert.equal(tasks.length, 6);
    assert.deepEqual(
      tasks.map((t) => t.label),
      [
        "obfuscate Demo.sln",
        "dry-run Demo.sln",
        "obfuscate src/App/App.csproj",
        "dry-run src/App/App.csproj",
        "obfuscate src/Lib/Lib.csproj",
        "dry-run src/Lib/Lib.csproj",
      ],
    );

    // Demo.sln uses root obfy.json and omits level
    assert.deepEqual(tasks[0].definition, {
      type: "obfy",
      input: "Demo.sln",
      config: "obfy.json",
      output: "obfy-out",
    });
    assert.equal(tasks[0].isBuild, true);

    // dry-run sets dryRun: true and is not in Build group
    assert.deepEqual(tasks[1].definition, {
      type: "obfy",
      input: "Demo.sln",
      config: "obfy.json",
      output: "obfy-out",
      dryRun: true,
    });
    assert.equal(tasks[1].isBuild, false);

    // App.csproj pairs with its sibling src/App/obfy.json
    assert.equal(tasks[2].definition.config, "src/App/obfy.json");
    assert.equal(tasks[2].definition.level, undefined);

    // Lib.csproj falls back to root obfy.json
    assert.equal(tasks[4].definition.config, "obfy.json");
  });

  it("uses defaultLevel when no obfy.json is found", () => {
    const tasks = discoverWorkspaceTasks(root, [p("Demo.slnx")], [], {
      defaultConfig: "obfy.json",
      defaultLevel: "aggressive",
    });

    assert.equal(tasks.length, 2);
    assert.deepEqual(tasks[0].definition, {
      type: "obfy",
      input: "Demo.slnx",
      level: "aggressive",
    });
  });
});
