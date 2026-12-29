import * as assert from "node:assert/strict";
import Module from "node:module";
import * as path from "node:path";
import { describe, it } from "node:test";

interface FakeExecution {
  process: string;
  args: string[];
  options?: { cwd?: string };
}

interface FakeTask {
  definition: Record<string, unknown>;
  scope: unknown;
  name: string;
  source: string;
  execution?: FakeExecution;
  problemMatchers: string[];
  group?: string;
}

function createVscodeMock(state: {
  folders: Array<{ name: string; uri: { fsPath: string } }>;
  config: Record<string, unknown>;
  targets: string[];
  configs: string[];
}) {
  class RelativePattern {
    constructor(
      public readonly base: unknown,
      public readonly pattern: string,
    ) {}
  }

  class ProcessExecution {
    constructor(
      public readonly process: string,
      public readonly args: string[],
      public readonly options?: { cwd?: string },
    ) {}
  }

  class Task implements FakeTask {
    public group?: string;
    public problemMatchers: string[];
    constructor(
      public readonly definition: Record<string, unknown>,
      public readonly scope: unknown,
      public readonly name: string,
      public readonly source: string,
      public readonly execution?: FakeExecution,
      problemMatchers?: string | string[],
    ) {
      this.problemMatchers = Array.isArray(problemMatchers)
        ? problemMatchers
        : problemMatchers
          ? [problemMatchers]
          : [];
    }
  }

  return {
    RelativePattern,
    ProcessExecution,
    Task,
    TaskGroup: { Build: "build" },
    TaskScope: { Workspace: 2 },
    workspace: {
      get workspaceFolders() {
        return state.folders;
      },
      getConfiguration(_section: string) {
        return {
          get<T>(key: string, defaultValue: T): T {
            return (key in state.config ? state.config[key] : defaultValue) as T;
          },
        };
      },
      async findFiles(pattern: { pattern: string }) {
        const list = pattern.pattern.includes("obfy.json") ? state.configs : state.targets;
        return list.map((fsPath) => ({ fsPath }));
      },
    },
  };
}

function loadTaskProviderWithMock(vscodeMock: unknown) {
  type ModuleLoader = (request: string, parent: unknown, isMain: boolean) => unknown;
  const mod = Module as unknown as { _load: ModuleLoader };
  const originalLoad = mod._load;
  const modulePath = require.resolve("../taskProvider");
  delete require.cache[modulePath];

  mod._load = function (request: string, parent: unknown, isMain: boolean) {
    if (request === "vscode") {
      return vscodeMock;
    }
    return originalLoad.call(this, request, parent, isMain);
  };

  try {
    return require(modulePath) as typeof import("../taskProvider");
  } finally {
    mod._load = originalLoad;
  }
}

describe("ObfyTaskProvider", () => {
  const root = path.resolve("/workspace/sample");
  const p = (...segments: string[]) => path.join(root, ...segments);

  it("provides auto-discovered ProcessExecution tasks with $obfy matcher", async () => {
    const mock = createVscodeMock({
      folders: [{ name: "sample", uri: { fsPath: root } }],
      config: { cliPath: "C:\\tools\\obfy.exe", defaultConfig: "obfy.json", defaultLevel: "standard", autoDetectTasks: true },
      targets: [p("Sample.sln")],
      configs: [p("obfy.json")],
    });

    const { ObfyTaskProvider } = loadTaskProviderWithMock(mock);
    const provider = new ObfyTaskProvider();
    const tasks = (await provider.provideTasks()) as unknown as FakeTask[];

    assert.equal(tasks.length, 2);
    assert.equal(tasks[0].name, "obfuscate Sample.sln");
    assert.equal(tasks[0].source, "obfy");
    assert.equal(tasks[0].group, "build");
    assert.deepEqual(tasks[0].problemMatchers, ["$obfy"]);
    assert.equal(tasks[0].execution?.process, "C:\\tools\\obfy.exe");
    assert.deepEqual(tasks[0].execution?.args, ["Sample.sln", "-c", "obfy.json"]);
    assert.equal(tasks[0].execution?.options?.cwd, root);

    assert.equal(tasks[1].name, "dry-run Sample.sln");
    assert.equal(tasks[1].group, undefined);
    assert.deepEqual(tasks[1].execution?.args, ["Sample.sln", "-c", "obfy.json", "--dry-run"]);
  });

  it("returns no tasks when autoDetectTasks is disabled", async () => {
    const mock = createVscodeMock({
      folders: [{ name: "sample", uri: { fsPath: root } }],
      config: { autoDetectTasks: false },
      targets: [p("Sample.sln")],
      configs: [],
    });

    const { ObfyTaskProvider } = loadTaskProviderWithMock(mock);
    const tasks = await new ObfyTaskProvider().provideTasks();
    assert.deepEqual(tasks, []);
  });

  it("resolves custom tasks.json 'obfy' definitions into ProcessExecution", () => {
    const mock = createVscodeMock({
      folders: [{ name: "sample", uri: { fsPath: root } }],
      config: { cliPath: "obfy" },
      targets: [],
      configs: [],
    });

    const { ObfyTaskProvider } = loadTaskProviderWithMock(mock);
    const provider = new ObfyTaskProvider();
    const inputTask = new mock.Task(
      {
        type: "obfy",
        input: ["App.dll", "Core.dll"],
        merge: true,
        output: "dist",
        cwd: "src",
      },
      { name: "sample", uri: { fsPath: root } },
      "Obfuscate merged",
      "Workspace",
    );

    const resolved = provider.resolveTask(inputTask as never) as unknown as FakeTask | undefined;
    assert.ok(resolved);
    assert.equal(resolved.name, "Obfuscate merged");
    assert.equal(resolved.execution?.process, "obfy");
    assert.deepEqual(resolved.execution?.args, ["App.dll", "Core.dll", "-o", "dist", "--merge"]);
    assert.equal(resolved.execution?.options?.cwd, path.resolve(root, "src"));
    assert.deepEqual(resolved.problemMatchers, ["$obfy"]);
  });

  it("ignores non-obfy or missing-input tasks in resolveTask", () => {
    const mock = createVscodeMock({
      folders: [],
      config: {},
      targets: [],
      configs: [],
    });

    const { ObfyTaskProvider } = loadTaskProviderWithMock(mock);
    const provider = new ObfyTaskProvider();

    assert.equal(provider.resolveTask(new mock.Task({ type: "shell" }, mock.TaskScope.Workspace, "other", "Workspace") as never), undefined);
    assert.equal(provider.resolveTask(new mock.Task({ type: "obfy" }, mock.TaskScope.Workspace, "bad", "Workspace") as never), undefined);
  });
});
