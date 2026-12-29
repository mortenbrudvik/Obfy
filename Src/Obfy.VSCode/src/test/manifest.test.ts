import * as assert from "node:assert/strict";
import * as fs from "node:fs";
import * as path from "node:path";
import { describe, it } from "node:test";

const manifestPath = path.resolve(__dirname, "..", "..", "package.json");
const manifest = JSON.parse(fs.readFileSync(manifestPath, "utf8")) as {
  main: string;
  activationEvents: string[];
  contributes: {
    commands: Array<{ command: string; title: string; category?: string }>;
    configuration: { properties: Record<string, unknown> };
    taskDefinitions: Array<{ type: string; required?: string[]; properties: Record<string, unknown> }>;
    jsonValidation: Array<{ fileMatch: string[]; url: string }>;
    problemMatchers: Array<{
      name: string;
      owner: string;
      pattern: { regexp: string; file: number; line: number; column: number; severity: number; message: number };
    }>;
  };
};

describe("package.json manifest contract", () => {
  it("points main at the compiled extension entry point", () => {
    assert.equal(manifest.main, "./out/extension.js");
    assert.ok(fs.existsSync(path.resolve(__dirname, "..", "extension.js")));
  });

  it("declares the obfy task definition and activation event", () => {
    assert.ok(manifest.activationEvents.includes("onTaskType:obfy"));
    const def = manifest.contributes.taskDefinitions.find((t) => t.type === "obfy");
    assert.ok(def);
    assert.deepEqual(def.required, ["input"]);
    for (const key of ["input", "config", "output", "level", "merge", "dryRun", "incremental", "map", "report", "verbose", "noLogo", "cliPath", "cwd", "extraArgs"]) {
      assert.ok(key in def.properties, `Missing taskDefinition property '${key}'`);
    }
  });

  it("contributes Obfy commands and configuration settings", () => {
    assert.deepEqual(
      manifest.contributes.commands.map((c) => c.command),
      ["obfy.obfuscate", "obfy.dryRun", "obfy.generateConfig"],
    );
    for (const setting of ["obfy.cliPath", "obfy.defaultConfig", "obfy.defaultLevel", "obfy.defaultOutput", "obfy.autoDetectTasks"]) {
      assert.ok(setting in manifest.contributes.configuration.properties, `Missing setting '${setting}'`);
    }
  });

  it("preserves jsonValidation and the $obfy problem matcher regex contract", () => {
    assert.deepEqual(manifest.contributes.jsonValidation[0].fileMatch, ["obfy.json", "*.obfy.json"]);
    assert.match(manifest.contributes.jsonValidation[0].url, /schemas\/obfy\.schema\.json$/);

    const matcher = manifest.contributes.problemMatchers[0];
    assert.equal(matcher.name, "obfy");
    const regex = new RegExp(matcher.pattern.regexp);
    const sample = "C:\\src\\App.dll(1,1): error: bad image";
    const match = regex.exec(sample);
    assert.ok(match);
    assert.equal(match[matcher.pattern.file], "C:\\src\\App.dll");
    assert.equal(match[matcher.pattern.line], "1");
    assert.equal(match[matcher.pattern.column], "1");
    assert.equal(match[matcher.pattern.severity], "error");
    assert.equal(match[matcher.pattern.message], "bad image");
  });
});
