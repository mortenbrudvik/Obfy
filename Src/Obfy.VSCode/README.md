# Obfy for Visual Studio Code

Obfuscate .NET assemblies, solutions, projects, and C# source directly from VS Code using the [Obfy](https://github.com/mortenbrudvik/Obfy) CLI.

## Features

- **`obfy` Task Provider (`"type": "obfy"`):** Automatically discovers `.sln`, `.slnx`, `.csproj`, `.vbproj`, and `.fsproj` targets in your workspace, pairs them with the nearest `obfy.json` when present, and registers both **obfuscate** and **dry-run** tasks backed by `ProcessExecution` (no shell interpolation).
- **Commands (Command Palette):**
  - `Obfy: Obfuscate...` — pick the active file, a discovered solution/project, or browse for any `.dll`/`.exe`/`.cs`/`.sln`/`.csproj` to run Obfy as a VS Code task.
  - `Obfy: Analyze (Dry Run)...` — run `obfy --dry-run` on a target to inspect warnings and errors in the Problems panel without writing output.
  - `Obfy: Generate Configuration (obfy.json)` — run `obfy config generate` with your chosen preset (`minimal`, `standard`, or `aggressive`) and open the generated config with schema validation.
- **JSON Schema Validation:** Automatic validation and IntelliSense for `obfy.json` and `*.obfy.json` via the Obfy JSON Schema.
- **Problem Matcher (`$obfy`):** Captures `path(line,column): error|warning: message` lines from the Obfy CLI directly into VS Code's Problems panel.

## Requirements

1. Install the Obfy CLI (`obfy` on `PATH`), or configure `obfy.cliPath`:
   ```bash
   dotnet tool install --global Obfy
   ```
   (On Windows you can also install via the Microsoft Store or `ObfySetup-*.exe`.)

## Custom Tasks (`tasks.json`)

Use the built-in `"type": "obfy"` task definition instead of hand-writing shell commands:

```json
{
  "version": "2.0.0",
  "tasks": [
    {
      "label": "Obfy: Protect Release",
      "type": "obfy",
      "input": "MyApp.sln",
      "config": "obfy.json",
      "output": "obfuscated/",
      "report": "obfuscated/report.html",
      "map": "obfuscated/symbolmap.json",
      "problemMatcher": ["$obfy"]
    }
  ]
}
```

Supported properties on `"type": "obfy"` tasks:

| Property | Type | Description |
|----------|------|-------------|
| `input` | `string \| string[]` | **Required.** One or more input paths (`.dll`, `.exe`, `.cs`, `.sln`, `.slnx`, `.csproj`, `.vbproj`, `.fsproj`). |
| `config` | `string` | Path to `obfy.json` (`-c`). When set, `level` is omitted. |
| `output` | `string` | Output directory (`-o`). Omit to use Obfy CLI default output locations. |
| `level` | `"minimal" \| "standard" \| "aggressive" \| "custom"` | Preset level (`-l`), used when `config` is omitted. |
| `merge` | `boolean` | Merge multiple input assemblies (`--merge`). |
| `dryRun` | `boolean` | Analyze only without writing output (`--dry-run`). |
| `incremental` | `boolean` | Enable incremental caching (`--incremental`). |
| `map` | `string` | Write symbol mapping JSON (`--map`). |
| `report` | `string` | Write HTML or JSON obfuscation report (`--report`). |
| `verbose` | `boolean` | Verbose CLI output (`--verbose`). |
| `noLogo` | `boolean` | Suppress CLI banner (`--no-logo`). |
| `cliPath` | `string` | Override `obfy.cliPath` for this task. |
| `cwd` | `string` | Working directory (defaults to the workspace folder). |
| `extraArgs` | `string[]` | Extra CLI arguments appended verbatim. |

## Extension Settings

| Setting | Default | Description |
|---------|---------|-------------|
| `obfy.cliPath` | `"obfy"` | Path to the Obfy CLI executable. |
| `obfy.defaultConfig` | `"obfy.json"` | Config file name paired with auto-discovered tasks. |
| `obfy.defaultLevel` | `"standard"` | Protection level for auto-discovered tasks without a paired config. |
| `obfy.defaultOutput` | `""` | Optional default `-o` output directory for auto-discovered tasks. |
| `obfy.autoDetectTasks` | `true` | Automatically discover tasks for `.sln`, `.slnx`, and project files. |

## Building & Testing From Source

```bash
cd Src/Obfy.VSCode
npm ci
npm test
```

To package a `.vsix` for local installation or publishing:

```bash
npx @vscode/vsce package
```

Platform recipes: see `docs/Unity.md` and `docs/Platforms.md` in the Obfy repository.
