# Official Obfy GitHub Action

The repository root provides a cross-platform composite GitHub Action (`action.yml`) for running Obfy in CI/CD pipelines on `ubuntu-latest`, `macos-latest`, and `windows-latest`.

It installs the `Obfy` .NET global tool into `$RUNNER_TEMP/obfy-tool` (or reuses a pre-installed `obfy` binary / locally built CLI via `cli-path`), invokes Obfy with strict argument-array passing (no shell string interpolation of inputs), writes structured outputs (`exit-code`, `map-path`, `report-path`), and appends a summary table to `$GITHUB_STEP_SUMMARY`.

## Prerequisites

Install the .NET 10 SDK or runtime before calling the action:

```yaml
- uses: actions/setup-dotnet@v4
  with:
    dotnet-version: '10.x'
```

## Usage Examples

### Standard CI

Build and obfuscate a single assembly using the `Standard` preset (or an `obfy.json` config file):

```yaml
name: Build and Obfuscate

on:
  push:
    branches: [main]

jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4

      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.x'

      - name: Build
        run: dotnet build src/MyApp/MyApp.csproj -c Release

      - name: Obfuscate assembly
        uses: mortenbrudvik/Obfy@v2
        with:
          input: src/MyApp/bin/Release/net10.0/MyApp.dll
          output: dist
          level: Standard
          report: artifacts/obfy-report.html
```

> **Note:** Obfy writes only the protected assembly (plus sidecars like `.runtimeconfig.json` when native packing is enabled, or `link.xml` for `UnityIl2Cpp`). Copy sibling `.deps.json`, `.runtimeconfig.json`, and third-party dependency DLLs alongside the obfuscated output—or target the publish folder directly with `output:` to overwrite in place atomically.

### Reproducible Builds and Symbol Map Artifact Upload

Enable deterministic builds with `reproducible: 'true'` and an optional secret `seed`, write both a symbol map and a JSON report, and archive them as private CI artifacts so production stack traces can later be decoded with `obfy decode-trace`:

```yaml
name: Release Build (Reproducible)

on:
  push:
    tags: ['v*']

jobs:
  release:
    runs-on: windows-latest
    steps:
      - uses: actions/checkout@v4

      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.x'

      - name: Publish
        run: dotnet publish src/MyApp/MyApp.csproj -c Release -o dist

      - name: Obfuscate reproducibly
        id: obfy
        uses: mortenbrudvik/Obfy@v2
        with:
          input: dist/MyApp.dll
          output: dist
          config: obfy.json
          reproducible: 'true'
          seed: ${{ secrets.OBFY_BUILD_SEED }}
          map: artifacts/symbols.json
          report: artifacts/obfy-report.json

      - name: Upload symbol map and report
        if: always() && (steps.obfy.outputs.map-path != '' || steps.obfy.outputs.report-path != '')
        uses: actions/upload-artifact@v4
        with:
          name: obfy-diagnostics-${{ github.ref_name }}
          retention-days: 90
          path: |
            ${{ steps.obfy.outputs.map-path }}
            ${{ steps.obfy.outputs.report-path }}
```

The step summary never prints the raw `seed` value so repository secrets remain redacted.

### Pre-flight PR `analyze` Check

Run `obfy analyze` on pull requests to detect frameworks (ASP.NET Core, EF Core, System.Text.Json, Blazor, Unity, WPF/MAUI) and surface reflection compatibility risks without modifying build outputs:

```yaml
name: Obfy Reflection Risk Check

on:
  pull_request:

jobs:
  analyze:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4

      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.x'

      - name: Build
        run: dotnet build MyApp.sln -c Release

      - name: Run pre-flight analysis
        id: analyze
        uses: mortenbrudvik/Obfy@v2
        with:
          input: MyApp.sln
          config: obfy.json
          analyze: 'true'
          report: artifacts/reflection-risks.json

      - name: Upload analysis report
        if: always() && steps.analyze.outputs.report-path != ''
        uses: actions/upload-artifact@v4
        with:
          name: obfy-reflection-risks
          path: ${{ steps.analyze.outputs.report-path }}
```

When `analyze: 'true'` is set and `report` ends with `.json`, the action automatically passes `--format json` to `obfy analyze` unless `-f` / `--format` is already supplied in `extra-args`.

### Solution and Closed-Set Mode

Protect a full solution (`.sln` / `.slnx`) or multiple interdependent assemblies together so cross-assembly references remain consistent after symbol renaming:

