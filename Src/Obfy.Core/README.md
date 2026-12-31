# Obfy.Core

Core MIT-licensed .NET obfuscation engine and extension SDK for [Obfy](https://github.com/mortenbrudvik/Obfy).

## What's Included

- **Obfuscation pipeline & DI module (`ObfuscationModule`, `ObfuscationPipeline`)**: 24 built-in protection passes covering renaming, string/constant/resource encryption, control-flow flattening, anti-tamper, anti-debug/RASP, IL virtualization, native offloading, and deterministic reproducible builds.
- **Opt-in extension contracts (`Obfy.Core.Extensions`)**: `IObfuscationExtension`, `[ObfyExtension]`, `ObfuscationExtensionLoader`, and `ObfuscationExtensionRegistration` for authoring external `IObfuscator` and `IPePostProcessor` packages without modifying the MIT core.

## Installing

```bash
dotnet add package Obfy.Core
```

To build an external extension package against `Obfy.Core`, reference `Obfy.Core` with `<PrivateAssets>all</PrivateAssets>` (or `ExcludeAssets="runtime"`) when targeting an existing Obfy host so the host provides the runtime engine.

## Documentation

- [Open-Core Architecture & Extension API](https://github.com/mortenbrudvik/Obfy/blob/main/docs/Open-Core-Architecture.md)
- [Protection Techniques](https://github.com/mortenbrudvik/Obfy/blob/main/docs/Techniques.md)
- [Configuration Reference](https://github.com/mortenbrudvik/Obfy/blob/main/docs/Configuration.md)
