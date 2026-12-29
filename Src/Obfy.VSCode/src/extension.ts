import * as vscode from "vscode";
import { registerCommands } from "./commands";
import { OBFY_TASK_TYPE, ObfyTaskProvider } from "./taskProvider";

export function activate(context: vscode.ExtensionContext): void {
  const provider = new ObfyTaskProvider();
  context.subscriptions.push(
    vscode.tasks.registerTaskProvider(OBFY_TASK_TYPE, provider),
    ...registerCommands(),
  );
}

export function deactivate(): void {
  // All disposables are cleaned up via ExtensionContext.subscriptions.
}
