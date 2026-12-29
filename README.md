# <img src="docs/images/logo.png" alt="Obfy" width="64" height="64" align="absmiddle"> Obfy

[![NuGet](https://img.shields.io/nuget/v/Obfy.svg)](https://www.nuget.org/packages/Obfy/) [![NuGet Downloads](https://img.shields.io/nuget/dt/Obfy.svg)](https://www.nuget.org/packages/Obfy/) [![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE) [![.NET](https://img.shields.io/badge/.NET-10.0-purple.svg)](https://dotnet.microsoft.com/) [![CI](https://github.com/mortenbrudvik/Obfy/actions/workflows/ci.yml/badge.svg)](https://github.com/mortenbrudvik/Obfy/actions/workflows/ci.yml)

<a href="https://apps.microsoft.com/detail/9NNLPK835QM4">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://get.microsoft.com/images/en-us%20light.svg">
    <img alt="Get it from Microsoft" src="https://get.microsoft.com/images/en-us%20dark.svg" width="200">
  </picture>
</a>

**Professional .NET obfuscation tool for protecting C# assemblies and source code.**

Obfy helps protect your .NET applications from reverse engineering by applying multiple obfuscation techniques including string encryption, constant and resource encryption, control flow obfuscation, method outlining, symbol renaming (with optional XAML/BAML rewriting), anti-debugging, anti-dump, anti-tamper, anti-decompiler, pre-JIT native offloading, IL virtualization, method IL encryption (including on-demand JIT hook), reference proxying, metadata removal, watermarking, and multi-RID packing—plus 6 Roslyn source-mode passes.

These techniques raise the cost of casual reverse engineering. They are **not** confidentiality: decryption keys live in the output assembly. Do not ship real secrets (API keys, tokens, credentials) inside an assembly and rely on obfuscation.

![Obfy desktop application](docs/images/ui-overview.png)

*The Files screen on first launch. The desktop app is a WebView2 + React UI, described under [Desktop Application](#desktop-application).*

## Why Obfy?

- **Easy to Use** - Single command to obfuscate your assemblies
- **Configurable** - From minimal to aggressive protection levels, plus an interactive `config wizard`
- **Modern** - Built for .NET 10; CLI runs cross-platform, the desktop UI is Windows
- **Extensible** - JSON configuration for fine-grained control
- **Fast** - Efficient obfuscation with minimal overhead

## Installation

### Windows installer / MSIX

<a href="https://apps.microsoft.com/detail/9NNLPK835QM4">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://get.microsoft.com/images/en-us%20light.svg">
    <img alt="Get it from Microsoft" src="https://get.microsoft.com/images/en-us%20dark.svg" width="200">
  </picture>
</a>

Free download for Windows. The Store package installs the desktop app and adds the `obfy` command to your PATH.

Direct download (no Store): [ObfySetup-2.1.0.exe](https://github.com/mortenbrudvik/Obfy/releases/latest) from GitHub Releases.

You can also build a sideload/Store MSIX locally:

```powershell
.\build\build-msix.ps1
```

See `package/README.md` for sideload, certificate trust, and Partner Center identity steps. Privacy policy: [PRIVACY.md](PRIVACY.md).

### .NET tool (CLI, CI, Linux/macOS)

Requires the .NET 10 SDK or runtime.

```bash
dotnet tool install --global Obfy
```

Per-repo (commit `.config/dotnet-tools.json` so CI can `dotnet tool restore`):

```bash
dotnet new tool-manifest
dotnet tool install Obfy
```

If both the Windows installer/MSIX and the global tool are installed, both register the `obfy` command. Use one or the other on PATH.

## Quick Start

### Command Line

```bash
# Basic obfuscation with standard protection
obfy MyApp.dll -o output/

# Obfuscate a solution as a closed set
obfy MyApp.sln -o out/

# Aggressive protection (stronger; test thoroughly)
obfy MyApp.dll -l aggressive -o output/

# Using a configuration file
obfy MyApp.dll -c obfy.json -o output/

# Generate a configuration file
obfy config generate -o obfy.json

# Generate an obfuscation report
obfy MyApp.dll -o output/ --report report.html

# Interactive configuration wizard
obfy config wizard -o obfy.json
```

### Desktop Application

Obfy also includes a Windows desktop application: a native WPF window that hosts a React interface in WebView2. It needs the [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) (the installer includes it; it is already present on current Windows 10/11). Building it from source also needs [Node.js](https://nodejs.org/) 24.

```bash
# Run from a Release build (builds the web UI with npm, then starts the app)
dotnet run --project Src/Obfy.UI/Obfy.UI.csproj -c Release

# Open with files already loaded
dotnet run --project Src/Obfy.UI/Obfy.UI.csproj -c Release -- MyApp.dll -o output/

# Development with hot reload (Vite dev server + the app; PowerShell 7)
.\scripts\dev.ps1
```

The window has a sidebar with four screens: **Files** (drop or add inputs, choose the output folder and symbol map), **Protection** (level presets and a detail view for every technique), **Results** (summary, symbol map, decompiled preview, and the run log), and **Guide** (F1: a short quick-start with a button that opens the [full guide online](https://brudvik.com/obfy/guide) in your browser). A run bar along the bottom starts or cancels a run and says why it cannot start when it cannot.

![Obfy with assemblies loaded](docs/images/ui-ready.png)

*The Files screen with one assembly added, an output folder chosen, and the run bar showing what Obfuscate will do.*

**Features:**
- Drag and drop assemblies, source files, a solution or project, or a `.json` configuration onto the window. A solution or project expands into included outputs and skipped rows
- Closed-set protection when two or more *included* assemblies are listed, or when files came from a solution/project session (the Merge toggle still wins)
- An empty Output Directory writes one file next to the input as `{name}.obfuscated{ext}`, two or more C# files compiled together to an `obfy-src` folder next to the first, a solution or project closed set to an `obfy-out` folder next to the `.sln`/`.slnx`/project file (or next to the first assembly for loose assemblies), and a merge next to the first input as `{name}.merged{ext}`. With an Output Directory set, each file keeps its name there, except a merge, which still writes `{name}.merged{ext}` so choosing the input's own folder cannot overwrite an input. (These empty-folder defaults match the CLI; in the CLI with `-o`, a merge uses the first input's name. See the [CLI Reference](docs/CLI.md))
- Level presets (Minimal, Standard, Aggressive, Custom). Choosing Custom again restores the switches from before the preset
- Runtime profiles disable protections that profile cannot use and keep the stored values
- An in-app quick-start Guide (F1) with a button to the full guide online ([brudvik.com/obfy/guide](https://brudvik.com/obfy/guide), opened in your browser), and a description and options for every technique on the Protection screen, each with a **Read more online** link to its section of the online guide
- A path passed with `-o` applies to that session and is not saved as the default. A saved folder that no longer exists is cleared, with a warning
- Indeterminate progress for one file, a merge, and a closed set. The log keeps earlier runs. Obfuscate stays disabled, with the reason shown, until the settings and inputs allow a run
- Results group symbols under their types, hide zero counters, and export the symbol map. Preview decompiles only after you pick a file

![Obfuscation results and symbol map](docs/images/ui-results.png)

*The Results screen after a run, on the Summary tab. Symbols, Preview and Log are the other tabs.*

### Visual Studio Code

`Src/Obfy.VSCode` provides a full VS Code extension: an `"obfy"` `TaskProvider` (auto-discovering `.sln`, `.slnx`, and project files paired with `obfy.json`), Command Palette commands (`Obfy: Obfuscate...`, `Obfy: Analyze (Dry Run)...`, `Obfy: Generate Configuration`), JSON schema validation for `obfy.json`/`*.obfy.json`, and the `$obfy` problem matcher for CLI lines (`path(line,column): error|warning: message`). See [Src/Obfy.VSCode/README.md](Src/Obfy.VSCode/README.md) to build or package it from source.

## Before & After

**Original code:**
```csharp
public class UserService
{
    public User GetUser(int userId)
    {
        var status = "Looking up user";
        return Database.Query(status, userId);
    }
}
```

**After obfuscation (conceptual):**
```csharp
public class _‌‍‏‎
{
    public _‌‍‎ _‌‍‏‪(int _‌‍‏‫)
    {
        var _‌‍‏‬ = _StringDecryptor.Decrypt(encodedIndex);
        return _‌‍‎‏._‌‍‏‭(_‌‍‏‬, _‌‍‏‫);
    }
}
```

String/constant “encryption” is obfuscation. The key is in the assembly and is recoverable.

## Protection Levels

| Level | Description | Use Case |
|-------|-------------|----------|
| `minimal` | Symbol renaming and debug information removal | Quick protection, debugging easier |
| `standard` | String encryption + renaming + metadata | Balanced protection (default) |
| `aggressive` | Most core protections on (control-flow intensity 80; method IL encryption on Windows) | Stronger protection; test thoroughly |
| `custom` | Configure via flags or config file | Fine-tuned control |

Aggressive does **not** enable any opt-in flags or delivery options. The following are off in every preset and opted into in `obfy.json` (or dedicated CLI flags where available): `inlineStrings`, `unmanagedStrings`, `enableMbaExpressions`, `outlineMethods`, `overloadInduction`, `renameEntryPoint`, `renameInternalVirtuals`, `rewriteXaml`, `antiDebugStealth`, `verifyInMemoryIl`, `lazyMethodEncryption`, `jitHookMethodEncryption`, `antiMetadataAnalysis`, `nativeOffload`, `stripAssemblyMetadata`, `stripParameterNames`, `pruneUnusedMetadata`, `stripNullabilityAttributes`, `steganographic` (watermark), and `selfContained` (packing), as well as `watermark`, `packing`, `incremental`, `virtualization`, `dependencyEmbedding`, `proxyExternalCalls`, and `signing`.

## Features

### String Encryption
Encrypts string literals with a per-entry salted ARX stream cipher (`Xor` mode) or AES-256 (`Aes256` mode), using caller-derived salts and round-robin decryptor entry points so they are not stored as plaintext. Set `cacheStrings: false` to avoid keeping a global plaintext cache array in memory. Opt in to `inlineStrings` for distributed per-string inline `char[]` helpers with no central table or `Aes` (compatible with all runtime profiles), or `unmanagedStrings` (`Default` profile only) to pack XOR-encrypted strings into a `HasFieldRVA` static buffer and decode them on the stack via `localloc` and `[NoInlining]` helpers using unmanaged `sbyte*`/`char*` string constructors. Resource strings use a per-build key-derived 6-char `ResourceCipherTag`. Keys remain embedded; this is not secret storage.

### Constant Encryption
Encrypts numeric literals (`int`, `long`, `float`, `double`) using a stateless, zero-allocation 4-round ARX cipher (`Xor`, default) or `.cctor`-cached primitive arrays (`Aes256`) with masked call-site indices. Opt in to `enableMbaExpressions` to rewrite eligible expressions with verifiable **Int32 binary arithmetic MBA and Int32/Int64 constant-splitting MBA** identities.

### Resource Encryption
Encrypts embedded resources using salted 64-bit hashed resource names and per-resource derived keys, binds key unmasking to `AntiTamper` when active, and rewrites `GetManifestResourceStream` call sites so they decrypt at runtime. Packed dependency resources (`Obfy.Embedded.*`) are hard-skipped.

### Control Flow Obfuscation
Transforms method bodies using a shuffled `OpCodes.Switch` state-machine dispatcher with masked slot indices, XOR-delta state transitions, and bogus trap arms; flattens disjoint leaf `try`/`catch`/`finally` interiors (EH-internal flattening) without altering handler boundaries; and inserts runtime-derived opaque predicates. Opt in to `outlineMethods` to extract eligible self-contained basic-block slices into `[NoInlining]` helper methods with XOR-encoded `Int32` call trampolines.

### Symbol Renaming
Renames types, methods, fields, properties, events, namespaces, parameters, and generic parameters while keeping member references, custom attributes, and `typeof` arguments consistent. Opt in to `overloadInduction` (reuse obfuscated names across distinct signatures in a type), `renameEntryPoint` (rename the entry point method and declaring type; the CLR binds by token), `renameInternalVirtuals` (cohesively rename self-contained internal virtual/override/interface families), and `rewriteXaml` (rewrite compiled WPF BAML `*.g.resources`, embedded `.xaml`, `[XmlnsDefinition]`, and matching DP/`EventManager`/INPC/`[CallerMemberName]` IL string literals). Supports Blazor Webcil (`.wasm`) containers natively and emits Unity `link.xml` preservation files (`UnityLinkXmlGenerator`) for `UnityIl2Cpp`.

### Anti-Debug / Anti-Dump / Anti-Tamper
- **Anti-Debug:** Targeted threshold-based injection (sparing property/event accessors and global `.cctor`, with a minimum-2-call-site fallback) plus 500ms throttling for deep probes. Runs managed `Debugger`/TickCount checks everywhere; `PlatformID.Win32NT`-gated `kernel32` and `ntdll!NtQueryInformationProcess` checks on Windows; `/proc/self/status` `TracerPid` on Linux; `libc!sysctl` `P_TRACED` on macOS; and `DOTNET_STARTUP_HOOKS` / profiler env-var checks. Opt in to `antiDebugStealth` to replace immediate `Exit`/`FailFast` calls with delayed `_tainted` `InvalidOperationException` faults and silent `AntiTamper` key-bridge corruption (`CorruptBridge`).
- **Anti-Dump:** Expanded in-memory PE header wipe plus atomic return-0 patching of `dbghelp!MiniDumpWriteDump` and already-loaded `dbgcore!MiniDumpWriteDump` on Windows x86, x64, and ARM64 (`mov w0,#0; ret`). External dumpers are unaffected. Gated off non-`Default` runtime profiles.
- **Anti-Tamper:** Uses a per-build 16-byte CSPRNG marker with deterministic metadata/RVA blob patching and Authenticode-safe hashing (excluding PE checksum, certificate table, and strong-name signature). Binds decryptor/VM/offload keys to the integrity bridge (`OBF-016`), verifies forwarded host digests on native-packed payloads, and supports opt-in `verifyInMemoryIl` to check in-memory IL hashes against runtime patching/hooking. Gated off non-`Default` runtime profiles.

### Anti-Decompiler Protection
Wraps eligible live methods with valid ECMA-335 `Filter`/`endfilter` opaque traps and irreducible dead `Switch` loops, injects junk types and methods to clutter decompiler output, adds the legacy `[SuppressIldasm]` attribute, and optionally injects pinned `ConfusedBy`/`Dotfuscator` decoy attributes.

### Pre-JIT Native Offloading
Opt-in (`protection.nativeOffload`, `RuntimeProfile.Default` x64 only; off in every preset). A pure-C# IL-to-x64 leaf compiler compiles eligible pure static primitive integer/`bool`/`char`/`nint` leaf methods ahead of time to position-independent Win64 and SysV AMD64 machine code. Blobs are stored encrypted in a `HasFieldRVA` buffer (key-bound to `AntiTamper` when active), mapped at runtime into strict `W^X` (`RW → RX`) memory, and invoked through blittable unmanaged `calli` stubs with safe `div`/`rem` managed fault propagation. Experimental deterrent, not confidentiality.

### Virtualization
Replaces eligible instance and static methods with a bytecode interpreter (`--virtualize`; off in every preset). Uses **reflection-free static IL dispatch across all four runtime profiles** (`Default`, `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`, restricting targets to statically dispatchable members on AOT/Unity/Blazor). Includes Tier-2 managed EH (`catch`/`finally`/`fault`), encrypted constant/string/member pools, and fused superoperators, plus Tier-3 polymorphic Approach-B `Switch` handler permutation with 12 seeded decoy traps, `switch`, closed generics, custom structs (copy-on-write value semantics), and `byref` (`ref`/`out`) parameters/locals (`newobj` calls inside virtualized bodies are supported). Still skips constructors (`.ctor`, `VmSkipReasons.Constructor`), `Nullable<T>`, `IntPtr`/`UIntPtr`, `ref struct` / byreflike (`Span<T>`) types, open generics, `byref` returns, and `filter` EH clauses. Deterrent, not confidentiality.

### Method IL Encryption and Reference Proxy
- **Method IL Encryption:** v2 CSPRNG ARX stream cipher over method bodies and an encrypted RVA entry table, with runtime memory scrubbing and optional `AntiTamper` key binding (Windows; `Default` profile). Opt in to `lazyMethodEncryption` to decrypt each type's methods lazily in its `.cctor`, or `jitHookMethodEncryption` (`win-x64` native packing) to leave IL encrypted in memory and decrypt on demand inside `Obfy.NativeHost`'s `ICorJitCompiler::compileMethod` hook (`OJT1` overlay).
- **Reference Proxy:** Hides call targets and `newobj` allocations behind masked `_ftn`/`_fm` function-pointer tables, factory proxies, argument permutation with dummy `int` args, and `.cctor`-safe dispersal into existing internal user types. Out-of-module calls require `proxyExternalCalls`.

### Dependency Embedding
Compresses (Deflate) and salted-XOR-encrypts sibling `{AssemblyRef.Name}.dll` dependencies—walking transitive `AssemblyRef`s—as `Obfy.Embedded.*` resources loaded inside the caller's `AssemblyLoadContext`. Closed-set runs re-embed obfuscated sibling assemblies in topological post-order before saving. Gated off non-`Default` runtime profiles.

### Watermark
Embeds a customer/build identifier either as a pinned `Obfy.Runtime.WatermarkAttribute` (plaintext metadata) or, with opt-in `watermark.steganographic`, as an Encrypt-then-MAC (HMAC-SHA256 + salted-XOR) payload inside an opaque `HasFieldRVA` static field whose holder type is renamed.

### Metadata Removal
Strips debug information, 14 named compiler/debugger attributes (`CompilerGenerated`, `AsyncStateMachine`, `AsyncIteratorStateMachine`, `IteratorStateMachine`, `TupleElementNames`, `DebuggerNonUserCode`, `DebuggerStepThrough`, `DebuggerHidden`, `DebuggerDisplay`, `DebuggerBrowsable`, `DebuggerTypeProxy`, `DebuggerVisualizer`, `SuppressMessage`, `GeneratedCode`), and optionally XML documentation. Opt in separately to `stripNullabilityAttributes` (`NullableAttribute`/`NullableContextAttribute`), `stripAssemblyMetadata`, `stripParameterNames`, `pruneUnusedMetadata`, and `protection.antiMetadataAnalysis` (`Default` profile only: DOS/COFF/linker scrubbing, PE section name randomization preserving `.rsrc`, BSJB padding scrub, and a decoy non-standard CLI metadata stream). Your own attributes are kept.

### Source Code Obfuscation (Roslyn)
Obfuscates C# source files directly using 6 Roslyn passes (`SourceStringEncryptor`, `SourceConstantEncryptor`, `SourceAntiDebug`, `SourceControlFlowObfuscator`, `SourceSymbolRenamer`, `SourceMetadataRemoval`) with `.csproj`-aware `SourceProjectContext` discovery (compilation options, preprocessor symbols, and references without invoking MSBuild) and IVT-safe helper names.

### Obfuscation Reports
Generate detailed HTML or JSON reports with statistics, file size comparison, processing times, and warnings.

```bash
obfy MyApp.dll -o output/ --report report.html
```

### Assembly Merging
Merge multiple assemblies into a single output before obfuscation. Internalize merged types for better protection.

```bash
obfy App.dll Lib1.dll Lib2.dll --merge -o output/
```

### Packing (multi-RID native host & portable launcher)
With `packing.enabled` (config-only; off in every preset), Obfy supports four native CLR-host RIDs (`win-x64` default, `win-arm64`, `linux-x64`, `osx-arm64`) plus `portable`:
- **Native hosts (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`):** Replace the obfuscated PE with an unmanaged host (PE32+, ELF64, or Mach-O 64-bit) carrying a v3 148-byte header + **AES-256-GCM** encrypted payload overlay, an encrypted embedded `BOOTSTRAP`, `.runtimeconfig.json` SHA-256 TOCTOU lock, and host integrity digest forwarding to `AntiTamper`. Supports `packing.hostPath` (overrides `OBFY_NATIVE_HOST_PATH` and embedded hosts), opt-in `packing.selfContained` + `packing.runtimeRoot` (strict app-local `dotnet_root` resolution that fails closed instead of using a machine-wide runtime), and `protection.jitHookMethodEncryption` on `win-x64` (`OJT1` on-demand JIT decryption overlay).
- **Portable (`portable`):** Leaves the obfuscated PE in place and writes a 5-stage compressed (`DeflateStream`), AES-256-GCM-encrypted, self-obfuscated managed `{name}.launcher.exe` (`ManagedLauncherPacker`) beside it.

Closed-set / solution runs pack each entry-point output. Requires an entry point (and a .NET 8+ payload for native hosts). Packing hides the managed PE on disk; the decryption key shares live in the binary — this is obfuscation, not confidentiality.

## Configuration

Create an `obfy.json` configuration file:

```json
{
  "level": "custom",
  "stringEncryption": {
    "enabled": true,
    "algorithm": "Aes256"
  },
  "symbolRenaming": {
    "enabled": true,
    "preservePublicApi": true
  },
  "controlFlow": {
    "enabled": true,
    "intensity": 50
  },
  "metadata": {
    "removeDebugInfo": true
  }
}
```

In the CLI a `-c` file is used as-is (`level` inside it is not re-applied as a preset). Use `obfy config generate -l standard` when you want a fully resolved Standard file. The desktop app shows and runs a loaded file as Custom when its level-controlled settings are not exactly what its `level` preset sets, so a run uses the file's switches. See [Configuration](docs/Configuration.md).

## Examples

Check out the [examples](examples/) folder:

| Example | Description |
|---------|-------------|
| [BasicConsoleApp](examples/BasicConsoleApp/) | Simple console app obfuscation |
| [LibraryWithPublicApi](examples/LibraryWithPublicApi/) | Preserve public API while obfuscating internals |
| [MsBuildIntegration](examples/MsBuildIntegration/) | Automatic obfuscation in build process |
| [unity](examples/unity/) | `runtimeProfile: UnityIl2Cpp` recipe (`obfy.json` only) |
| [blazor](examples/blazor/) | `runtimeProfile: BlazorWasm` recipe (`obfy.json` only) |
| [maui](examples/maui/) | MAUI / XAML `preserveXaml` recipe (`obfy.json` only) |

## Documentation

| Document | Description |
|----------|-------------|
| [CLI Reference](docs/CLI.md) | Complete command-line options |
| [Configuration](docs/Configuration.md) | Full JSON schema and examples |
| [Techniques](docs/Techniques.md) | How each obfuscation technique works |
| [Advanced](docs/Advanced.md) | Exclusions, best practices, troubleshooting |
| [Platforms](docs/Platforms.md) | NativeAOT, Blazor WASM, MAUI |
| [Unity](docs/Unity.md) | Mono / IL2CPP recipe |
| [Testing](docs/Testing.md) | Test projects and how to add tests |
| [Testing roadmap](docs/Testing-Roadmap.md) | Scenario coverage plan (WPF solutions, CI, platforms) |
| [Roadmap](docs/Roadmap.md) | Feature roadmap and backlog |
| [Competitive Analysis](docs/Competitive-Analysis.md) | Comparison with other .NET obfuscators |

## Build Integration

### MSBuild

```xml
<Target Name="Obfuscate" AfterTargets="Build" Condition="'$(Configuration)' == 'Release'">
  <Exec Command="obfy &quot;$(TargetPath)&quot; -c obfy.json -o &quot;$(TargetDir)&quot;" />
</Target>
```

### GitHub Actions

```yaml
- uses: actions/setup-dotnet@v4
  with:
    dotnet-version: '10.x'
- name: Build and Obfuscate
  run: |
    dotnet build -c Release
    dotnet tool install --global Obfy
    mkdir -p dist
    cp -r bin/Release/net10.0/* dist/
    obfy dist/MyApp.dll -l standard -o dist/
```

Obfy writes only the protected assembly (plus a `.runtimeconfig.json` when `packing.enabled` is set, and `link.xml` for `UnityIl2Cpp` when helpers are injected), so keep sidecar `.runtimeconfig.json`, `.deps.json`, and dependency files alongside the output (as shown above, or copy them after `-o dist/`). Use `-l standard` on Linux/macOS (or disable `methodEncryption` and `antiDump` in `obfy.json`), as `-l aggressive` enables Windows-only `kernel32` protections whose encrypted method bodies stay undecrypted off Windows. Multi-RID native packing supports `linux-x64` and `osx-arm64` directly.

## Contributing

We welcome contributions! Please see [CONTRIBUTING.md](CONTRIBUTING.md) for guidelines.

## Security

For security issues, please see [SECURITY.md](SECURITY.md).

## License

MIT License - see [LICENSE](LICENSE) for details.

---

**Made with ❤️ for the .NET community**
