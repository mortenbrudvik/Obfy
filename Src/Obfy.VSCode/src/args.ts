export type ObfyLevel = "minimal" | "standard" | "aggressive" | "custom";

export interface ObfyTaskDefinition {
  type: "obfy";
  input: string | string[];
  config?: string;
  output?: string;
  level?: ObfyLevel;
  merge?: boolean;
  dryRun?: boolean;
  incremental?: boolean;
  map?: string;
  report?: string;
  verbose?: boolean;
  noLogo?: boolean;
  cliPath?: string;
  cwd?: string;
  extraArgs?: string[];
}

export interface ConfigGenerateOptions {
  output?: string;
  level?: Exclude<ObfyLevel, "custom">;
  force?: boolean;
}

const VALID_LEVELS = new Set<string>(["minimal", "standard", "aggressive", "custom"]);

/**
 * Normalizes and validates the `input` field of an Obfy task definition.
 * Returns a non-empty array of trimmed input paths, or throws if missing/empty.
 */
export function normalizeInputs(input: string | string[] | undefined): string[] {
  if (typeof input === "string") {
    const trimmed = input.trim();
    if (!trimmed) {
      throw new Error("Obfy task 'input' must be a non-empty path.");
    }
    return [trimmed];
  }

  if (Array.isArray(input)) {
    const cleaned = input.map((item) => (typeof item === "string" ? item.trim() : "")).filter((item) => item.length > 0);
    if (cleaned.length === 0) {
      throw new Error("Obfy task 'input' array must contain at least one non-empty path.");
    }
    return cleaned;
  }

  throw new Error("Obfy task requires an 'input' string or non-empty string array.");
}

/**
 * Resolves the CLI binary path, preferring the task override, then the workspace setting, else `'obfy'`.
 */
export function resolveCliPath(taskOverride?: string, settingValue?: string): string {
  const fromTask = taskOverride?.trim();
  if (fromTask) {
    return fromTask;
  }
  const fromSetting = settingValue?.trim();
  if (fromSetting) {
    return fromSetting;
  }
  return "obfy";
}

/**
 * Builds the argv array for `obfy <input>... [options]`.
 * Respects the Obfy CLI contract: when `config` (`-c`) is provided, `--level` (`-l`) is omitted
 * because the CLI ignores `-l` and warns when both are passed.
 */
export function buildObfuscateArgs(definition: ObfyTaskDefinition): string[] {
  const inputs = normalizeInputs(definition.input);
  const args: string[] = [...inputs];

  const config = definition.config?.trim();
  if (config) {
    args.push("-c", config);
  } else if (definition.level) {
    const normalized = definition.level.trim().toLowerCase();
    if (!VALID_LEVELS.has(normalized)) {
      throw new Error(`Unsupported Obfy level '${definition.level}'. Expected minimal, standard, aggressive, or custom.`);
    }
    args.push("-l", normalized);
  }

  const output = definition.output?.trim();
  if (output) {
    args.push("-o", output);
  }

  if (definition.merge) {
    args.push("--merge");
  }
  if (definition.dryRun) {
    args.push("--dry-run");
  }
  if (definition.incremental) {
    args.push("--incremental");
  }

  const map = definition.map?.trim();
  if (map) {
    args.push("--map", map);
  }

  const report = definition.report?.trim();
  if (report) {
    args.push("--report", report);
  }

  if (definition.verbose) {
    args.push("--verbose");
  }
  if (definition.noLogo) {
    args.push("--no-logo");
  }

  if (Array.isArray(definition.extraArgs)) {
    for (const extra of definition.extraArgs) {
      if (typeof extra === "string" && extra.length > 0) {
        args.push(extra);
      }
    }
  }

  return args;
}

/**
 * Builds the argv array for `obfy config generate [options]`.
 */
export function buildConfigGenerateArgs(options: ConfigGenerateOptions = {}): string[] {
  const args = ["config", "generate"];
  const output = options.output?.trim();
  if (output) {
    args.push("-o", output);
  }
  if (options.level) {
    args.push("-l", options.level);
  }
  if (options.force) {
    args.push("--force");
  }
  return args;
}