```yaml
- name: Obfuscate solution as a closed set
  uses: mortenbrudvik/Obfy@v2
  with:
    input: MyApp.sln
    output: dist/protected
    config: obfy.json
    closed-set: 'true'
    map: artifacts/closed-set-map.json
```

You can also list multiple assemblies on separate lines (or space-separated):

```yaml
- name: Obfuscate multiple assemblies together
  uses: mortenbrudvik/Obfy@v2
  with:
    input: |
      dist/MyApp.dll
      dist/MyApp.Core.dll
      dist/MyApp.Data.dll
    output: dist/protected
    closed-set: 'true'
    level: Standard
```

### Testing a Locally Built CLI (`cli-path`)

When testing inside this repository or against a custom build without downloading from NuGet, pass `cli-path` pointing to either an `obfy` executable or `obfy.dll`:

```yaml
- name: Run local Obfy CLI build
  uses: ./
  with:
    cli-path: Src/Obfy.Console/bin/Release/net10.0/obfy.dll
    working-directory: examples/BasicConsoleApp
    input: bin/Release/net10.0/BasicConsoleApp.dll
    output: obfy-out
    level: Standard
```

## Inputs

| Input | Required | Default | Description |
| --- | --- | --- | --- |
| `input` | Yes | — | Path(s) to assembly (`.dll`, `.exe`, `.wasm`), `.csproj`, `.sln`, `.slnx`, or `.cs` source file(s). Accepts newline- or space-separated paths; quote paths containing spaces when multiple paths appear on one line. |
| `output` | No | — | Output file or directory path (`--output`). In `analyze` mode, used as the analysis report output file when `report` is not set. |
| `config` | No | — | Path to an `obfy.json` configuration file (`--config`). |
| `level` | No | — | Protection preset level (`Minimal`, `Standard`, `Aggressive`, `Custom`; `Basic` and `Maximum` are accepted as aliases for `Minimal` and `Aggressive`). Applied only when `config` is omitted. |
| `analyze` | No | `'false'` | When `'true'`, runs `obfy analyze` pre-flight reflection/framework analysis instead of obfuscation. |
| `closed-set` | No | `'false'` | When `'true'`, enables multi-assembly closed-set mode (passes `--closed-set` when supported by the CLI; Obfy automatically runs closed-set renaming for `.sln`/`.slnx`/`.csproj` and multi-assembly inputs). |
| `reproducible` | No | `'false'` | When `'true'`, passes `--reproducible` for deterministic builds. |
| `seed` | No | — | Deterministic seed value passed via `--seed <value>` (implies `--reproducible`). |
| `map` | No | — | Path to write the symbol map JSON file (`--map`). |
| `report` | No | — | Path to write the obfuscation report (`--report`, HTML or JSON by extension) or analysis report file when `analyze: 'true'`. |
| `obfy-version` | No | `'latest'` | NuGet version of the `Obfy` .NET tool to install when `cli-path` is not set. Set to `'installed'` to use an existing `obfy` executable already on `PATH`. |
| `cli-path` | No | — | Optional path to an existing `obfy` executable or `obfy.dll` (invoked via `dotnet <dll>`). Skips NuGet installation when set. |
| `working-directory` | No | `'.'` | Working directory for resolving relative paths and executing Obfy. |
| `extra-args` | No | — | Additional CLI flags appended verbatim (tokenized respecting single and double quotes, without shell evaluation). |

## Outputs

| Output | Description |
| --- | --- |
| `exit-code` | Exit code returned by the Obfy CLI (`0` on success, `1` on error, `2` when a solution/project session has no included assemblies). |
| `map-path` | Resolved absolute path to the generated symbol map JSON file if it was created; empty string otherwise. |
| `report-path` | Resolved absolute path to the generated obfuscation or analysis report file if it was created; empty string otherwise. |

## Cross-Platform Notes

- The action executes via `shell: pwsh`, which is pre-installed on GitHub-hosted `ubuntu-latest`, `macos-latest`, and `windows-latest` runners.
- On Linux and macOS, prefer `level: Standard` or an explicit `obfy.json` (with `protection.methodEncryption` and `protection.antiDump` disabled), because `Aggressive` enables Windows-only PE protections.
- All inputs are forwarded into the PowerShell step through `INPUT_*` environment variables and passed to the CLI as a typed argument array—never via `${{ inputs.* }}` interpolation inside the script body—preventing command-injection vulnerabilities from untrusted PR metadata or filenames.

## See Also

- [CLI Reference](CLI.md) — Full command-line options and exit codes
- [Configuration](Configuration.md) — `obfy.json` schema and presets
- [Platforms](Platforms.md) — NativeAOT, Blazor WASM, WPF, and MAUI notes
