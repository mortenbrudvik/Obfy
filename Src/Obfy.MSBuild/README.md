# Obfy.MSBuild

First-class MSBuild `PackageReference` integration for [Obfy](https://github.com/mortenbrudvik/Obfy). Automatically obfuscates your compiled .NET assembly during `Release` builds using the bundled Obfy CLI — no global tool install or hand-written `<Exec>` target required.

## Installation

Add `Obfy.MSBuild` as a development dependency in your `.csproj`:

```xml
<ItemGroup>
  <PackageReference Include="Obfy.MSBuild" Version="2.1.0" PrivateAssets="all" />
</ItemGroup>
```

Build in `Release` mode:

```bash
dotnet build -c Release
```

`Debug` builds skip obfuscation by default. Design-time builds and outer multi-targeting dispatch builds are also skipped automatically.

## Configuration

If an `obfy.json` file exists in the project directory, `Obfy.MSBuild` uses it automatically. Otherwise it falls back to `ObfyLevel` (`Standard` by default).

All properties can be configured in your `.csproj`, `Directory.Build.props`, or via `-p:Property=Value` on the command line:

| Property | Default | Description |
|----------|---------|-------------|
| `ObfyEnabled` | `true` in `Release`, else `false` | Enables or disables the `ObfyObfuscate` post-build target. Pass `-p:ObfyEnabled=false` to skip obfuscation for a single build. |
| `ObfyConfig` | `$(MSBuildProjectDirectory)\obfy.json` if present | Explicit path to an `obfy.json` configuration file. Takes precedence over `ObfyLevel`. |
| `ObfyLevel` | `Standard` | Protection preset (`Minimal`, `Standard`, `Aggressive`) used when no config file is resolved. |
| `ObfyOutputDir` | Directory of `$(TargetPath)` | Output directory for the obfuscated assembly. Defaults to overwriting `$(TargetPath)` in place. |
| `ObfyMapFile` | *(empty)* | Path to write the symbol renaming map (`--map`). |
| `ObfyReportFile` | *(empty)* | Path to write the HTML or JSON obfuscation report (`--report`). |
| `ObfyIncremental` | `false` | Pass `--incremental` to skip re-obfuscation when inputs and settings are unchanged. |
| `ObfyPreservePublic` | `false` | Pass `--preserve-public` to keep public API symbol names intact. |
| `ObfyDryRun` | `false` | Pass `--dry-run` to analyze without writing output. |
| `ObfyVerbose` | `false` | Pass `--verbose` for detailed obfuscation logs. |
| `ObfyNoLogo` | `true` | Pass `--no-logo` to suppress the CLI banner. |
| `ObfyExtraArgs` | *(empty)* | Additional raw CLI flags appended to the `obfy` invocation. |
| `ObfyCli` | *(empty)* | Custom command prefix overriding the bundled `obfy.dll` tool (falls back to `obfy` on `PATH` if the bundled tool is unavailable). |
| `ObfyBundledToolDll` | Bundled `tools/net10.0/obfy.dll` | Path to the bundled `obfy.dll` assembly executed via `dotnet exec`. |

## Example

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ObfyLevel>Aggressive</ObfyLevel>
    <ObfyMapFile>$(OutputPath)obfy-map.json</ObfyMapFile>
    <ObfyReportFile>$(OutputPath)obfy-report.html</ObfyReportFile>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Obfy.MSBuild" Version="2.1.0" PrivateAssets="all" />
  </ItemGroup>

</Project>
```
