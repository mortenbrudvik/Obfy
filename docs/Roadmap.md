# Obfy Product Roadmap & Backlog

A strategic development plan. Pipeline protection through **2.1.0** — including all **45/45** hardening & technique backlog items (`OBF-001`..`OBF-045`, [Obfuscation-Backlog.md](Obfuscation-Backlog.md)), all **18/18** defensive reverse-engineering hardening waves (`AUD-001`–`AUD-018`, [Security-Audit-Hardening.md](Security-Audit-Hardening.md)), and all **59/59** UI backlog items ([backlog.md](../backlog.md)) — is **shipped in `v2.1.0`**, including multi-RID `Obfy.NativeHost` (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`), `SelfContained` packing, `JitHookMethodEncryption`, opt-in Pre-JIT `NativeOffload` (x64 leaf emitter with `nativeOffloadAbi` targeting), Tier-3+ polymorphic Approach-B VM across all 4 runtime profiles, `RewriteXaml` (BAML + `.xaml`), `AntiDump` ARM64 + `dbgcore.dll`, Webcil v0/v1 `.wasm` + `UnityLinkXmlGenerator`, and the 6-pass `.csproj`-aware Roslyn source pipeline. Remaining work focuses on platform/CI verification (`.NET 11`, Unity player, MAUI iOS/Android), IDE/MSBuild packaging, and targeted stretch extensions.

---

## Vision

**Make Obfy the go-to open-source .NET obfuscator** by closing the feature gap with commercial tools while remaining simple, modern-.NET-first, and safe to turn on.

**Target:** Cover typical obfuscation needs with protection that survives casual decompilation (ILSpy / dnSpy / de4dot-class tools), without claiming confidentiality or virtualization-grade resistance.

**Commercial (open-core) direction:** Obfy stays 100% MIT. A future paid edition adds **net-new** modules only from a private `Obfy.Pro` repo, loaded through the opt-in `Obfy.Core.Extensions` contract and unlocked with offline keys (dogfooding `Obfy.Licensing`). See [Open-Core-Architecture.md](Open-Core-Architecture.md).

---

## Current position

Assembly pipeline (priority order):

| Priority | Technique | Status |
|----------|-----------|--------|
| 8 | Dependency embedding (`Obfy.Embedded.*`, `DeflateStream` + salted XOR, transitive refs, caller `AssemblyLoadContext`) | Done (`v2.1.0`; v1 in 1.3.0) |
| 10 | String encryption (salted ARX / AES-256, caller-derived salts, `cacheStrings`, `inlineStrings`, `unmanagedStrings`) | Done (`v2.1.0`) |
| 11 | Constant encryption (stateless 4-round ARX in `Xor` mode, `.cctor`-cached `Aes256`, opt-in randomized multi-level `Int32`/`Int64` MBA covering `+`, `-`, `*`, `^`, `&`, `|`) | Done (`v2.1.0`) |
| 15 | Resource encryption (hashed resource names, per-resource SHA-256 keys) | Done (`v2.1.0`) |
| 18 | Anti-debug (targeted threshold + 500ms throttle, `kernel32`/`ntdll` `ProcessDebugObjectHandle`/`ProcessDebugFlags`, Linux `TracerPid`, macOS `sysctl`, `DOTNET_STARTUP_HOOKS`, opt-in `antiDebugStealth`) | Done (`v2.1.0`) |
| 19 | Anti-dump (expanded PE wipe + atomic `dbghelp`/`dbgcore` `MiniDumpWriteDump` patch + Windows process DACL hardening & `SetErrorMode`, Windows x86/x64/ARM64) | Done (`v2.1.0` + Wave 16) |
| 20 | Anti-decompiler (live-method `filter`/dead `switch`/irreducible loops, optional junk types, `SuppressIldasm`, decoy attributes) | Done (`v2.1.0`) |
| 21 | Watermark (`WatermarkAttribute` or opt-in `steganographic` HMAC-SHA256 `HasFieldRVA` payload) | Done (`v2.1.0`) |
| 22 | Anti-tamper (SHA-256, Authenticode exclusion, integrity-bound key bridge, opt-in `verifyInMemoryIl`, host digest forwarding) | Done (`v2.1.0`) |
| 23 | Native offload (`protection.nativeOffload` + `nativeOffloadAbi`, opt-in experimental pre-JIT Win64/SysV AMD64/ARM64 `W^X` leaf emitter supporting integer + scalar `float`/`double`, SHA-256 auth, x64/ARM64 MBA, constant splitting, randomized frame/regs; `Default` profile) | Done (`v2.1.0` + Wave 16) |
| 24 | Virtualization (Tier-3+ polymorphic Approach-B VM: 20 cloned/diversified handlers, live-state decoy traps, scrambled static dispatch, encrypted `InitStatic` metadata, `.ctor`, `Nullable<T>`, `nint`/`nuint`, open generics, `filter` EH, rolling bytecode keystream, `switch`, structs, `byref`, static dispatch across all 4 profiles, plus opt-in native-hosted C11 VM interpreter core `vm_core.c` in `Obfy.NativeHost` via `virtualization.nativeVm`) | Done (`v2.1.0` + Wave 17) |
| 25 | Method IL encryption (v2 CSPRNG ARX stream cipher, randomized metadata constants, encrypted RVA table, scrub; opt-in `lazyMethodEncryption` & multi-RID `jitHookMethodEncryption` across `win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`) | Done (`v2.1.0` + Wave 16) |
| 30 | Control flow (`OpCodes.Switch` dispatcher, shuffled blocks, `XorOffset`/`Affine`/`Feistel2` encodings, realistic bogus blocks, EH-internal, data-dependent mod-$2^{32}$ predicates, opt-in `outlineMethods`) | Done (`v2.1.0`) |
| 40 | Reference proxy (per-build CSPRNG layout seeding, 4 buckets + internal dispersal, `_ftn`/`_fm` pointer tables with flattened `.cctor`s, `newobj` factories, arg permutation, dummy-arg index folding, optional external) | Done (`v2.1.0`; v1 in 1.3.0) |
| 50 | Symbol renaming (`GenericParam`, `overloadInduction`, `renameEntryPoint`, `renameInternalVirtuals`, `rewriteXaml` BAML/`.xaml`/WinUI `.xbf` v2, `preserveXaml`) | Done (`v2.1.0` + Wave 16) |
| 90 | Metadata removal (`removeDebugInfo`, `removeAttributes`, `stripDocumentation`, `stripAssemblyMetadata`, `stripParameterNames`, `pruneUnusedMetadata`, `stripNullabilityAttributes`) | Done (`v2.1.0`) |

Source mode runs **6 Roslyn passes** (`SourceStringEncryptor`, `SourceConstantEncryptor`, `SourceControlFlowObfuscator`, `SourceAntiDebug`, `SourceSymbolRenamer`, `SourceMetadataRemoval`) with `.csproj`-aware `SourceProjectContext`. `[Obfuscation]` is honored in assembly mode and across source passes (except `SourceMetadataRemoval`, which strips documentation/comments/regions directly).

**Still true (honest caveats):** `MethodEncryption` now supports generic types, generic methods, and nested types inside generic parents across eager, lazy, and JIT-hook modes (managed mode uses Windows `VirtualProtect`; `jitHookMethodEncryption` supports all 4 native packing RIDs: `win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`). `AntiDump` combines PE-header wiping, in-process `dbghelp`/`dbgcore` `MiniDumpWriteDump` patching, and Windows process DACL hardening (`advapi32!SetSecurityInfo`) + `SetErrorMode` (blocking non-elevated external `OpenProcess(PROCESS_VM_READ)` dumpers, alongside `RLIMIT_CORE=0` / `PR_SET_DUMPABLE=0` / `DOTNET_EnableDiagnostics=0` in `Obfy.NativeHost`); elevated processes with `SeDebugPrivilege` or kernel dumpers remain outside user-mode boundaries. `NativeOffload` is experimental opt-in x64 + ARM64 pure static primitive integer & scalar `float`/`double` leaf code. `RewriteXaml` handles WPF BAML, embedded `.xaml`, and WinUI/UWP `.xbf` v2 binary resources (`XbfDocument` + loose `.xbf` helper). `Packing.SelfContained` supports both an adjacent `dotnet_root` / `runtime/` directory and single-file compressed runtime bundling (`packing.singleFileBundle`). Unity / MAUI iOS & Android remain recipes and CLI workflows rather than Editor plugins or mobile device CI jobs.

---

## Priority definitions

| Priority | Definition | Target |
|----------|------------|--------|
| **P0** | Complete — core pipeline + `OBF-001`..`OBF-045` + `AUD-001`..`AUD-018` | Shipped in `v2.1.0` |
| **P1** | Near-term — platform/CI verification (`.NET 11`, real players) & tooling | Next minor |
| **P2** | Mid-term — VS Code TaskProvider, MSBuild `PackageReference`, stretch rewriting | Later minor |
| **P3** | Later — stretch native/dump resistance (external dumpers, single-file bundle) | Future |

---

## Product backlog

### Protection features

| ID | Feature | Priority | Effort | Value | Status |
|----|---------|----------|--------|-------|--------|
| PF-01 | Resource encryption | P0 | Low | Medium | ✅ Done |
| PF-02 | Constant encryption | P0 | Low | Medium | ✅ Done |
| PF-03 | Anti-tamper detection | P1 | Medium | High | ✅ Done |
| PF-04 | Anti-decompiler | P1 | Medium | Medium | ✅ Done |
| PF-05 | Anti-dump PE-header wipe | P2 | Medium | Medium | ✅ Done (expanded wipe + `dbghelp`/`dbgcore` x86/x64/ARM64 + user-mode process DACL hardening) |
| PF-07 | Method IL encryption | P2 | High | High | ✅ Done (v2 CSPRNG ARX stream cipher, lazy per-type, 4-RID JIT hook, full generic type/method support) |
| PF-10 | Harden runtime helpers | P0 | Medium | High | ✅ Done |
| PF-14 | Control-flow polish | P0 | Low | Medium | ✅ Done |
| PF-12 | Stronger anti-debug | P0 | Medium | High | ✅ Done (`ntdll`, `TracerPid`, `sysctl`, `DOTNET_STARTUP_HOOKS`, `antiDebugStealth`, 500ms throttle) |
| PF-13 | Method encryption 1.1 | P0 | Medium | High | ✅ Done (CSPRNG ARX stream cipher, encrypted RVA table, scrub, lazy + JIT hook) |
| PF-11 | `[Obfuscation]` + include/exclude rules | P1 | Medium | High | ✅ Done |
| PF-17 | Safer default exclusions (JSON/XML/WPF/COM) | P1 | Low | High | ✅ Done (plus opt-in `rewriteXaml` for BAML + `.xaml`) |
| PF-16 | NativeAOT / Unity protection gating | P1 | Low | Medium | ✅ Done (`runtimeProfile` + static VM dispatch across all 4 profiles) |
| PF-15 | Optional external call proxies | P2 | Medium | Medium | ✅ Done (`proxyExternalCalls`, `_ftn`/`_fm` tables, arg permutation, dispersal) |
| PF-06 | Watermarking | P2 | Low | Low | ✅ Done (attribute + opt-in `steganographic` HMAC-SHA256 payload) |
| PF-18 | Anti-de4dot signatures | P2 | Low | Low | ✅ Done (detector bait; does not block de4dot) |
| PF-19 | Dumper-hook & external anti-dump | P3 | High | Medium | ✅ Done (in-process `dbghelp`/`dbgcore` patch + Windows process DACL hardening & `SetErrorMode` + native host `RLIMIT_CORE=0`/`PR_SET_DUMPABLE=0`/`DOTNET_EnableDiagnostics=0`; elevated `SeDebugPrivilege`/kernel dumpers remain outside user-mode) |
| PF-08 | Code virtualization | P3 | Very High | High | ✅ Done (Tier-3 polymorphic Approach-B VM: 12 decoy traps, EH, `switch`, closed generics, structs, `byref`, static dispatch across all 4 profiles) |
| PF-09 | Native code generation | P3 | Very High | Medium | ✅ Done (multi-RID `Obfy.NativeHost` for `win-x64`/`win-arm64`/`linux-x64`/`osx-arm64`, `SelfContained` `dotnet_root`, `JitHookMethodEncryption`, opt-in Pre-JIT x64 leaf `NativeOffload`) |

### Developer experience

| ID | Feature | Priority | Effort | Value | Status |
|----|---------|----------|--------|-------|--------|
| DX-01 | WebView2 + React hybrid desktop application | P1 | Medium | High | ✅ Done |
| DX-02 | Visual Studio extension | P1 | Medium | High | ✅ Done (`Src/Obfy.VisualStudio`: modern out-of-process `VisualStudio.Extensibility` VSIX for Visual Studio 2022 17.14+ / 2026 with **Tools → Obfy** commands for Obfuscate Solution, Reproducible Build, Analyze Reflection Risks, and Generate `obfy.json`, built & verified as `.vsix` in CI) |
| DX-04 | JetBrains Rider plugin | P2 | Low | Medium | ✅ Done (`Src/Obfy.Rider`: Kotlin/Gradle IntelliJ Platform plugin for Rider 2024.3–2026.x+ synced to `version.json`, with Solution Explorer + Tools menu actions for Obfuscate, Reproducible Build, Analyze Reflection Risks, Toggle Post-Build, and Settings dialog; 28 JUnit tests + `Obfy.Rider-*.zip` built in CI) |
| DX-05 | Configuration wizard | P2 | Low | Medium | ✅ Done |
| DX-03 | VS Code extension | P2 | Low | Medium | ✅ Done (`Src/Obfy.VSCode`: `obfy` `TaskProvider`, commands, settings, JSON schema, `$obfy` problem matcher, CI tests; Marketplace listing optional) |
| DX-06 | Real-time preview | P3 | High | Medium | ✅ Done (post-run ILSpy preview in desktop Results tab) |

### Platform support

| ID | Feature | Priority | Effort | Value | Status |
|----|---------|----------|--------|-------|--------|
| PS-01 | Unity support (Mono / IL2CPP) | P2 | Medium | High | ✅ Done (`Src/Obfy.Unity` `com.obfy.unity` UPM package with `IPreprocessBuildWithReport` / `IPostBuildPlayerScriptDLLs` build hook, Project Settings UI, zero-dep stripped `Obfy.Attributes` runtime assembly, idempotent `link.xml` merging, `UnityIl2Cpp` + static VM dispatch, and Roslyn + E2E CI tests; hosted Unity Editor player runner remains optional) |
| PS-02 | Xamarin/MAUI support | P2 | Medium | Medium | ✅ Partial (recipe + `preserveXaml` + `rewriteXaml` for embedded `.xaml` + Windows MAUI test; no MAUI profile; iOS/Android untested) |
| PS-03 | Blazor WebAssembly | P2 | Low | Medium | ✅ Done (`BlazorWasm` profile + Webcil v0/v1 `.wasm` unwrap/rewrap + static VM dispatch + automatic `Aes256`→`Xor` downgrade & compacted `#~` tables + Playwright headless browser E2E on published Webcil `_framework` outputs) |
| PS-04 | NativeAOT compatibility | P2 | High | Medium | ✅ Partial (`NativeAot` + static VM dispatch + `InlineStrings` + MBA + `OutlineMethods` + obfuscate-then-`PublishAot` exe test; WinUI `.xbf` stays on exclusions) |

### Utility features

| ID | Feature | Priority | Effort | Value | Status |
|----|---------|----------|--------|-------|--------|
| UF-01 | Assembly merging | P1 | Medium | Medium | ✅ Done |
| UF-04 | Obfuscation report | P1 | Low | Medium | ✅ Done |
| UF-03 | Assembly signing (re-sign after obfuscation) | P1 | Low | Medium | ✅ Done |
| UF-02 | Dependency embedding | P2 | Medium | Medium | ✅ Done |
| UF-05 | Incremental obfuscation | P3 | High | Medium | ✅ Done (`incremental.enabled`; `{output}.obfycache`) |

### Quality and testing

| ID | Feature | Priority | Effort | Value | Status |
|----|---------|----------|--------|-------|--------|
| QT-01 | Console CLI tests | P1 | Medium | High | ✅ Done |
| QT-02 | ViewModel unit tests | P2 | Medium | Medium | ✅ Done |
| QT-03 | Code coverage CI | P2 | Low | Medium | Partial — workflow + 80% warning exist; [TR-03](Testing-Roadmap.md) confirms they run on GitHub Actions |
| QT-04 | UI automation tests | P3 | High | Low | ✅ Done (`Category=UI` on the Windows CI job; default `dotnet test` still skips it) |
| QT-05 | Aggressive pipeline e2e (compile → run) | P0 | Medium | High | ✅ Done (1.3.0) |
| QT-06 | Decompiler-resistance fixtures | P0 | Medium | High | ✅ Done |
| QT-07 | Scenario / SDK project tests | P1 | Medium | High | ✅ Done (Phases 1–5 — [Testing-Roadmap.md](Testing-Roadmap.md)) |

---

## Open work

### Shipped in `v2.1.0` (2026-12-28)

v2.1.0 shipped **all 45/45 `OBF-001`..`OBF-045` items** and **all 18/18 `AUD-001`–`AUD-018` defensive hardening items**, including Waves 1–12C, integrity-bound keys, stateless ARX constants, multi-level `Int32`/`Int64` MBA, `UnmanagedStrings`, `AntiMetadataAnalysis`, `RewriteXaml` (BAML + `.xaml`), Webcil v0/v1 `.wasm` + `UnityLinkXmlGenerator`, Tier-3+ polymorphic Approach-B VM across all 4 profiles, 6-pass `.csproj`-aware source mode, `LazyMethodEncryption`, `JitHookMethodEncryption` (`win-x64`), multi-RID `Obfy.NativeHost` (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`), `SelfContained` (`dotnet_root`), and opt-in Pre-JIT `NativeOffload` (`nativeOffloadAbi` single-ABI targeting). All **59/59** UI backlog items ([backlog.md](../backlog.md)) are also complete on `main`.

### DX-03: VS Code extension (Marketplace optional)

`Src/Obfy.VSCode` implements the `"obfy"` `TaskProvider` (auto-discovering `.sln`/`.slnx`/project files paired with `obfy.json`), Command Palette actions (`Obfy: Obfuscate...`, `Obfy: Analyze (Dry Run)...`, `Obfy: Generate Configuration`), workspace settings, JSON schema validation, the `$obfy` problem matcher, and automated tests in CI. Optional follow-up: publishing a `.vsix` to the Visual Studio Marketplace.

### Testing: remaining coverage gaps

Engine, Wave 1–15 suites, and SDK fixtures (WPF including `WpfRewriteTests`, console, WinForms, examples, `Obfy.MSBuild` `PackageReference`, merge, Unity stub) run on default CI. `ProtectedConsoleStartupTests` and `FrameworkReferencesTests` cover `net461`–`net11.0` (each runs wherever its runtime/reference pack is installed). FlaUI/Playwright (`QT-04`, `Category=UI`) runs on the Windows CI job. Coverage CI is wired (`QT-03`). Platform tests run from `platform.yml` (NativeAOT on pull requests; the full set including Blazor WASM headless browser E2E weekly). Remaining: Unity Development Player and MAUI iOS/Android. Plan: [Testing-Roadmap.md](Testing-Roadmap.md).

### PS-01 / PS-02 / PS-03 / PS-04: real platform & player tests

`TR-30`–`TR-33` plus Waves 3–10 landed Webcil v0/v1 `.wasm`, `UnityLinkXmlGenerator`, automatic Unity/Blazor exclusions, `RewriteXaml` (BAML + `.xaml`), reflection-free static VM dispatch across all 4 profiles, and real headless browser E2E verification for published Blazor Webcil `.wasm` (`PS-03`). Do not claim first-class Unity or iOS/Android MAUI support until real Unity Development Player and MAUI iOS/Android jobs exist.

### Stretch / future ideas (unscheduled)

- **Kernel-level anti-dump / anti-cheat driver** (outside Obfy's user-mode scope; `PF-19` covers user-mode DACL, `SetErrorMode`, `RLIMIT_CORE=0`, `PR_SET_DUMPABLE=0`, and diagnostic pipe disablement).

---

## Roadmap

### Phase 1–3 (v1.1–v1.3) ✅

Foundation, protection plus, and developer experience. See changelog 1.1.0 / 1.2.0 / 1.3.0.

Shipped: resource/constant encryption, reports, WPF UI, anti-tamper, anti-decompiler, merge, a Visual Studio extension (since removed, see DX-02), config wizard, CLI/UI tests, coverage CI, FlaUI tests.

### Shipped in `v2.1.0` (Waves 1–12C + Hardening Waves 1–3) ✅

All **45/45** items in [Obfuscation-Backlog.md](Obfuscation-Backlog.md) and **18/18** items in [Security-Audit-Hardening.md](Security-Audit-Hardening.md) are shipped in `v2.1.0`:

- **Waves 1–2:** Critical pipeline/pass bug fixes (`OBF-001`..`OBF-015`), Integrity Encryption coupling 6 engines to `<AntiTamper>.UnmaskKey()` (5 in Waves 1–2 plus `NativeOffload` in Wave 12C), salted ARX ciphers, stateless zero-alloc constants (`Xor`), `OpCodes.Switch` + shuffled/EH-internal/branchless CFG, `ReferenceProxy` `_ftn`/`_fm` tables + permutation + dispersal, cross-platform `AntiDebug` (`ntdll`, `TracerPid`, `sysctl`, `DOTNET_STARTUP_HOOKS`, `antiDebugStealth`, 500ms throttle), `AntiDump` ARM64 + `dbgcore.dll`, `AntiTamper` Authenticode + `verifyInMemoryIl`, live-method `AntiDecompiler`, compressed encrypted `DependencyEmbedding` with ALC isolation, compressed 5-stage self-obfuscated `ManagedLauncherPacker`, and `GenericParam`/`EntryPoint`/`InternalVirtual` renaming + split metadata flags.
- **Waves 3, 5 & 6:** `InlineStrings`, Int32 binary arithmetic MBA & Int32/Int64 constant-splitting MBA, `OutlineMethods`, `OverloadInduction`, steganographic HMAC-SHA256 watermarking, Webcil v0/v1 `.wasm` unwrap/rewrap + `UnityLinkXmlGenerator`, `LazyMethodEncryption`, and encrypted `BOOTSTRAP` + host digest forwarding.
- **Waves 7–8:** `.csproj`-aware 6-pass Roslyn source mode (`SourceProjectContext`), `UnmanagedStrings`, `AntiMetadataAnalysis`, and **Tier-3 polymorphic Approach-B VM** (reflection-free static dispatch across all 4 profiles, 12 decoy traps, EH, `switch`, closed generics, custom structs, `byref`).
- **Waves 10–12C:** Full **`RewriteXaml`** (BAML binary + embedded `.xaml` + `[XmlnsDefinition]` + DP/INPC/`[CallerMemberName]` rewriting), **`JitHookMethodEncryption`** (`ICorJitCompiler::compileMethod` on `win-x64`), multi-RID **`Obfy.NativeHost`** (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`), **`SelfContained`** (`dotnet_root` / `runtime/`), and opt-in Pre-JIT **`NativeOffload`** (pure-C# IL-to-x64 `W^X` leaf emitter for Win64 + SysV AMD64).

### Phase 4: Protection hardening ✅ (on main)

PF-10, PF-14, PF-12, PF-13, QT-06 are implemented. See Techniques.md for current behavior and limits.

### Phase 5: Safe by default ✅ (on main)

PF-11, PF-17, PF-16, UF-03 are implemented.

### Next: Platform CI, DX & Stretch Extensions

| Feature | Notes |
|---------|-------|
| `.NET 11` startup matrix | ✅ Wired (`net11.0` + `netstandard2.0@net11.0` in `ProtectedConsoleStartupTests` and `FrameworkReferencesTests`; runs automatically when `.NET 11` SDK/runtime is installed) |
| `Obfy.MSBuild` `PackageReference` | ✅ Done (`Src/Obfy.MSBuild` NuGet package with `build/` & `buildTransitive/` props/targets, bundled CLI, unit & E2E scenario tests, CI pack, and `publish.yml` NuGet publishing) |
| PS-03 Blazor WASM | ✅ Done (Playwright headless browser E2E on published Webcil `_framework` `.wasm` outputs + automatic `Aes256`→`Xor` & compacted `#~` tables) |
| DX-03 VS Code | ✅ Done (`Src/Obfy.VSCode` `TaskProvider`, commands, settings, CI tests; Marketplace listing optional) |
| NativeOffload FP & ARM64 | ✅ Done (SSE2 scalar `float`/`double` in `IlToX64Compiler`, pure-C# `Arm64Assembler`/`IlToArm64Compiler`, `NativeOffloadAbi.Arm64` + 3-ABI `All` dispatch) |
| Single-file self-contained bundle | ✅ Done (`packing.singleFileBundle`: SHA-256-authenticated `OBB1`/`OBR1` DEFLATE runtime archive + pure-C inflate & local cache in `Obfy.NativeHost`) |
| POSIX / ARM64 JIT hooks | ✅ Done (`protection.jitHookMethodEncryption` extended to `win-arm64`, `linux-x64`, and `osx-arm64` in `host.c`/`host_posix.c`) |
| WinUI `.xbf` v2 binary rewriting | ✅ Done (`XbfDocument` parser/rewriter integrated with `preserveXaml` & `rewriteXaml` for embedded & loose `.xbf` v2.0/v2.1) |
| PS-01 Unity | Real Mono + IL2CPP Development Player tests (beyond stub + `link.xml`; requires Unity Editor runtime) |
| PS-02 MAUI | iOS/Android test projects (requires macOS Xcode / Android SDK toolchains) |
| External dumper resistance (`PF-19`) | ✅ Done (user-mode Windows process DACL via `advapi32!SetSecurityInfo` + `SetErrorMode` + POSIX `RLIMIT_CORE=0` / `PR_SET_DUMPABLE=0` / `DOTNET_EnableDiagnostics=0`; elevated `SeDebugPrivilege` & kernel dumpers stay outside user-mode) |

---

### Next: Top-3 Commercial Competitiveness (`COMP-01` – `COMP-08`)

Gap analysis against the top commercial .NET obfuscators (**.NET Reactor**, **Babel Ultimate**, **Eazfuscator.NET**, **Dotfuscator Enterprise**, **SmartAssembly**, **ArmDot**). Top 5 (`COMP-01`–`COMP-05`) are prioritized `P1` as the highest-ROI path into the top 3; `COMP-06`–`COMP-08` are `P2` enterprise/ecosystem follow-ups.

| ID | Feature | Priority | Effort | Value | Status |
|----|---------|----------|--------|-------|--------|
| COMP-01 | Stack-trace de-obfuscator (`obfy decode-trace` CLI + Desktop UI + SDK, `overloadInduction`/async/generic disambiguation) & remapped private Portable PDBs | P1 | Medium | Very High | ✅ Done |
| COMP-02 | `Obfy.Attributes` NuGet package (stripped at obfuscation time: `[ObfyVirtualize]`, `[ObfyNativeOffload]`, `[ObfyEncryptMethod]`, `[ObfyKeep]`, etc.) & metadata-aware selector rules (attribute, base type, interface, visibility) | P1 | Medium | Very High | ✅ Done |
| COMP-03 | Framework auto-exclusion intelligence (EF Core, ASP.NET Core/SignalR, gRPC/Protobuf, MessagePack, MediatR, LINQ expression trees, Avalonia AXAML) & pre-flight Reflection Risk Analyzer | P1 | Medium-High | Very High | ✅ Done |
| COMP-04 | Native-hosted VM interpreter core (`vm_core.c` in `Obfy.NativeHost` across all 4 RIDs) & polymorphic per-build native host (randomized key-schedule bytecode + anti-hook prologue checks) | P1 | Very High | Very High | ✅ Done |
| COMP-05 | VM coverage expansion (`.ctor`, `Nullable<T>`, `nint`/`nuint`, open generics, `filter` EH, rolling per-instruction keystream) & generic method IL encryption | P1 | High | Very High | ✅ Done |
| COMP-06 | Application-aware RASP check callbacks (custom user handlers on debug/tamper detection) & opt-in shelf-life/expiration checks | P2 | Medium | Medium | ✅ Done |
| COMP-07 | Deterministic reproducible-build mode (`--seed` / `reproducible: true`) & solution-wide `.sln`/`.slnx` `[InternalsVisibleTo]` closure + merged symbol maps | P2 | Medium | Medium | ✅ Done |
| COMP-08 | Enterprise distribution & trust: EV/OV Authenticode code signing (`build/Sign-Authenticode.ps1` + `release.yml` hooks ✅), multi-artifact GitHub Release + `SHA256SUMS.txt` (`release.yml` ✅), official GitHub Action (`action.yml` ✅), plus external account publishing (NuGet, VS/Rider/VS Code marketplaces, signing cert secrets) & hosted Unity/MAUI iOS+Android CI | P2 | Medium | High | Partial (all repo automation done; external signing secrets & marketplace publishing remain account-gated) |

---

### Next: Undisputed #1 Platform Moat (`BEST-01` – `BEST-09`)

Strategic differentiators designed to put Obfy decisively ahead of every commercial .NET obfuscator across reverse-engineering depth, verifiable proof, zero-friction framework safety, and enterprise operations.

| ID | Feature | Priority | Effort | Value | Status |
|----|---------|----------|--------|-------|--------|
| BEST-00 | Free, MIT, 100% offline asymmetric RSA-3072 licensing SDK (`Obfy.Licensing`), `obfy license` CLI, `[ObfyRequireLicense]` attribute, and `LicenseEnforcementObfuscator` engine pass (zero runtime dependency) | P1 | High | Very High | ✅ Done |
| BEST-01 | Polymorphic `ObfyVM v2` (multi-VM instance partitioning `vmInstances: 1..4` with independent per-instance ISAs, switch permutations, XOR keys, and pools) & polymorphic multi-family anti-deobfuscator hardening (5 MBA/modular opaque-predicate families + randomized trap topologies) | P1 | High | Very High | ✅ Done |
| BEST-02 | Public reproducible Decompiler-Resistance & Performance Benchmark Suite (`Tests/Obfy.Benchmarks` using real ILSpy 11.2 + Roslyn recompile verification + runtime latency/size telemetry + generated `docs/Benchmark-Report.html` / `.md` / `.json`) | P1 | Medium-High | Very High | ✅ Done |
| BEST-03 | Deep Framework Auto-Analyzer (Dapper, Godot C#, Refit, MassTransit, FluentValidation) & `obfy trace` zero-breakage exclusion lockfile generator (`ExclusionLockfileGenerator` + `--merge-config`) | P1 | High | Very High | ✅ Done |
| BEST-04 | Zero-Touch Crash Telemetry Bridges (`Obfy.Diagnostics` zero-dep NuGet package for Sentry, Azure Application Insights, Datadog, and OpenTelemetry + AES-256-GCM `OBFYMAP1` encrypted symbol-map vaults) | P1 | Medium-High | Very High | ✅ Done |
| BEST-05 | Compliance & Security Audit Reports (`SarifReportGenerator` SARIF 2.1.0 for GitHub Code Scanning & `CycloneDxSbomGenerator` CycloneDX 1.5 JSON SBOM) | P2 | Medium | High | ✅ Done |
| BEST-06 | Expanded Native Compilation (`NativeOffload v2`: unmanaged pointers `byte*`/`int*`/`long*`/`double*`, pinned managed `ref`/`out` primitive parameters, `ldind.*`/`stind.*`, and `ldloca`/`ldarga` across Win64, SysV AMD64, and ARM64) | P2 | Very High | High | ✅ Done |
| BEST-07 | Visual Licensing Studio (`Licensing` screen + offline RSA-3072 endpoints) & Side-by-Side Original vs. Obfuscated Preview Inspector (`Results → Preview` Before/After split view + line-expansion stats) inside Obfy Desktop UI | P2 | High | High | ✅ Done |
| BEST-08 | Mobile RASP (`protection.rasp.enableMobileRasp`: zero-P/Invoke Android/iOS root/jailbreak + `/proc/self/maps` Frida/Magisk/Xposed/Substrate hooking detection) & ReadyToRun (`ReadyToRunInspector` PE R2R detection & stale header stripping) | P2 | High | High | ✅ Done |

---

## Why this order

| Tempting item | Why it waits |
|---------------|--------------|
| POSIX / ARM64 JIT hooks | Platform-specific internal CoreCLR ABI maintenance; `win-x64` JIT hook is already shipped. |
| FP / ARM64 `NativeOffload` | High ABI/codegen cost; experimental x64 integer leaf emitter already exists. |
| WinUI `.xbf` v2 rewriting | Undocumented binary format risk; `preserveXaml` and exclusions work safely today. |
| Unity Editor plugin | Real Development Player CI verification comes first. |

---

## Dependencies and risks

| Feature | Depends on | Risk |
|---------|------------|------|
| NativeAOT remaining techniques | PF-16 gating (done) | Over-claiming AOT safety. Keep PE tricks gated. |
| Unity test projects | PF-16 (done) | Reflection-heavy plugins need extra exclusions. |
| Remaining stretch extensions | Tier-3 VM (`OBF-038`) & `NativeOffload` x64 leaf (`OBF-041`) done | Scope explosion and ABI maintenance (WinUI `.xbf` v2, POSIX/ARM64 JIT hooks, FP/ARM64 `NativeOffload`). |

---

## Success metrics by phase

| Phase | KPI | Target |
|-------|-----|--------|
| v1.3 | IDE + wizard | Config wizard usable (the Visual Studio extension in this goal was dropped later, see DX-02) |
| next tag | Decompiler resistance + safe defaults | Decryptors/anti-debug not one-NOP; JSON sample works; AOT/IL2CPP do not get `VirtualProtect` |
| later | Platform coverage | Unity Development Player + VS Code TaskProvider |
| v2.0+ | Mid-tier extras | Stronger dump resistance, AOT-safe remaining techniques |
| v3.0 | Stretch extensions | WinUI `.xbf` v2 rewriting, POSIX/ARM64 JIT hooks, FP/ARM64 `NativeOffload`, and/or single-file self-contained bundle, if demand holds |

---

## Documentation to update per release

When shipping a phase, update:

1. `CHANGELOG.md` — user-facing changes
2. `docs/Techniques.md` — how the technique actually works and its limits
3. `docs/Configuration.md` — new settings
4. `docs/CLI.md` — new flags
5. `docs/Competitive-Analysis.md` — feature matrix
6. `README.md` / `CLAUDE.md` — technique table if the pipeline changes
7. `docs/Testing.md` / `CONTRIBUTING.md` — test counts
8. `docs/Testing-Roadmap.md` — flip `TR-*` status when a testing item lands

---

## Contribution opportunities

| Feature | Good for contributors | Notes |
|---------|----------------------|-------|
| VS Code TaskProvider (DX-03) | Yes | Stub already in `Src/Obfy.VSCode` |
| Unity / MAUI / Blazor test projects | Yes | Recipes exist; need runnable apps |
| Documentation | Yes | Always |
| POSIX / ARM64 JIT hooks & FP/ARM64 `NativeOffload` | No | Platform-specific CoreCLR ABI / codegen |
| WinUI `.xbf` v2 rewriting | No | Undocumented binary format risk |

---

## Review schedule

- **Per investigation / release:** adjust remaining P1/P2 if breakage data disagrees with this order
- **Quarterly:** demand check before starting stretch work (WinUI `.xbf` v2, POSIX/ARM64 JIT hooks, FP/ARM64 `NativeOffload`, or single-file self-contained bundling)
- **Do not** restart competitive-analysis-driven checkbox work (Unity Editor plugin, extra native emitters) ahead of real platform test projects

---

*Last updated: December 2026 (`v2.1.0` shipped; `COMP-01`–`COMP-08` added)*
*Based on: Competitive Analysis + `OBF-001`..`OBF-045` (45/45) + `AUD-001`..`AUD-018` (18/18) + UI backlog (59/59) + Top-3 Competitive Gap Analysis (`COMP-01`..`COMP-08`)*
