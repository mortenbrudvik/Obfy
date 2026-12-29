# Obfy for Visual Studio 2022 / 2026 (`Obfy.VisualStudio`)

Out-of-process `VisualStudio.Extensibility` VSIX extension for Visual Studio 2022 (17.14+) and Visual Studio 2026.

## Commands (`Tools → Obfy`)

- **Obfuscate Solution** — runs `obfy` on the open `.sln`/`.slnx` using any discovered `obfy.json`, streaming live output to the **Obfy** Output Window channel.
- **Obfuscate Solution (Reproducible)** — runs `obfy --reproducible` for deterministic CI-parity outputs.
- **Analyze Reflection Risks** — runs `obfy analyze` to surface pre-flight reflection, serialization, and framework risks before obfuscation.
- **Generate `obfy.json`** — creates a schema-linked starter `obfy.json` alongside the active solution.

## Prerequisites

Install the Obfy CLI global tool (or set `OBFY_CLI_PATH`):

```bash
dotnet tool install --global Obfy
```
