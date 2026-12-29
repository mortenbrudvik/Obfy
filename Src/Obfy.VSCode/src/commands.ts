import { execFile } from "child_process";
import * as fs from "fs";
import * as path from "path";
import * as vscode from "vscode";
import { buildConfigGenerateArgs, resolveCliPath, type ObfyLevel, type ObfyTaskDefinition } from "./args";
import { findMatchingConfig, isSupportedInputFile } from "./discovery";
import { createObfyTask, readSettings } from "./taskProvider";

const EXCLUDE_GLOB = "**/{bin,obj,node_modules,.git,.vs,.worktrees}/**";

interface TargetQuickPickItem extends vscode.QuickPickItem {
  fsPath?: string;
  browse?: boolean;
}

async function pickWorkspaceFolder(): Promise<vscode.WorkspaceFolder | undefined> {
  const folders = vscode.workspace.workspaceFolders;
  if (!folders || folders.length === 0) {
    return undefined;
  }
  if (folders.length === 1) {
    return folders[0];
  }
  return vscode.window.showWorkspaceFolderPick({ placeHolder: "Select a workspace folder for Obfy" });
}

async function pickTargetFile(folder?: vscode.WorkspaceFolder): Promise<string | undefined> {
  const items: TargetQuickPickItem[] = [];
  const activePath = vscode.window.activeTextEditor?.document.uri.fsPath;
  if (activePath && isSupportedInputFile(activePath)) {
    items.push({
      label: `$(file) ${path.basename(activePath)}`,
      description: "Active file",
      detail: activePath,
      fsPath: activePath,
    });
  }

  if (folder) {
    const uris = await vscode.workspace.findFiles(
      new vscode.RelativePattern(folder, "**/*.{sln,slnx,csproj,vbproj,fsproj}"),
      EXCLUDE_GLOB,
      100,
    );
    const sorted = uris
      .map((uri) => uri.fsPath)
      .filter((fsPath) => fsPath !== activePath)
      .sort((a, b) => a.localeCompare(b, "en", { sensitivity: "base" }));

    for (const fsPath of sorted) {
      const rel = path.relative(folder.uri.fsPath, fsPath);
      items.push({
        label: rel,
        description: path.extname(fsPath).toLowerCase(),
        fsPath,
      });
    }
  }

  items.push({
    label: "$(folder-opened) Browse for file...",
    description: "Select a .dll, .exe, .cs, .sln, .slnx, or project file",
    browse: true,
  });

  const picked = await vscode.window.showQuickPick(items, {
    title: "Obfy: Select input to protect",
    placeHolder: "Choose a solution, project, assembly, or C# source file",
  });

  if (!picked) {
    return undefined;
  }

  if (picked.browse) {
    const selected = await vscode.window.showOpenDialog({
      canSelectMany: false,
      defaultUri: folder?.uri,
      filters: {
        "Obfy Inputs": ["dll", "exe", "cs", "sln", "slnx", "csproj", "vbproj", "fsproj"],
      },
    });
    return selected?.[0]?.fsPath;
  }

  return picked.fsPath;
}

async function runObfuscateCommand(dryRun: boolean): Promise<void> {
  const folder = await pickWorkspaceFolder();
  const targetPath = await pickTargetFile(folder);
  if (!targetPath) {
    return;
  }

  const targetFolder = vscode.workspace.getWorkspaceFolder(vscode.Uri.file(targetPath)) ?? folder;
  const settings = readSettings(targetFolder?.uri);

  let matchedConfig: string | undefined;
  if (targetFolder) {
    const configUris = await vscode.workspace.findFiles(
      new vscode.RelativePattern(targetFolder, "**/{obfy.json,*.obfy.json}"),
      EXCLUDE_GLOB,
      100,
    );
    matchedConfig = findMatchingConfig(
      targetFolder.uri.fsPath,
      targetPath,
      configUris.map((uri) => uri.fsPath),
      settings.defaultConfig,
    );
  }

  const inputArg = targetFolder ? path.relative(targetFolder.uri.fsPath, targetPath) : targetPath;
  const definition: ObfyTaskDefinition = {
    type: "obfy",
    input: inputArg,
    ...(matchedConfig ? { config: matchedConfig } : { level: settings.defaultLevel }),
    ...(settings.defaultOutput.trim() ? { output: settings.defaultOutput.trim() } : {}),
    ...(dryRun ? { dryRun: true } : {}),
  };

  const label = `${dryRun ? "dry-run" : "obfuscate"} ${path.basename(targetPath)}`;
  const scope = targetFolder ?? vscode.TaskScope.Workspace;
  const task = createObfyTask(definition, scope, label, settings, !dryRun);
  await vscode.tasks.executeTask(task);
}

async function runGenerateConfigCommand(): Promise<void> {
  const folder = await pickWorkspaceFolder();
  if (!folder) {
    void vscode.window.showErrorMessage("Open a workspace folder before generating an obfy.json file.");
    return;
  }

  const levelPick = await vscode.window.showQuickPick<vscode.QuickPickItem & { level: Exclude<ObfyLevel, "custom"> }>(
    [
      { label: "standard", description: "Recommended: symbol renaming, string & constant encryption, control flow", level: "standard" },
      { label: "minimal", description: "Lightest: symbol renaming and debug metadata removal", level: "minimal" },
      { label: "aggressive", description: "Maximum preset protection (test thoroughly)", level: "aggressive" },
    ],
    {
      title: "Obfy: Select preset level for obfy.json",
      placeHolder: "Choose a protection preset",
    },
  );
  if (!levelPick) {
    return;
  }

  const settings = readSettings(folder.uri);
  const defaultFileName = settings.defaultConfig.trim() || "obfy.json";
  const outputPath = path.join(folder.uri.fsPath, defaultFileName);

  let force = false;
  if (fs.existsSync(outputPath)) {
    const overwrite = await vscode.window.showWarningMessage(
      `${defaultFileName} already exists in ${folder.name}. Overwrite it?`,
      { modal: true },
      "Overwrite",
    );
    if (overwrite !== "Overwrite") {
      return;
    }
    force = true;
  }

  const cli = resolveCliPath(undefined, settings.cliPath);
  const args = buildConfigGenerateArgs({ output: outputPath, level: levelPick.level, force });

  await new Promise<void>((resolve) => {
    execFile(cli, args, { cwd: folder.uri.fsPath }, async (error, _stdout, stderr) => {
      if (error) {
        const details = stderr?.trim() || error.message;
        void vscode.window.showErrorMessage(`Obfy could not generate ${defaultFileName}: ${details}`);
        resolve();
        return;
      }

      const doc = await vscode.workspace.openTextDocument(vscode.Uri.file(outputPath));
      await vscode.window.showTextDocument(doc);
      void vscode.window.showInformationMessage(`Generated ${defaultFileName} (${levelPick.level}).`);
      resolve();
    });
  });
}

export function registerCommands(): vscode.Disposable[] {
  return [
    vscode.commands.registerCommand("obfy.obfuscate", () => runObfuscateCommand(false)),
    vscode.commands.registerCommand("obfy.dryRun", () => runObfuscateCommand(true)),
    vscode.commands.registerCommand("obfy.generateConfig", () => runGenerateConfigCommand()),
  ];
}
