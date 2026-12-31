# <img src="docs/images/logo.png" alt="Obfy" width="64" height="64" align="absmiddle"> Obfy

[![NuGet](https://img.shields.io/nuget/v/Obfy.svg)](https://www.nuget.org/packages/Obfy/) [![NuGet Downloads](https://img.shields.io/nuget/dt/Obfy.svg)](https://www.nuget.org/packages/Obfy/) [![Commercial Rubric](https://img.shields.io/badge/2026%20commercial%20rubric-%231%20%C2%B7%2030.0%2F30-2ea043)](https://brudvik.com/obfy/comparison) [![ILSpy Benchmark](https://img.shields.io/badge/ILSpy%2011.2%20benchmark-100.0%2F100-7c3aed)](https://brudvik.com/obfy/benchmark) [![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE) [![.NET](https://img.shields.io/badge/.NET-8%20%E2%80%93%2011-purple.svg)](https://dotnet.microsoft.com/) [![CI](https://github.com/mortenbrudvik/Obfy/actions/workflows/ci.yml/badge.svg)](https://github.com/mortenbrudvik/Obfy/actions/workflows/ci.yml)

<a href="https://apps.microsoft.com/detail/9NNLPK835QM4">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://get.microsoft.com/images/en-us%20light.svg">
    <img alt="Get it from Microsoft" src="https://get.microsoft.com/images/en-us%20dark.svg" width="200">
  </picture>
</a>

**Free, open-source .NET obfuscation, virtualization, and offline licensing — ranked #1 against commercial tools.**

| **#1** · `30.0 / 30` | **`100.0 / 100`** | **`$0` · MIT** | **`.NET 8–11`** |
|:---:|:---:|:---:|:---:|
| [2026 Commercial Rubric](https://brudvik.com/obfy/comparison) *(+9.5 pts ahead of #2)* | [Reproducible ILSpy 11.2 Benchmark](https://brudvik.com/obfy/benchmark) *(25/25 live checks)* | No seat fees, no CI licenses, zero telemetry | Windows, Linux, macOS, Blazor, MAUI, NativeAOT & Unity |

Obfy protects compiled .NET assemblies and C# source code from reverse engineering through one unified engine — available as a **Windows Desktop Studio**, **cross-platform CLI**, **`Obfy.MSBuild` package**, **GitHub Action**, and native extensions for **Visual Studio, JetBrains Rider, VS Code, and Unity**.

**Need commercial support, enterprise terms or hosted licensing?** [Tell me what your team needs](https://tally.so/r/FORM_ID?ref=github_readme&utm_source=github&utm_medium=readme&utm_campaign=demand_2027q1) in a two-minute form. I'm considering optional paid support and add-ons. The Obfy core will stay free and MIT-licensed forever, including unlimited seats and CI.

It combines string, constant (with multi-level MBA), and resource encryption, control flow flattening & outlining, framework-aware symbol renaming (WPF BAML / `.xaml` / WinUI `.xbf` v2 rewriting and `[InternalsVisibleTo]` closure), free offline RSA-3072 software licensing (`Obfy.Licensing` + Desktop Licensing Studio), desktop & Android/iOS Mobile RASP callbacks & UTC shelf-life checks, anti-debugging, anti-dump (with Windows process DACL hardening), anti-tamper, polymorphic anti-decompiler traps, pre-JIT x64/ARM64 native offloading, polymorphic Multi-VM `ObfyVM v2` (`1–4` independent VMs) & native-hosted C11 IL virtualization (`vm_core.c`), 4-RID JIT-hook & generic method IL encryption, reference proxying, metadata removal (with remapped private Portable PDBs, `Obfy.Diagnostics` crash telemetry bridges for Sentry/App Insights/Datadog/OpenTelemetry, & stack-trace decoding), deterministic reproducible builds, SARIF 2.1.0 & CycloneDX 1.5 SBOM compliance reports, watermarking, 4-RID native packing (with polymorphic key schedules & single-file runtime bundles), and a 6-pass `.csproj`-aware Roslyn source pipeline.

These techniques raise the cost of casual reverse engineering. They are **not** confidentiality: decryption keys live in the output assembly. Do not ship real secrets (API keys, tokens, credentials) inside an assembly and rely on obfuscation.

![Obfy desktop application](docs/images/ui-overview.png)

*The Files screen on first launch. The desktop app is a WebView2 + React UI, described under [Desktop Application](#desktop-application).*

## How Obfy Compares to Commercial Obfuscators

On the **[2026 30-point commercial rubric](https://brudvik.com/obfy/comparison)** (15 baseline points across core obfuscation, virtualization/anti-debug/anti-tamper, platforms, and IDE integrations + 15 modern 2026 points across Multi-VM/native C11 VM, `NativeOffload v2`, desktop & mobile RASP, offline licensing, crash telemetry bridges, SARIF/SBOM, reproducible benchmarks, and CI automation), **Obfy `v2.3.0` leads the field outright at `30.0 / 30`** — **+9.5 points ahead of the nearest commercial product** — and matches the `15.0 / 15` ceiling on the historical baseline rubric.

| Rank | Tool | License & Price (Single / CI or Site) | 2026 Full Rubric | Baseline Rubric | Standout Gap vs. Obfy |
|---:|---|---|---:|---:|---|
| **#1** | **Obfy `v2.3.0`** | **MIT · `$0` (unlimited seats & CI)** | **`30.0 / 30`** | **`15.0 / 15`** | Multi-VM + Native C11 VM, free RSA-3072 licensing, OTel/Sentry/Datadog bridges, SARIF/SBOM, public 100/100 benchmark |
| #2 | .NET Reactor 7.7 | Commercial · `$249` / `$549` CI | `20.5 / 30` | `15.0 / 15` | No Multi-VM, no crash telemetry bridges, no SARIF/SBOM, no public benchmark, no Roslyn source mode |
| #3 | Babel Ultimate 12.3 | Commercial · `€1,250` | `17.0 / 30` | `13.0 / 15` | Licensing sold separately; no NativeAOT/Unity/Rider; no Mobile RASP, SARIF/SBOM, or crash bridges |
| #4 | Eazfuscator.NET 2026.3 | Commercial · `$399` / `$1,699` Site | `16.0 / 30` | `12.0 / 15` | Deterministic builds locked to `$1,699` Site tier; no licensing SDK, anti-tamper, or RASP |
| #5 | Dotfuscator Pro 7.8 | Subscription · Quote (`~$2k–$4.2k/yr`) | `15.5 / 30` | `9.0 / 15` | No code virtualization, no constant/resource encryption, no .NET 11 statement |
| #6 | SmartAssembly Pro 8.5 | Subscription · `~$777–$1,200/yr` | `12.5 / 30` | `9.0 / 15` | No code virtualization, no anti-debug, no Blazor/Unity/NativeAOT *(offers hosted crash SaaS)* |
| #6 | ArmDot 2026.8 | Commercial · `$499` / `$1,799` Site | `12.5 / 30` | `9.0 / 15` | No constant/resource encryption, no stack-trace decoder, no Blazor/Rider |

**Why Obfy stands out:**

- **Dual-layer virtualization & native engine:** Polymorphic `ObfyVM v2` Multi-VM (`1–4` independent per-build ISAs) + native C11 VM (`vm_core.c`), 4-RID native packer & JIT hooks (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`), and pre-JIT x64/ARM64 `NativeOffload v2`.
- **Built-in Licensing & Telemetry at `$0`:** 100% offline RSA-3072 licensing (`Obfy.Licensing` + Desktop Licensing Studio) and zero-dependency crash de-obfuscation bridges (`Obfy.Diagnostics` for Sentry, Application Insights, Datadog & OpenTelemetry).
- **Proof you can re-run yourself:** Public [ILSpy 11.2 Benchmark Suite](https://brudvik.com/obfy/benchmark) ([`docs/Benchmark-Report.html`](docs/Benchmark-Report.html) — **100.0 / 100** decompiler resistance, **25/25** live runtime checks passing) + **SARIF 2.1.0** & **CycloneDX 1.5 SBOM** audit exports.
- **Full ecosystem coverage:** Windows Desktop Studio, cross-platform CLI, `Obfy.MSBuild`, `Obfy.Attributes`, Visual Studio VSIX, JetBrains Rider, VS Code, Unity UPM, and official GitHub Action — all sharing one `obfy.json`.

> **Scope note:** Commercial cells reflect vendor-documented capabilities (sampled Dec 2026). Obfy currently leaves vendor-hosted crash SaaS portals (SmartAssembly) and paid commercial SLAs out of scope. Explore the **[Interactive 43-Row Commercial Comparison & 5-Year TCO Calculator](https://brudvik.com/obfy/comparison)** ([`docs/Commercial-Comparison.html`](docs/Commercial-Comparison.html)) or read the full markdown breakdown in [`docs/Competitive-Analysis.md`](docs/Competitive-Analysis.md).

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

Direct download (no Store): [ObfySetup-2.3.0.exe](https://github.com/mortenbrudvik/Obfy/releases/latest) from GitHub Releases.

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

# Pre-flight framework auto-detection & reflection risk scan
obfy analyze MyApp.sln

# Deterministic reproducible build (byte-identical output for a commit/seed)
obfy MyApp.sln --reproducible --seed "release-2.1.0" -o output/ --map symbols.json

# Decode a production stack trace using symbol maps and optional private PDBs
obfy decode-trace --map symbols.json --pdb private-pdbs/MyApp.pdb --input crash.txt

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

### IDE, Build & Engine Integrations

- **Visual Studio 2022 (17.14+) / 2026 (`Src/Obfy.VisualStudio`):** Modern out-of-process `VisualStudio.Extensibility` VSIX contributing **Tools → Obfy** commands (**Obfuscate Solution**, **Obfuscate Solution (Reproducible)**, **Analyze Reflection Risks**, **Generate `obfy.json`**) with live **Obfy** Output Window streaming.
- **Visual Studio Code (`Src/Obfy.VSCode`):** `"obfy"` `TaskProvider` (auto-discovering `.sln`, `.slnx`, and project files paired with `obfy.json`), Command Palette commands (`Obfy: Obfuscate...`, `Obfy: Analyze (Dry Run)...`, `Obfy: Generate Configuration`), JSON schema validation, and the `$obfy` problem matcher. See [Src/Obfy.VSCode/README.md](Src/Obfy.VSCode/README.md).
- **MSBuild (`Src/Obfy.MSBuild`) & Declarative Attributes (`Src/Obfy.Attributes`):** First-class `PackageReference` MSBuild targets (`build/` & `buildTransitive/` with bundled CLI) and zero-dependency `netstandard2.0` attributes (`[ObfyKeep]`, `[ObfyVirtualize]`, `[ObfyNativeOffload]`, `[ObfyEncryptMethod]`, `[ObfyRaspCallback]`, etc.) automatically stripped at obfuscation time.
- **Unity (`Src/Obfy.Unity` / `com.obfy.unity`):** Unity Package Manager integration with `IPreprocessBuildWithReport` / `IPostBuildPlayerScriptDLLs` build hooks, **Project Settings → Obfy** UI, zero-dep stripped `Obfy.Attributes`, and idempotent UnityLinker `link.xml` merging. See [Unity Integration](docs/Unity.md).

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

### Symbol Renaming, Framework Intelligence & Reproducible Builds
Renames types, methods, fields, properties, events, namespaces, parameters, and generic parameters while keeping member references, custom attributes, and `typeof` arguments consistent. Automatically preserves framework-bound names via `autoDetectFrameworks` (EF Core, ASP.NET Core MVC/Web API, SignalR, MessagePack/MemoryPack/ProtoBuf/gRPC, MediatR, AutoMapper, Orleans, Dapper, Godot C#, Refit, MassTransit, FluentValidation, LINQ expression trees, Avalonia UI) and external friend internals via `preserveInternalsVisibleTo` (while cohesively renaming in-set friends in closed sets). Opt in to `overloadInduction`, `renameEntryPoint`, `renameInternalVirtuals`, and `rewriteXaml` (WPF BAML `*.g.resources`, embedded `.xaml`, **WinUI/UWP `.xbf` v2** binary resources, `[XmlnsDefinition]`, and DP/`EventManager`/INPC/`[CallerMemberName]` IL literals). Run `obfy analyze` for pre-flight reflection risk analysis, `obfy trace` for deterministic exclusion lockfiles, pass `--reproducible` / `--seed` for byte-for-byte deterministic builds (`ObfyRandom`), and decode production stack traces with `obfy decode-trace`, remapped private Portable PDBs (`--private-pdb`), or zero-dependency **`Obfy.Diagnostics`** telemetry bridges (Sentry, Application Insights, Datadog, OpenTelemetry + AES-256-GCM `OBFYMAP1` symbol vaults). Supports Blazor Webcil v0/v1 `.wasm` containers natively (Playwright E2E verified), ReadyToRun (`RTR\0`) stale-header stripping (`ReadyToRunInspector`), and Unity `link.xml` preservation (`com.obfy.unity`).

### Free Offline RSA-3072 Software Licensing (`Obfy.Licensing`)
Zero-dependency, MIT-licensed offline licensing (`Obfy.Licensing`, `netstandard2.0` + `net10.0`) with RSA-3072-SHA256 signed `OBFYLIC1` `.obfylic` tokens (product, customer/email, UTC expiration, `maxMajorVersion`, feature flags, metadata) and salted cross-platform hardware fingerprinting (`ObfyHardwareId`). Protect features with `[ObfyRequireLicense]` (auto-stripped) to inject a self-contained XOR-masked-public-key verifier with zero runtime dependency on `Obfy.Licensing.dll`, and manage keys/tokens via `obfy license` (`keygen`, `sign`, `verify`, `hwid`) or the visual **Licensing Studio** built into the Desktop app.

### Anti-Debug / Anti-Dump / Anti-Tamper / RASP & Shelf-Life
- **RASP Callbacks & Shelf-Life (`COMP-06`):** Wire custom static handlers via `[ObfyRaspCallback]` or `protection.rasp.*` (`--rasp-debug-callback`, `--rasp-tamper-callback`, `--rasp-expiration-callback`) and add opt-in UTC expiration + 24h clock-rollback checks (`--expires`, Priority 17) across all 4 runtime profiles.
- **Anti-Debug & Mobile RASP:** Targeted threshold-based injection (sparing property/event accessors and global `.cctor`, with a minimum-2-call-site fallback) plus 500ms throttling for deep probes. Runs managed `Debugger`/TickCount checks everywhere; `PlatformID.Win32NT`-gated `kernel32` and `ntdll!NtQueryInformationProcess` (`ProcessDebugPort`, `ProcessDebugObjectHandle`, `ProcessDebugFlags`) on Windows; `/proc/self/status` `TracerPid` on Linux; `libc!sysctl` `P_TRACED` on macOS; and `DOTNET_STARTUP_HOOKS` / profiler env-var checks. Opt in to `antiDebugStealth` for delayed `_tainted` faults and silent `AntiTamper` key-bridge corruption, and **`protection.rasp.enableMobileRasp`** for zero-P/Invoke, inline-encrypted Android/iOS root/jailbreak checks and `/proc/self/maps` Frida/Magisk/Xposed/Substrate scans.
- **Anti-Dump:** Expanded in-memory PE header wipe, atomic return-0 patching of `dbghelp!MiniDumpWriteDump` and already-loaded `dbgcore!MiniDumpWriteDump` (Windows x86/x64/ARM64), and **Windows process DACL hardening (`advapi32!SetSecurityInfo`) & `SetErrorMode`** (blocking non-elevated external `OpenProcess(PROCESS_VM_READ)` dumpers alongside native host `RLIMIT_CORE=0`/`PR_SET_DUMPABLE=0`/`DOTNET_EnableDiagnostics=0`; elevated `SeDebugPrivilege` and kernel dumpers remain outside user-mode). Gated off non-`Default` runtime profiles.
- **Anti-Tamper:** Uses a per-build 16-byte CSPRNG marker with deterministic metadata/RVA blob patching and Authenticode-safe hashing (excluding PE checksum, certificate table, and strong-name signature). Binds decryptor/VM/offload keys to the integrity bridge (`OBF-016`), verifies forwarded host digests on native-packed payloads, and supports opt-in `verifyInMemoryIl` to check in-memory IL hashes against runtime patching/hooking. Gated off non-`Default` runtime profiles.

### Anti-Decompiler Protection
Wraps eligible live methods with valid ECMA-335 `Filter`/`endfilter` opaque traps and irreducible dead `Switch` loops diversified across 5 mathematically proven MBA/modular opaque-predicate families (`protection.antiDecompiler.polymorphicConfusion`), injects junk types and methods to clutter decompiler output, adds the legacy `[SuppressIldasm]` attribute, and optionally injects pinned `ConfusedBy`/`Dotfuscator` decoy attributes.

### Pre-JIT Native Offloading (`NativeOffload v2`)
Opt-in (`protection.nativeOffload`, `RuntimeProfile.Default` only; off in every preset). Pure-C# ahead-of-time compilers (`IlToX64Compiler`, `IlToArm64Compiler`) compile eligible static leaf methods — covering integer/`bool`/`char`/`nint`, scalar `float`/`double`, unmanaged primitive pointers (`byte*`, `int*`, `long*`, `double*`, `void*`), and GC-pinned managed `ref`/`out` primitive parameters — to position-independent **Win64, SysV AMD64, and/or ARM64 (AAPCS64)** machine code (`protection.nativeOffloadAbi`, `nativeOffloadTargetMode`). Blobs are stored encrypted in a `HasFieldRVA` buffer (SHA-256 verified, key-bound to `AntiTamper` when active), mapped at runtime into strict `W^X` (`RW → RX`) memory, and invoked through blittable unmanaged `calli` stubs with safe `div`/`rem` managed fault propagation. Experimental deterrent, not confidentiality.

### Virtualization (`ObfyVM v2` Multi-VM & Native-Hosted C11 VM)
Replaces eligible instance, static, generic, and reference-type constructor methods with a 125-opcode bytecode interpreter (`--virtualize` or `--native-vm`; off in every preset; supports `virtualization.targetMode: AttributedOnly` and **`virtualization.vmInstances: 1–4`** Multi-VM partitioning across independent per-build VM interpreter types). Uses **reflection-free static IL dispatch across all four runtime profiles** (`Default`, `NativeAot`, `UnityIl2Cpp`, `BlazorWasm`) with 20 cloned/diversified handlers, live-state decoy traps, encrypted pools, fused superoperators, and a basic-block rolling bytecode keystream — supporting reference-type `.ctor`, `Nullable<T>`, `IntPtr`/`UIntPtr`, `catch`/`finally`/`fault`/`filter` EH, closed & direct open generics, `switch`, custom structs, and `byref` (`ref`/`out`). Opt in to **`virtualization.nativeVm` (`--native-vm`)** alongside native packing to execute the thread-safe strict-C11 125-opcode interpreter (`vm_core.c`) inside `Obfy.NativeHost` across all 4 RIDs, stripping the managed interpreter loop and bytecode/EH tables from the PE into an AES-256-GCM `ONV1` overlay. Deterrent, not confidentiality.

### Method IL Encryption and Reference Proxy
- **Method IL Encryption:** v2 CSPRNG ARX stream cipher over method bodies (including **generic types and generic methods**) and an encrypted RVA entry table, with runtime memory scrubbing and optional `AntiTamper` key binding (`Default` profile; supports `methodEncryptionTargetMode: AttributedOnly`). Opt in to `lazyMethodEncryption` to decrypt each type's methods lazily in its `.cctor`, or **`jitHookMethodEncryption`** across **all 4 native packing RIDs (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`)** to leave IL encrypted in memory and decrypt on demand inside `Obfy.NativeHost`'s `ICorJitCompiler::compileMethod` hook (`OJT1` overlay).
- **Reference Proxy:** Hides call targets and `newobj` allocations behind CSPRNG-seeded masked `_ftn`/`_fm` function-pointer tables, factory proxies, argument permutation with dummy `int` args, and `.cctor`-safe dispersal into existing internal user types. Out-of-module calls require `proxyExternalCalls`.

### Dependency Embedding
Compresses (Deflate) and salted-XOR-encrypts sibling `{AssemblyRef.Name}.dll` dependencies—walking transitive `AssemblyRef`s—as `Obfy.Embedded.*` resources loaded inside the caller's `AssemblyLoadContext`. Closed-set runs re-embed obfuscated sibling assemblies in topological post-order before saving. Gated off non-`Default` runtime profiles.

### Watermark
Embeds a customer/build identifier either as a pinned `Obfy.Runtime.WatermarkAttribute` (plaintext metadata) or, with opt-in `watermark.steganographic`, as an Encrypt-then-MAC (HMAC-SHA256 + salted-XOR) payload inside an opaque `HasFieldRVA` static field whose holder type is renamed.

### Metadata Removal
Strips debug information, 14 named compiler/debugger attributes (`CompilerGenerated`, `AsyncStateMachine`, `AsyncIteratorStateMachine`, `IteratorStateMachine`, `TupleElementNames`, `DebuggerNonUserCode`, `DebuggerStepThrough`, `DebuggerHidden`, `DebuggerDisplay`, `DebuggerBrowsable`, `DebuggerTypeProxy`, `DebuggerVisualizer`, `SuppressMessage`, `GeneratedCode`), and optionally XML documentation. Opt in separately to `stripNullabilityAttributes` (`NullableAttribute`/`NullableContextAttribute`), `stripAssemblyMetadata`, `stripParameterNames`, `pruneUnusedMetadata`, and `protection.antiMetadataAnalysis` (`Default` profile only: DOS/COFF/linker scrubbing, PE section name randomization preserving `.rsrc`, BSJB padding scrub, and a decoy non-standard CLI metadata stream). Your own attributes are kept.

### Source Code Obfuscation (Roslyn)
Obfuscates C# source files directly using 6 Roslyn passes (`SourceStringEncryptor`, `SourceConstantEncryptor`, `SourceAntiDebug`, `SourceControlFlowObfuscator`, `SourceSymbolRenamer`, `SourceMetadataRemoval`) with `.csproj`-aware `SourceProjectContext` discovery (compilation options, preprocessor symbols, and references without invoking MSBuild) and IVT-safe helper names.

### Obfuscation & Compliance Reports
Generate HTML (`.html`), JSON (`.json`), **SARIF 2.1.0** (`.sarif`, GitHub Code Scanning), or **CycloneDX 1.5 JSON SBOM** (`.cdx.json`) reports with statistics, file size comparison, reflection risks, protection posture, timings, and warnings.

```bash
obfy MyApp.dll -o output/ --report report.html
obfy MyApp.dll -o output/ --report audit.sarif
obfy MyApp.dll -o output/ --report sbom.cdx.json
```

### Assembly Merging
Merge multiple assemblies into a single output before obfuscation. Internalize merged types for better protection.

```bash
obfy App.dll Lib1.dll Lib2.dll --merge -o output/
```

### Packing (multi-RID native host & portable launcher)
With `packing.enabled` (config-only; off in every preset), Obfy supports four native CLR-host RIDs (`win-x64` default, `win-arm64`, `linux-x64`, `osx-arm64`) plus `portable`:
- **Native hosts (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`):** Replace the obfuscated PE with an unmanaged host (PE32+, ELF64, or Mach-O 64-bit) carrying a v3 148-byte header + **AES-256-GCM** encrypted payload overlay, an encrypted embedded `BOOTSTRAP`, `.runtimeconfig.json` SHA-256 TOCTOU lock, and host integrity digest forwarding to `AntiTamper`. Supports `packing.hostPath`, per-build randomized 64-byte key-schedule bytecode (`packing.polymorphicKeySchedule` / `--polymorphic-host`), opt-in `packing.selfContained` + `packing.runtimeRoot` (strict app-local `dotnet_root` resolution) or `packing.singleFileBundle` (embedded SHA-256-authenticated DEFLATE runtime archive `OBB1`/`OBR1` extracted once to a local cache), 4-RID `protection.jitHookMethodEncryption` (`OJT1` overlay), and 4-RID native-hosted C11 VM (`virtualization.nativeVm` / `ONV1` overlay).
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
| [Unity](docs/Unity.md) | `com.obfy.unity` UPM integration & Mono / IL2CPP guide |
| [Testing](docs/Testing.md) | Test projects and how to add tests |
| [Testing roadmap](docs/Testing-Roadmap.md) | Scenario coverage plan (WPF solutions, CI, platforms) |
| [Roadmap](docs/Roadmap.md) | Feature roadmap and backlog |
| [Commercial Comparison (Interactive)](docs/Commercial-Comparison.html) | Interactive HTML scoreboard (30.0/30 #1; 15/15 baseline), 43-row feature matrix & 5-year TCO calculator |
| [Benchmark Report (Interactive)](docs/Benchmark-Report.html) | Reproducible live-executed ILSpy 11.2 decompiler-resistance & performance suite (**100.0/100** on `Maximum`, 25/25 pass) |
| [Competitive Analysis](docs/Competitive-Analysis.md) | Detailed comparison with commercial & open-source .NET obfuscators |
| [GitHub Action](docs/GitHub-Action.md) | Reusable composite GitHub Action (`action.yml`) reference and workflow examples |

## Build Integration

### MSBuild

Use the **`Obfy.MSBuild`** `PackageReference` (`Src/Obfy.MSBuild`, with optional **`Obfy.Attributes`** for declarative `[ObfyKeep]` / `[ObfyVirtualize]` / `[ObfyRaspCallback]` control), or wire the CLI directly in your `.csproj`:

```xml
<Target Name="Obfuscate" AfterTargets="Build" Condition="'$(Configuration)' == 'Release'">
  <Exec Command="obfy &quot;$(TargetPath)&quot; -c obfy.json -o &quot;$(TargetDir)&quot;" />
</Target>
```

### GitHub Actions

Use the built-in cross-platform composite GitHub Action ([`action.yml`](action.yml), see [GitHub Action docs](docs/GitHub-Action.md)):

```yaml
- uses: mortenbrudvik/Obfy@main
  with:
    input: bin/Release/net10.0/MyApp.dll
    output: dist/
    level: standard
    reproducible: true
    map: dist/obfy-map.json
```

Or invoke the CLI directly after installing `dotnet tool install --global Obfy`.

Obfy writes only the protected assembly (plus a `.runtimeconfig.json` when `packing.enabled` is set, and `link.xml` for `UnityIl2Cpp` when helpers are injected), so keep sidecar `.runtimeconfig.json`, `.deps.json`, and dependency files alongside the output (as shown above, or copy them after `-o dist/`). Use `-l standard` on Linux/macOS (or disable `methodEncryption` and `antiDump` in `obfy.json`), as `-l aggressive` enables Windows-only `kernel32` protections whose encrypted method bodies stay undecrypted off Windows. Multi-RID native packing supports `linux-x64` and `osx-arm64` directly.

## Contributing

We welcome contributions! Please see [CONTRIBUTING.md](CONTRIBUTING.md) for guidelines.

## Security

For security issues, please see [SECURITY.md](SECURITY.md).

## License

MIT License - see [LICENSE](LICENSE) for details.

---

**Made with ❤️ for the .NET community**
