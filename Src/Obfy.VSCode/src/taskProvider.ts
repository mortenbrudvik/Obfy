import * as path from "path";
import * as vscode from "vscode";
import { buildObfuscateArgs, resolveCliPath, type ObfyLevel, type ObfyTaskDefinition } from "./args";
import { discoverWorkspaceTasks } from "./discovery";

export const OBFY_TASK_TYPE = "obfy";
export const OBFY_PROBLEM_MATCHER = "$obfy";

const EXCLUDE_GLOB = "**/{bin,obj,node_modules,.git,.vs,.worktrees}/**";

export interface ObfyExtensionSettings {
  cliPath: string;
  defaultConfig: string;
  defaultLevel: Exclude<ObfyLevel, "custom">;
  defaultOutput: string;
  autoDetectTasks: boolean;
}

export function readSettings(scope?: vscode.ConfigurationScope): ObfyExtensionSettings {
  const cfg = vscode.workspace.getConfiguration("obfy", scope);
  const rawLevel = cfg.get<string>("defaultLevel", "standard");
  const defaultLevel: Exclude<ObfyLevel, "custom"> =
    rawLevel === "minimal" || rawLevel === "aggressive" ? rawLevel : "standard";

  return {
    cliPath: cfg.get<string>("cliPath", "obfy"),
    defaultConfig: cfg.get<string>("defaultConfig", "obfy.json"),
    defaultLevel,
    defaultOutput: cfg.get<string>("defaultOutput", ""),
    autoDetectTasks: cfg.get<boolean>("autoDetectTasks", true),
  };
}

/**
 * Resolves a task working directory relative to the workspace folder when needed.
 */
export function resolveCwd(definitionCwd: string | undefined, folderPath: string | undefined): string | undefined {
  const trimmed = definitionCwd?.trim();
  if (!trimmed) {
    return folderPath;
  }
  if (path.isAbsolute(trimmed) || !folderPath) {
    return trimmed;
  }
  return path.resolve(folderPath, trimmed);
}

/**
 * Creates a `vscode.Task` backed by `vscode.ProcessExecution` (no shell interpolation)
 * with the `$obfy` problem matcher attached.
 */
export function createObfyTask(
  definition: ObfyTaskDefinition,
  scope: vscode.WorkspaceFolder | vscode.TaskScope,
  label: string,
  settings: Pick<ObfyExtensionSettings, "cliPath">,
  isBuildGroup = true,
): vscode.Task {
  const cli = resolveCliPath(definition.cliPath, settings.cliPath);
  const args = buildObfuscateArgs(definition);
  const folderPath = typeof scope === "object" && "uri" in scope ? scope.uri.fsPath : undefined;
  const cwd = resolveCwd(definition.cwd, folderPath);

  const execution = new vscode.ProcessExecution(cli, args, cwd ? { cwd } : undefined);
  const task = new vscode.Task(definition, scope, label, "obfy", execution, [OBFY_PROBLEM_MATCHER]);
  if (isBuildGroup) {
    task.group = vscode.TaskGroup.Build;
  }
  return task;
}

/**
 * VS Code `TaskProvider` for `"type": "obfy"` tasks.
 */
export class ObfyTaskProvider implements vscode.TaskProvider {
  public async provideTasks(token?: vscode.CancellationToken): Promise<vscode.Task[]> {
    const folders = vscode.workspace.workspaceFolders;
    if (!folders || folders.length === 0) {
      return [];
    }

    const tasks: vscode.Task[] = [];

    for (const folder of folders) {
      if (token?.isCancellationRequested) {
        return tasks;
      }

      const settings = readSettings(folder.uri);
      if (!settings.autoDetectTasks) {
        continue;
      }

      const [targetUris, configUris] = await Promise.all([
        vscode.workspace.findFiles(
          new vscode.RelativePattern(folder, "**/*.{sln,slnx,csproj,vbproj,fsproj}"),
          EXCLUDE_GLOB,
          100,
          token,
        ),
        vscode.workspace.findFiles(
          new vscode.RelativePattern(folder, "**/{obfy.json,*.obfy.json}"),
          EXCLUDE_GLOB,
          100,
          token,
        ),
      ]);

      const specs = discoverWorkspaceTasks(
        folder.uri.fsPath,
        targetUris.map((uri) => uri.fsPath),
        configUris.map((uri) => uri.fsPath),
        {
          defaultConfig: settings.defaultConfig,
          defaultLevel: settings.defaultLevel,
          defaultOutput: settings.defaultOutput,
        },
      );

      for (const spec of specs) {
        tasks.push(createObfyTask(spec.definition, folder, spec.label, settings, spec.isBuild));
      }
    }

    return tasks;
  }

  public resolveTask(task: vscode.Task): vscode.Task | undefined {
    const raw = task.definition;
    if (raw.type !== OBFY_TASK_TYPE || !raw.input) {
      return undefined;
    }

    const definition = raw as ObfyTaskDefinition;
    const scope = task.scope ?? vscode.TaskScope.Workspace;
    const configScope = typeof scope === "object" && "uri" in scope ? scope.uri : undefined;
    const settings = readSettings(configScope);

    const resolved = createObfyTask(definition, scope, task.name || "obfuscate", settings, !definition.dryRun);
    if (task.problemMatchers && task.problemMatchers.length > 0) {
      resolved.problemMatchers = task.problemMatchers;
    }
    if (task.group) {
      resolved.group = task.group;
    }
    return resolved;
  }
}
