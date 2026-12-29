import * as path from "path";
import type { ObfyLevel, ObfyTaskDefinition } from "./args";

export interface DiscoveredTaskSpec {
  label: string;
  definition: ObfyTaskDefinition;
  isBuild: boolean;
}

export interface DiscoveryOptions {
  defaultConfig: string;
  defaultLevel: Exclude<ObfyLevel, "custom">;
  defaultOutput?: string;
}

const SOLUTION_EXTENSIONS = new Set([".sln", ".slnx"]);
const PROJECT_EXTENSIONS = new Set([".csproj", ".vbproj", ".fsproj"]);
const SUPPORTED_TARGET_EXTENSIONS = new Set([
  ".sln",
  ".slnx",
  ".csproj",
  ".vbproj",
  ".fsproj",
  ".dll",
  ".exe",
  ".cs",
]);

/**
 * Returns true if the path has an extension accepted as an Obfy input.
 */
export function isSupportedInputFile(filePath: string): boolean {
  return SUPPORTED_TARGET_EXTENSIONS.has(path.extname(filePath).toLowerCase());
}

/**
 * Normalizes relative paths to forward slashes for portable task definitions across OSes.
 */
function toPosixRelative(workspaceRoot: string, absolutePath: string): string {
  const rel = path.relative(workspaceRoot, absolutePath);
  return rel.split(path.sep).join("/");
}

/**
 * Finds the best matching config file for a target:
 * 1. `<targetDir>/<defaultConfig>` (e.g. `src/MyApp/obfy.json`)
 * 2. `<workspaceRoot>/<defaultConfig>` (e.g. `obfy.json`)
 */
export function findMatchingConfig(
  workspaceRoot: string,
  targetPath: string,
  configFiles: readonly string[],
  defaultConfigName: string,
): string | undefined {
  const wanted = defaultConfigName.trim() || "obfy.json";
  const normalizedConfigs = new Map<string, string>();
  for (const cfg of configFiles) {
    const rel = toPosixRelative(workspaceRoot, cfg);
    normalizedConfigs.set(rel.toLowerCase(), rel);
  }

  const targetDir = path.dirname(targetPath);
  const siblingKey = toPosixRelative(workspaceRoot, path.join(targetDir, wanted)).toLowerCase();
  const sibling = normalizedConfigs.get(siblingKey);
  if (sibling) {
    return sibling;
  }

  const rootKey = toPosixRelative(workspaceRoot, path.join(workspaceRoot, wanted)).toLowerCase();
  return normalizedConfigs.get(rootKey);
}

/**
 * Builds auto-discovered Obfy tasks for a workspace folder from lists of candidate
 * solution/project files and config files. Solutions are ordered ahead of projects.
 */
export function discoverWorkspaceTasks(
  workspaceRoot: string,
  candidateTargets: readonly string[],
  configFiles: readonly string[],
  options: DiscoveryOptions,
): DiscoveredTaskSpec[] {
  const solutions: string[] = [];
  const projects: string[] = [];

  for (const filePath of candidateTargets) {
    const ext = path.extname(filePath).toLowerCase();
    if (SOLUTION_EXTENSIONS.has(ext)) {
      solutions.push(filePath);
    } else if (PROJECT_EXTENSIONS.has(ext)) {
      projects.push(filePath);
    }
  }

  const sortRel = (a: string, b: string) =>
    toPosixRelative(workspaceRoot, a).localeCompare(toPosixRelative(workspaceRoot, b), "en", { sensitivity: "base" });

  solutions.sort(sortRel);
  projects.sort(sortRel);

  const orderedTargets = [...solutions, ...projects];
  const output = options.defaultOutput?.trim() || undefined;
  const specs: DiscoveredTaskSpec[] = [];

  for (const target of orderedTargets) {
    const relTarget = toPosixRelative(workspaceRoot, target);
    const matchedConfig = findMatchingConfig(workspaceRoot, target, configFiles, options.defaultConfig);

    const baseDef: ObfyTaskDefinition = {
      type: "obfy",
      input: relTarget,
      ...(matchedConfig ? { config: matchedConfig } : { level: options.defaultLevel }),
      ...(output ? { output } : {}),
    };

    specs.push({
      label: `obfuscate ${relTarget}`,
      definition: baseDef,
      isBuild: true,
    });

    specs.push({
      label: `dry-run ${relTarget}`,
      definition: { ...baseDef, dryRun: true },
      isBuild: false,
    });
  }

  return specs;
}
