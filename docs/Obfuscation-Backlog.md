# Obfuscation Hardening & Technique Backlog

Comprehensive findings from a full security, correctness, and architecture review of Obfy's obfuscation engine, runtime helpers, VM interpreter, native/managed packers, and Roslyn source-mode pipeline. Related docs: [Roadmap.md](Roadmap.md), [Techniques.md](Techniques.md), and [backlog.md](../backlog.md).

- **Reviewed:** `2026-12-09`
- **Baseline commit:** `6c2c258` (`main`)
- **Scope:**
  - All 15 assembly (dnlib) passes (`DependencyEmbedding`, `StringEncryption`, `ConstantEncryption`, `ResourceEncryption`, `AntiDebug`, `AntiDump`, `AntiDecompiler`, `Watermark`, `AntiTamper`, `Virtualization`, `MethodEncryption`, `ControlFlow`, `ReferenceProxy`, `SymbolRenaming`, `MetadataRemoval`)
  - IL VM (`Obfy.VmRuntime` + `Src/Obfy.Core/Virtualization`)
  - Method IL PE Encryption (`MethodEncryptionPePostProcessor` + `MethodBodyPeEncryptor`)
  - Native & Managed Packing (`Obfy.NativeHost`, `Obfy.PackedBootstrap`, `NativePacker`, `ManagedLauncherPacker`)
  - Roslyn source passes (expanded from 3 to 6 in `OBF-045`: `SourceStringEncryptor`, `SourceConstantEncryptor`, `SourceControlFlowObfuscator`, `SourceAntiDebug`, `SourceSymbolRenamer`, `SourceMetadataRemoval`) + `SourceProcessor` / `SourceProjectContext`
  - Pipeline orchestration, runtime helper injection, and closed-set coordination (`ObfuscationPipeline`, `RuntimeInjection`, `AssemblyProcessor`, `ClosedSetProcessor`, `ProtectedInputGuard`)
  - Investigation of strategic new obfuscation techniques (including `NativeAot`, `UnityIl2Cpp`, `BlazorWasm`, and `SourceCode` parity)

---

## How to Read This

- **ID Scheme:** `OBF-001` .. `OBF-045` (45 items organized into three execution waves).
- **Priority:**
  - **P0 (Critical):** Correctness defect, runtime crash/corruption, or trivial 1-step security bypass in an active protection layer.
  - **P1 (High):** Major compatibility/correctness issue or high-ROI hardening/technique gap.
  - **P2 (Medium):** Targeted bug, edge case, or medium-term platform/protection investment.
  - **P3 (Low):** Polish, edge-case hardening, or low-urgency enhancement.
- **Category:** `Bug` (broken/incorrect behavior or silent bypass), `Hardening` (raising reverse-engineering cost of an existing pass), `New Technique` (net-new protection capability or platform support).
- **Wave:**
  - **Wave 1 (`OBF-001`..`OBF-015`):** Critical bugs & cross-pass holes (fix correctness and pipeline ordering first).
  - **Wave 2 (`OBF-016`..`OBF-031`):** High-ROI hardening of existing passes (entangle checks with keys, replace weak ciphers, harden VM & packers).
  - **Wave 3 (`OBF-032`..`OBF-045`):** Strategic new obfuscation methods (MBA, delegate VM for AOT/Unity/Blazor, stackalloc strings, JIT hooks, source parity).
- **Status:** `Open`, `In Progress`, `Done`.
- **Links:** All file paths are relative to the repository root (`docs/` → `../Src/...`).

---

## Master Index

| ID | Wave | Priority | Category | Area | Status | Title |
|----|------|----------|----------|------|--------|-------|
| [OBF-001](#obf-001--modulecctor-reverse-order-execution--maxstack-bump-hazard) | Wave 1 | P0 | Bug | Pipeline / `RuntimeInjection` | Done | `<Module>.cctor` reverse-order execution & `MaxStack` bump hazard |
| [OBF-002](#obf-002--per-method-dllnotfoundexception-storm-pinvoke-overhead--missing-cctor-body-guard) | Wave 1 | P0 | Bug | `AntiDebug` | Done | Per-method `DllNotFoundException` storm, P/Invoke overhead & missing `.cctor` body guard |
| [OBF-003](#obf-003--invalid-ldvirtftn-for-unresolved-non-virtual-callvirt--nested-proxy-leak-into-excluded-types) | Wave 1 | P0 | Bug | `ReferenceProxy` | Done | Invalid `ldvirtftn` for unresolved non-virtual `callvirt` & nested proxy leak into excluded types |
| [OBF-004](#obf-004--assemblyprocessorloadasync-omits-modulelocation--postsearchpaths) | Wave 1 | P1 | Bug | `AssemblyProcessor` | Done | `AssemblyProcessor.LoadAsync` omits `module.Location` & `PostSearchPaths` |
| [OBF-005](#obf-005--tail-call--ret-splitting-codejmp-mishandling-intensity0-off-by-one--memberrefuser-churn) | Wave 1 | P0 | Bug | `ControlFlow` | Done | `tail. call` + `ret` splitting, `Code.Jmp` mishandling, intensity=0 off-by-one & `MemberRefUser` churn |
| [OBF-006](#obf-006--findhashoffset-non-unique-magic-match-self-obfuscation-corruption--authenticode-breakage) | Wave 1 | P0 | Bug | `AntiTamper` | Done | `FindHashOffset` non-unique magic match (self-obfuscation corruption) & Authenticode breakage |
| [OBF-007](#obf-007--missing-constant-cache-double-encrypted-string-indices-unsafe-cast---00-skip) | Wave 1 | P0 | Bug | `ConstantEncryption` | Done | Missing constant cache, double-encrypted string indices, unsafe cast & `-0.0` skip |
| [OBF-008](#obf-008--gresources-corruption-u0001-sentinel-collision-c-cache-race-missing-prefix-guard--no-dedup) | Wave 1 | P0 | Bug | `StringEncryption` / `DecryptorIl` | Done | `*.g.resources` corruption, `\u0001` sentinel collision, `_c` cache race, missing prefix guard & no dedup |
| [OBF-009](#obf-009--foreign-assembly-stream-corruption-typed-namespace-bug--loader-detection-false-positives) | Wave 1 | P0 | Bug | `ResourceEncryption` | Done | Foreign-assembly stream corruption, typed namespace bug & loader detection false positives |
| [OBF-010](#obf-010--self-contained-framework-embedding-stream-leak-closed-set-unobfuscated-embed--transitive-refs) | Wave 1 | P0 | Bug | `DependencyEmbedding` | Done | Self-contained framework embedding, stream leak, closed-set unobfuscated embed & transitive refs |
| [OBF-011](#obf-011--inclusions-skipping-helpers-name-collisions-xaml-over-exclusion--closed-setmetadata-gaps) | Wave 1 | P0 | Bug | `SymbolRenaming` / `ClosedSet` | Done | Inclusions skipping helpers, name collisions, XAML over-exclusion & closed-set/metadata gaps |
| [OBF-012](#obf-012--missing-attribute-targets-nullable-preset-breakage--watermark-short-name-hijack) | Wave 1 | P1 | Bug | `MetadataRemoval` / `Watermark` | Done | Missing attribute targets, nullable preset breakage & watermark short-name hijack |
| [OBF-013](#obf-013--unicode-cf-compile-errors-ilocalsymbol-visibility-bug-dead-renamenamespaces--missing-syntax-forms) | Wave 1 | P0 | Bug | `SourceSymbolRenamer` | Done | Unicode `Cf` compile errors, `ILocalSymbol` visibility bug, dead `RenameNamespaces` & missing syntax forms |
| [OBF-014](#obf-014--expression-tree-breakage-uncached-aes-local-var-rejection-cs0162--quadratic-intensity) | Wave 1 | P1 | Bug | `SourceControlFlow` / `SourceStringEncryptor` | Done | Expression tree breakage, uncached AES, local-var rejection, `CS0162` & quadratic intensity |
| [OBF-015](#obf-015--antidecompiler-ctor-check-antidump-proactive-loadcache-bug--protectedinputguard-bypass) | Wave 1 | P2 | Bug | `AntiDecompiler` / `AntiDump` / `ProtectedInputGuard` | Done | `AntiDecompiler` `.ctor` check, `AntiDump` proactive load/cache bug & `ProtectedInputGuard` bypass |
| [OBF-016](#obf-016--integrity-bound-encryption-keys-integrity-encryption) | Wave 2 | P0 | Hardening | Cross-Pass | Done | Integrity-bound encryption keys ("Integrity Encryption") |
| [OBF-017](#obf-017--per-entry-salted-stream-cipher-dynamic-key-reconstruction--anti-re-self-protection) | Wave 2 | P0 | Hardening | `EncryptionHelper` / `DecryptorIl` | Done | Per-entry salted stream cipher, dynamic key reconstruction & Anti-RE self-protection |
| [OBF-018](#obf-018--multi-decryptor-key-partitioning-caller-derived-salts--vm-string-pool-encryption) | Wave 2 | P0 | Hardening | `StringEncryption` | Done | Multi-decryptor key partitioning, caller-derived salts & VM string pool encryption |
| [OBF-019](#obf-019--stateless-zero-allocation-primitive-cipher--masked-call-site-indices) | Wave 2 | P1 | Hardening | `ConstantEncryption` | Done | Stateless zero-allocation primitive cipher & masked call-site indices |
| [OBF-020](#obf-020--hashed-resource-names-per-resource-keys--encrypted-dependency-payloads) | Wave 2 | P1 | Hardening | `ResourceEncryption` / `DependencyEmbedding` | Done | Hashed resource names, per-resource keys & encrypted dependency payloads |
| [OBF-021](#obf-021--opcodesswitch-dispatcher-shuffled-blocks-mbaaffine-state-transitions--trap-armed-predicates) | Wave 2 | P0 | Hardening | `ControlFlow` | Done | `OpCodes.Switch` dispatcher, shuffled blocks, MBA/affine state transitions & trap-armed predicates |
| [OBF-022](#obf-022--encrypted-function-pointer-tables-ctor-newobj-factories--argument-permutation) | Wave 2 | P1 | Hardening | `ReferenceProxy` | Done | Encrypted function-pointer tables, `.ctor` (`newobj`) factories & argument permutation |
| [OBF-023](#obf-023--cross-platform-anti-debug-ntdll-checks-profilerhook-detection--stealth-rasp-responses) | Wave 2 | P1 | Hardening | `AntiDebug` | Done | Cross-platform anti-debug, `ntdll` checks, profiler/hook detection & stealth RASP responses |
| [OBF-024](#obf-024--expanded-pe-header-wipe-dbgcoredll-coverage--arm64-stub) | Wave 2 | P1 | Hardening | `AntiDump` | Done | Expanded PE header wipe, `dbgcore.dll` coverage & ARM64 stub |
| [OBF-025](#obf-025--in-memory-il-integrity-hashing-multi-point-verification--authenticode-compatibility) | Wave 2 | P1 | Hardening | `AntiTamper` | Done | In-memory IL integrity hashing, multi-point verification & Authenticode compatibility |
| [OBF-026](#obf-026--live-method-decompiler-breaking-il-constructs) | Wave 2 | P2 | Hardening | `AntiDecompiler` | Done | Live-method decompiler-breaking IL constructs |
| [OBF-027](#obf-027--csprng-stream-cipher-encrypted-rva-table-memory-scrubbing--lazy-per-type-decryption) | Wave 2 | P0 | Hardening | `MethodEncryption` | Done | CSPRNG stream cipher, encrypted RVA table, memory scrubbing & lazy per-type decryption |
| [OBF-028](#obf-028--rolling-keystream-encrypted-vm-pools-superoperators--obfuscated-member-resolvers) | Wave 2 | P0 | Hardening | `Virtualization` | Done | Rolling keystream, encrypted VM pools, superoperators & obfuscated member resolvers |
| [OBF-029](#obf-029--native-packer-bootstrap-encryption-white-box-key-derivation--host-integrity-forwarding) | Wave 2 | P0 | Hardening | `NativePacker` / `host.c` / `PackedBootstrap` | Done | Bootstrap encryption, white-box key derivation, native anti-debug & host integrity forwarding |
| [OBF-030](#obf-030--managed-launcher-payload-encryption-self-obfuscation--secure-memory-zeroing) | Wave 2 | P0 | Hardening | `ManagedLauncherPacker` | Done | Managed launcher payload encryption, launcher self-obfuscation & secure memory zeroing |
| [OBF-031](#obf-031--genericparam--entrypoint-renaming-internal-virtual-renaming--metadata-granularity) | Wave 2 | P1 | Hardening | `SymbolRenaming` / `MetadataRemoval` | Done | `GenericParam`/entry-point/internal-virtual renaming & split metadata settings |
| [OBF-032](#obf-032--mixed-boolean-arithmetic-mba--arithmetic-expression-obfuscation) | Wave 3 | P1 | New Technique | IL / AOT | Done | Mixed Boolean-Arithmetic (MBA) & arithmetic expression obfuscation |
| [OBF-033](#obf-033--reflection-free-delegate-dispatch-vm) | Wave 3 | P1 | New Technique | AOT / Unity / Blazor | Done | Reflection-free delegate-dispatch VM (unlocks NativeAOT, IL2CPP, Blazor WASM) |
| [OBF-034](#obf-034--distributed-stack-allocated-inline-strings-stackalloc-char) | Wave 3 | P1 | New Technique | IL / AOT | Done | Distributed stack-allocated inline strings (`stackalloc char[]`) |
| [OBF-035](#obf-035--noinlining-method-outlining--encoded-call-trampolines) | Wave 3 | P1 | New Technique | IL / AOT | Done | `[NoInlining]` method outlining & encoded call trampolines |
| [OBF-036](#obf-036--overload-induction-renaming) | Wave 3 | P1 | New Technique | IL | Done | Overload induction renaming |
| [OBF-037](#obf-037--native-webcil-wasm-container-support--automatic-unityblazor-exclusions--linkxml) | Wave 3 | P1 | New Technique | AOT / Blazor / Unity | Done | Native Webcil (`.wasm`) container support + Unity/Blazor exclusions & `link.xml` generation |
| [OBF-038](#obf-038--polymorphic-approach-b-vm--expanded-isa-eh-switch-generics-byrefstructs) | Wave 3 | P1 | New Technique | VM | Done | Polymorphic Approach-B VM + expanded ISA (EH, `switch`, generics, `byref`/structs) |
| [OBF-039](#obf-039--full-xaml--baml-resource-rewriting-wpf--winui--maui) | Wave 3 | P2 | New Technique | Metadata | Done | Full XAML / BAML resource rewriting (WPF / WinUI / MAUI) |
| [OBF-040](#obf-040--on-demand-jit-hook-icorjitcompilercompilemethod-in-obfynativehost) | Wave 3 | P2 | New Technique | Native / JIT | Done | On-demand JIT hook (`ICorJitCompiler::compileMethod`) in `Obfy.NativeHost` |
| [OBF-041](#obf-041--pre-jit-native-offloading--multi-rid-linux-x64-osx-arm64-win-arm64--self-contained-nativehost) | Wave 3 | P2 | New Technique | Native | Done | Pre-JIT native offloading + multi-RID (`linux-x64`, `osx-arm64`, `win-arm64`) & self-contained host |
| [OBF-042](#obf-042--unmanagedstring-sbyte-rva--opt-in-pecli-metadata-stream-hardening) | Wave 3 | P2 | New Technique | Metadata | Done | `UnmanagedString` (`sbyte*` RVA) & opt-in PE/CLI metadata stream hardening |
| [OBF-043](#obf-043--steganographic--tamper-resistant-watermarking) | Wave 3 | P2 | New Technique | Metadata | Done | Steganographic / tamper-resistant watermarking |
| [OBF-044](#obf-044--paramdef-name-stripping--reachability-based-dead-code-metadata-pruning) | Wave 3 | P2 | New Technique | IL / Metadata | Done | `ParamDef` name stripping & reachability-based dead-code metadata pruning |
| [OBF-045](#obf-045--source-parity--hardening-suite) | Wave 3 | P1 | New Technique | Source | Done | Source parity & hardening suite (constants, metadata, anti-debug, CFG, `.csproj`/MSBuild) |

---

## Cross-Cutting Architectural Findings

Before addressing individual pass defects, seven systemic pipeline and runtime-coupling weaknesses reduce Obfy's effective protection strength across multiple passes at once:

1. **Passive `void` Anti-RE checks with zero key/state coupling.**
   `AntiDebug` (`Obfy.Runtime.<AntiDebug>.Check()`), `AntiDump` (`<AntiDump>.Wipe()`), and `AntiTamper` (`<AntiTamper>.Verify()`) are all `static void()` methods with no return value and no cryptographic dependency from downstream decryptors. Replacing the first IL opcode of any of those three methods with a 1-byte `ret` (`0x2A`)—or removing their `call` in `<Module>.cctor`—completely disables the protection without affecting decryption or execution.

2. **`<Module>.cctor` reverse execution order via `Insert(0, ...)`.**
   Passes execute in ascending priority order (`DependencyEmbedding` = 8, `AntiDebug` = 18, `AntiDump` = 19, `AntiTamper` = 22, `MethodEncryption` = 25), and each calls `Instructions.Insert(0, ...)` on `<Module>.cctor`. The *last* pass to prepend runs *first* at runtime. Consequently, `MethodEncryption.DecryptBodies` (P25) executes **before** `AntiTamper.Verify` (P22), `AntiDump.Wipe` (P19), `AntiDebug.Check` (P18), and `DependencyEmbedding` (P8). A debugger or tampered binary already has plaintext method IL decrypted in memory before integrity or debugger checks even start.

3. **`StringEncryption` (P10) and `ConstantEncryption` (P11) run before Anti-RE passes (P18–P22).**
   Because `StringEncryption` and `ConstantEncryption` finish before `AntiDebug`, `AntiDump`, `AntiDecompiler`, and `AntiTamper` inject their helpers, all sensitive literals inside Anti-RE helpers (`"dbghelp.dll"`, `"MiniDumpWriteDump"`, `"Obfy anti-tamper: assembly integrity check failed"`, plus magic constants like `0x5A5A`, `0x40`, `0x1000`, `0x20B`, `0xC00`) are emitted in **plaintext**, making Anti-RE helpers trivial to locate via string/constant search in ILSpy/dnSpy.

4. **`RuntimeHelperOptions.Default` disables IL encryption, and `try/catch` + `.cctor` skips leave helpers exposed.**
   `RuntimeHelperOptions.Default` sets `EncryptIl = false` ([RuntimeInjection.cs](../Src/Obfy.Core/Pipeline/RuntimeInjection.cs#L12-L22)), so `MethodEncryption` never encrypts `<AntiDebug>`, `<AntiDump>`, `<AntiTamper>`, or `<StringDecryptor>`/`<ConstantDecryptor>` methods. Furthermore, `<AntiDebug>.Check`, `<AntiDump>.Wipe`, and `<AntiTamper>.Verify` wrap logic in `try/catch` EH blocks, causing `ControlFlowFlattener` to bail out (`HasExceptionHandlers` check) and fall back only to opaque predicates; meanwhile, all `.cctor`s (including `<Module>.cctor`, `<StringDecryptor>.cctor`, `<ConstantDecryptor>.cctor`, `<ResourceDecryptor>.cctor`, and `Vm..cctor`) are skipped by `ControlFlow`, `ReferenceProxy`, and `MethodEncryption`.

5. **`Inclusions.HasAny` skips renaming all injected `Obfy.Runtime.*` helpers.**
   In [SymbolRenamingObfuscator.cs](../Src/Obfy.Core/Obfuscators/Assembly/SymbolRenamingObfuscator.cs#L1635-L1667), `ShouldSkipType` checks `RuntimeInjection.ShouldRename(context, type)` (which returns `true` for normal helpers), then falls through to `!ObfuscationAttributeRules.TypeMayContainInclusions(type, inclusions)` (line 1666). When a user configures `inclusions`, `Obfy.Runtime.<StringDecryptor>`, `<AntiDebug>`, `<AntiTamper>`, etc. do not match user inclusion patterns and retain their readable `Obfy.Runtime.<...>` names.

6. **Packing neutralizes `AntiTamper`, skips `AntiDump`'s PE wipe, and eagerly decrypts `MethodEncryption`.**
   Both [PackedBootstrap.cs](../Src/Obfy.PackedBootstrap/PackedBootstrap.cs#L45-L70) and [ManagedLauncherPacker.cs](../Src/Obfy.Core/Utilities/ManagedLauncherPacker.cs#L53-L72) decrypt all `MethodEncryption` bodies in the raw byte array *before* calling `alc.LoadFromStream(...)`, leaving plaintext IL in the managed `MemoryStream`/CLR heap. At runtime, `LoadFromStream` yields `Assembly.Location == ""` (plus `GetEntryAssembly() == null` in `PackedBootstrap`), causing `<AntiTamper>.Verify` to skip verification ([AntiTamperObfuscator.cs](../Src/Obfy.Core/Obfuscators/Assembly/AntiTamperObfuscator.cs#L896-L905)), and `Marshal.GetHINSTANCE` returns `-1`, causing `<AntiDump>.Wipe` to skip PE header wiping ([AntiDumpObfuscator.cs](../Src/Obfy.Core/Obfuscators/Assembly/AntiDumpObfuscator.cs#L413-L417)).

7. **`RuntimeProfileGating` disables 6 passes on `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`.**
   In [RuntimeProfileGating.cs](../Src/Obfy.Core/Utilities/RuntimeProfileGating.cs#L58-L102), non-`Default` profiles automatically disable `MethodEncryption`, `AntiDump`, `AntiTamper`, `DependencyEmbedding`, `Packing`, and `Virtualization` (due to `VirtualProtect`, `Assembly.Location`, `AssemblyResolve`, and `MethodBase.Invoke` dependencies). Those platforms lack VM protection, integrity checks, and AOT-native string/expression hardening unless reflection-free alternatives are introduced (see Wave 3).

---

## Wave 1 — Critical Bugs & Cross-Pass Holes

### OBF-001 — `<Module>.cctor` reverse-order execution & `MaxStack` bump hazard

- **Wave:** Wave 1 · **Priority:** P0 · **Category:** Bug · **Area:** Pipeline / `RuntimeInjection` · **Status:** Done
- **Where:**
  - [RuntimeInjection.cs:75-88](../Src/Obfy.Core/Pipeline/RuntimeInjection.cs#L75-L88) (`PrependModuleInitializerCall`)
  - [DependencyEmbeddingObfuscator.cs:266-273](../Src/Obfy.Core/Obfuscators/Assembly/DependencyEmbeddingObfuscator.cs#L266-L273) (`InjectResolver`)
  - [MethodEncryptionObfuscator.cs:104](../Src/Obfy.Core/Obfuscators/Assembly/MethodEncryptionObfuscator.cs#L104)
  - [AntiDebugObfuscator.cs:73, 338](../Src/Obfy.Core/Obfuscators/Assembly/AntiDebugObfuscator.cs#L73)
  - [AntiDumpObfuscator.cs](../Src/Obfy.Core/Obfuscators/Assembly/AntiDumpObfuscator.cs)
  - [AntiTamperObfuscator.cs:63, 1133](../Src/Obfy.Core/Obfuscators/Assembly/AntiTamperObfuscator.cs#L63)

**Root Cause.**
1. `PrependModuleInitializerCall` inserts `call <helper>` at index `0` of `<Module>.cctor`. Because passes run in priority order (`DependencyEmbedding` = 8, `AntiDebug` = 18, `AntiDump` = 19, `AntiTamper` = 22, `MethodEncryption` = 25), each subsequent pass prepends *ahead* of earlier ones. Furthermore, `DependencyEmbedding` manually inserts 5 instructions at index `0` directly rather than using a shared helper.
2. Neither `PrependModuleInitializerCall` nor `DependencyEmbedding.InjectResolver` updates `initializer.Body.MaxStack` / `KeepOldMaxStack` (and `AntiTamperObfuscator.InjectVerificationCall` / `AntiDebugObfuscator.InjectDebuggerCheck` likewise mutate existing `.cctor`s without ensuring stack headroom). An existing user `<Module>.cctor` (e.g., C# `[ModuleInitializer]`) with `KeepOldMaxStack = true` and `MaxStack == 1` or `2` will fail JIT verification (`InvalidProgramException`) once `DependencyEmbedding` pushes 3 items (`AppDomain`, `null`, `ldftn`) to construct `ResolveEventHandler`.

**Impact.**
- At runtime, `MethodEncryption.DecryptBodies` runs **before** `AntiTamper.Verify`, `AntiDump.Wipe`, `AntiDebug.Check`, and `DependencyEmbedding.Resolve`. If `DecryptBodies` or a dependent type touches anything before `AssemblyResolve` is registered, or if a debugger/tamper check should block decryption, the execution order is inverted.
- Assemblies with an existing compact `<Module>.cctor` (`MaxStack < 3`) crash with `InvalidProgramException` when `DependencyEmbedding` is enabled.

**Fix.**
- Replace `PrependModuleInitializerCall` with an explicit ordered-stage insertion strategy (or a `PipelineContext` list of `(InitStage, MethodDef)` finalized in a single post-injection pass before `MethodEncryption`/`ControlFlow` or appended in deterministic stage order: `DependencyEmbedding` → `AntiTamper` → `AntiDebug` → `AntiDump` → `MethodEncryption` → original `<Module>.cctor` body).
- Route `DependencyEmbedding.InjectResolver` through the same `<Module>.cctor` coordinator instead of raw `Instructions.Insert(0, ...)`.
- Whenever instructions are inserted into a `CilBody` (especially an existing `.cctor`), ensure `MaxStack = Math.Max(body.MaxStack, minRequired)` or set `body.KeepOldMaxStack = false` (or `MaxStack = (ushort)Math.Max((int)body.MaxStack, 8)` when `KeepOldMaxStack` is true).

**Test Plan.**
- Unit & e2e test verifying exact IL call order inside `<Module>.cctor` when `DependencyEmbedding`, `AntiDebug`, `AntiDump`, `AntiTamper`, and `MethodEncryption` are all enabled.
- Regression test with an input assembly containing an existing `[ModuleInitializer]` whose `MaxStack == 1` (`KeepOldMaxStack = true`) + `DependencyEmbedding` enabled, verifying execution under CoreCLR without `InvalidProgramException`.

---

### OBF-002 — Per-method `DllNotFoundException` storm, P/Invoke overhead & missing `.cctor` body guard

- **Wave:** Wave 1 · **Priority:** P0 · **Category:** Bug · **Area:** `AntiDebug` · **Status:** Done
- **Progress (Wave 1):** Added `_nativeProbe` caching in `Check()` so missing-`kernel32` P/Invoke throws at most once per process, and switched module initializer injection to `RuntimeInjection.AppendHelperModuleInitializerCall` (`requireBody: true` guard on native/abstract `.cctor`).
- **Progress (Wave 2 Phase 1):** Added explicit `PlatformID.Win32NT` OS gating before `_nativeProbe` / P/Invokes and `500ms` `_lastDeepCheck`/`_deepChecked` throttling in `Check()` (eliminating per-call P/Invoke, env-var, and file I/O overhead in hot loops while keeping `Debugger.IsAttached` on every call). Remaining: targeted/threshold-based method injection instead of unconditional entry-of-every-method calls.
- **Progress (Wave 9):** Replaced unconditional entry-of-every-method injection with targeted threshold-based `Check()` injection (`QualifiesForDebuggerCheck`, sparing property/event accessors including `IsFire` and global module `.cctor`) plus a minimum-2-method coverage fallback.
- **Where:**
  - [AntiDebugObfuscator.cs:77-92](../Src/Obfy.Core/Obfuscators/Assembly/AntiDebugObfuscator.cs#L77-L92) (unconditional injection into every method)
  - [AntiDebugObfuscator.cs:215-261](../Src/Obfy.Core/Obfuscators/Assembly/AntiDebugObfuscator.cs#L215-L261) (`CreateCheckDebuggerMethod` kernel32 P/Invoke + catch `DllNotFoundException`)
  - [AntiDebugObfuscator.cs:315-341](../Src/Obfy.Core/Obfuscators/Assembly/AntiDebugObfuscator.cs#L315-L341) (`InjectDebuggerCheck`)
  - [AntiDebugObfuscator.cs:343-378](../Src/Obfy.Core/Obfuscators/Assembly/AntiDebugObfuscator.cs#L343-L378) (`FindModuleInitializer` lacks `cctor.Body is null` guard)

**Root Cause.**
1. `AntiDebugObfuscator` injects `call Obfy.Runtime.<AntiDebug>::Check()` at instruction 0 of **every** non-empty method in the assembly (including tight loops, properties, constructors, getters). Every call executes `Debugger.IsAttached`, `Debugger.IsLogging()`, two `Environment.TickCount` calls, and **two P/Invokes** (`IsDebuggerPresent`, `GetCurrentProcess` + `CheckRemoteDebuggerPresent`).
2. On Linux/macOS under `Default` runtime profile, every single invocation of `Check()` throws and catches `DllNotFoundException` for `kernel32` — causing orders-of-magnitude slowdowns (`DllNotFoundException` stack walk + EH dispatch on every property getter/method call!).
3. `AntiDebugObfuscator.FindModuleInitializer` (lines 343–352) does not use `ObfuscatorHelpers.FindOrCreateModuleInitializer(module, requireBody: true)` and has no guard if an existing `.cctor` has `Body == null` (e.g., native/IJW module initializer); `InjectDebuggerCheck` returns `false` silently while `AntiDebug` still proceeds or crashes later if another pass touches it.

**Impact.**
- Catastrophic CPU/throughput regression on Linux/macOS (hundreds of thousands of thrown `DllNotFoundException`s per second) and severe overhead on Windows hot paths.
- Uncaught `DllNotFoundException` noise in debugger/telemetry/AppDomain `FirstChanceException` subscribers on non-Windows OSes.

**Fix.**
- Guard native P/Invoke checks with an OS check (`OperatingSystem.IsWindows()` or `Environment.OSVersion.Platform == PlatformID.Win32NT`) and cache availability (or run native P/Invokes once in a static flag / periodic check rather than throwing on every call).
- Replace ubiquitous entry-of-every-method injection with targeted injection (module initializer, entry point, public/large methods, or configurable sampling/complexity threshold + lightweight inline/cached check).
- Replace local `FindModuleInitializer`/`CreateModuleInitializer` with `ObfuscatorHelpers.FindOrCreateModuleInitializer(module, requireBody: true)`.

**Test Plan.**
- Benchmark / `AppDomain.CurrentDomain.FirstChanceException` assertion test running an `AntiDebug`-protected assembly on Linux/non-Windows (or simulated missing DLL check) confirming **0** `DllNotFoundException` events per method call after startup.
- Verify `cctor.Body == null` raises a clear `InvalidOperationException` surfaced via `ObfuscationResult.Failed` consistently with `RuntimeInjection`.

---

### OBF-003 — Invalid `ldvirtftn` for unresolved non-virtual `callvirt` & nested proxy leak into excluded types

- **Wave:** Wave 1 · **Priority:** P0 · **Category:** Bug · **Area:** `ReferenceProxy` · **Status:** Done
- **Where:**
  - [ReferenceProxyObfuscator.cs:499-511](../Src/Obfy.Core/Obfuscators/Assembly/ReferenceProxyObfuscator.cs#L499-L511) (`CreateProxy` `useVirtualDispatch` / `ResolveMethodDef()`)
  - [ReferenceProxyObfuscator.cs:63, 71, 266-292](../Src/Obfy.Core/Obfuscators/Assembly/ReferenceProxyObfuscator.cs#L266-L292) (`GetNestedProxyType`)

**Root Cause.**
1. Roslyn emits `callvirt` for non-virtual instance method calls (e.g. `obj.GetType()`, `stream.ReadAsync(...)`, or external non-virtual methods) so the CLR performs a null check on `this`. In `CreateProxy` (lines 499–511), when `useVirtualDispatch` is `true`, Obfy calls `target.ResolveMethodDef()`. When `ProxyExternalCalls` is enabled and `target` is in an external assembly that failed to resolve (`resolved == null`, which happens routinely due to [OBF-004](#obf-004--assemblyprocessorloadasync-omits-modulelocation--postsearchpaths) or missing ref assemblies), `!resolved.IsVirtual` is skipped and Obfy emits `ldvirtftn` against a **non-virtual** method. ECMA-335 III.4.18 restricts `ldvirtftn` strictly to virtual methods; CoreCLR JIT throws `InvalidProgramException` (or unverifiable IL) at runtime.
2. When a non-excluded method calls a `private`/`internal`/nested method on a type that **was excluded** via `Exclusions.Types` / `[Obfuscation(Exclude = true)]` / `Exclusions.Attributes`, `ObfuscateAsync` only checks `AllowType`/`AllowMethod` on the **caller** (lines 63, 71), not the **callee**. If `ClassifyProxy` returns `ProxyHome.Nested`, `GetNestedProxyType` injects a new nested `<RefProxy>` type directly inside the excluded type (`declaring.NestedTypes.Add(created)`), mutating an excluded type (which can also break serialization/reflection enumerating `GetNestedTypes()` on excluded types).

**Impact.**
- Runtime `InvalidProgramException` / JIT crashes when `ProxyExternalCalls = true` proxies `callvirt` sites targeting unresolved external non-virtual instance methods.
- Excluded types are silently mutated with nested `<RefProxy>` types, breaking strict exclusion contracts and reflection-based nested-type consumers.

**Fix.**
- In `CanProxy` / `CreateProxy`: when `virtualCall && sig.HasThis` is true and `target.ResolveMethodDef()` returns `null`, **do not** emit `ldvirtftn`; either skip proxying unresolved `callvirt` targets or require `resolved != null` before choosing `ldvirtftn` vs `null-check + ldftn`.
- In `CanProxy` / `ClassifyProxy`: check `ObfuscationAttributeRules.AllowType(declaringType, ...)` / `AllowMethod(resolved, ...)` (or disallow `ProxyHome.Nested` on excluded declaring types) so `<RefProxy>` is never injected into an excluded type.

**Test Plan.**
- Regression test with `ProxyExternalCalls = true` calling an external non-virtual method via `callvirt` where the external assembly is unresolvable: verify no `ldvirtftn` is emitted and execution succeeds.
- Regression test where an active method calls an `internal` method on an excluded type: verify no nested `<RefProxy>` type is added to the excluded type.

---

### OBF-004 — `AssemblyProcessor.LoadAsync` omits `module.Location` & `PostSearchPaths`

- **Wave:** Wave 1 · **Priority:** P1 · **Category:** Bug · **Area:** `AssemblyProcessor` · **Status:** Done
- **Where:**
  - [AssemblyProcessor.cs:39-44](../Src/Obfy.Core/Services/AssemblyProcessor.cs#L39-L44) (`LoadAsync`)
  - Compare [ClosedSetProcessor.cs:349](../Src/Obfy.Core/Services/Solution/ClosedSetProcessor.cs#L349)

**Root Cause.**
`AssemblyProcessor.LoadAsync` loads bytes via `File.ReadAllBytesAsync(path)` and calls `ModuleDefMD.Load(bytes, moduleContext)`, leaving `module.Location` empty/null and `((AssemblyResolver)moduleContext.AssemblyResolver).PostSearchPaths` without the input assembly's directory (and any `DependencySearchDirectories`).

**Impact.**
- Single-assembly obfuscation cannot resolve sibling `.dll` types or methods (`ResolveTypeDef()` / `ResolveMethodDef()`) next to the input assembly.
- Directly degrades `ReferenceProxy` (`ReceiverIndex`, `CanReachFromModuleProxy`, `IsVirtual` resolution for `ldvirtftn` in [OBF-003](#obf-003--invalid-ldvirtftn-for-unresolved-non-virtual-callvirt--nested-proxy-leak-into-excluded-types)), `SymbolRenaming` (base-class virtual/interface resolution in sibling DLLs), and `LooksLikeXamlBindable` (`DependencyObject` base walk).

**Fix.**
- Set `module.Location = Path.GetFullPath(path);` after `ModuleDefMD.Load`.
- Configure `if (moduleContext.AssemblyResolver is AssemblyResolver resolver)` to add `Path.GetDirectoryName(Path.GetFullPath(path))` (and `context.DependencySearchDirectories`) to `resolver.PostSearchPaths`, and call `resolver.AddToCache(module)`.

**Test Plan.**
- Unit test loading a single assembly that references a sibling library next to it (not in GAC/app base): assert `typeRef.ResolveTypeDef()` and `memberRef.ResolveMethodDef()` succeed in `AssemblyProcessor.LoadAsync` and `ReferenceProxy` handles `callvirt` to a non-virtual sibling method cleanly.

---

### OBF-005 — `tail. call` + `ret` splitting, `Code.Jmp` mishandling, intensity=0 off-by-one & `MemberRefUser` churn

- **Wave:** Wave 1 · **Priority:** P0 · **Category:** Bug · **Area:** `ControlFlow` · **Status:** Done
- **Where:**
  - [ControlFlowObfuscator.cs:157](../Src/Obfy.Core/Obfuscators/Assembly/ControlFlowObfuscator.cs#L157) (`random.Next(100) > intensity`)
  - [ControlFlowObfuscator.cs:217-227](../Src/Obfy.Core/Obfuscators/Assembly/ControlFlowObfuscator.cs#L217-L227) (`FlattenLinearMethod` chunk split)
  - [ControlFlowObfuscator.cs:312-329](../Src/Obfy.Core/Obfuscators/Assembly/ControlFlowObfuscator.cs#L312-L329) (`ApplyOpaquePredicates` insertion point check)
  - [ControlFlowObfuscator.cs:400-432](../Src/Obfy.Core/Obfuscators/Assembly/ControlFlowObfuscator.cs#L400-L432) (`InsertOpaquePredicate` per-site `MemberRefUser` allocations)
  - [ControlFlowFlattener.cs:31-54, 190-231](../Src/Obfy.Core/Utilities/ControlFlowFlattener.cs#L31-L54) (`CollectLeaders` & block boundary checks)

**Root Cause.**
1. **`tail. call` + `ret` splitting:** ECMA-335 III.2.4 requires a `tail.`-prefixed `call`/`calli`/`callvirt` to be immediately followed by `ret`. Both passes only guard against splitting *immediately* after a prefix (`IsPrefix(instructions[i - 1])`), not *after* the prefixed call:
   - In `ControlFlowObfuscator.FlattenLinearMethod` (lines 217–227), if `depthAfter[i] == 0` at a `tail. call` and `current.Count >= chunkSize`, the chunk ends between `tail. call` and `ret`, inserting `ldc.i4; stloc; br dispatcher` between them.
   - In `ControlFlowObfuscator.ApplyOpaquePredicates` (lines 317–329), if `instructions[i]` is `ret` preceded by `tail. call` (so `instructions[i - 2]` is `tail.`), `IsPrefix(instructions[i - 1])` is `false`, so an opaque predicate is inserted between `tail. call` and `ret`.
   - In `ControlFlowFlattener` (lines 31–54, 190–231), if any branch targets `ret`, `CollectLeaders` starts a new basic block at `ret`, splitting `tail. call` from `ret` across two state blocks and inserting state dispatch instructions between them.
2. **`Code.Jmp` mishandling:** `ControlFlowFlattener.CollectLeaders` checks `FlowControl.Branch | Cond_Branch | Return | Throw`, missing `Code.Jmp` (`FlowControl.Call` in some metadata/dnlib tables or unconditional transfer semantics — note `ControlFlowObfuscator.IsUnconditionalTransfer` at line 369 explicitly checks `Code.Jmp`, while `ControlFlowFlattener` does not). Wait: in dnlib `OpCodes.Jmp.FlowControl` is `FlowControl.Branch` or `Call` depending on table, and `ControlFlowFlattener` treats `FlowControl.Branch` as requiring an `Instruction` operand — `Code.Jmp` has an `IMethod` operand, so `last.Operand is not Instruction` fails validation or causes misclassified fallthrough! Treating `Code.Jmp` explicitly like `FlowControl.Return` (method exit with `IMethod` operand) prevents broken fallthrough/terminator splitting.
3. **Intensity=0 off-by-one:** `ApplySwitchFlattening` line 157 writes `if (random.Next(100) > intensity) return false;`. When `intensity == 0`, `random.Next(100) == 0` evaluates `0 > 0` as `false`, still flattening ~1% of methods at intensity `0` (whereas `ApplyOpaquePredicates` uses `< clampedIntensity` and clamps to `1..100`!).
4. **Wasted `MemberRefUser` allocations:** `InsertOpaquePredicate` (lines 400–432) instantiates 5 new `MemberRefUser`s and `FrameworkReferences.Type(...)` lookups on *every single* predicate insertion instead of caching them once per `ModuleDef` / pass run, inflating GC pressure and dnlib table build work.

**Impact.**
- Invalid IL / `InvalidProgramException` on any F#/C# `tail. call` + `ret` method (e.g., F# tail-recursive builds or IL-rewritten assemblies).
- `Intensity = 0` still mutates methods randomly; high-intensity runs allocate thousands of duplicate `MemberRefUser` objects.

**Fix.**
- Guard all chunk/block splits and opaque-predicate positions against splitting `(tail. + call/calli/callvirt)` from its following `ret` (never split after an instruction whose predecessor is `OpCodes.Tailcall`, and reject or merge `[tail., call*, ret]` as an atomic tail-return unit).
- Handle `Code.Jmp` explicitly as a method terminator in `ControlFlowFlattener` (do not emit trailing `br dispatcher` or `ret` after `jmp`; add `i + 1` as a leader).
- Change line 157 to `if (intensity <= 0 || random.Next(100) >= intensity) return false;` (and stop clamping `0` up to `1` in `ApplyOpaquePredicates` when `intensity <= 0`).
- Cache predicate `MemberRefUser`s once per module in a small `PredicateRefs` helper object.

**Test Plan.**
- IL test containing `tail. call` + `ret` (both void and value-returning, plus a branch targeting `ret`) flattened and wrapped with opaque predicates at intensity 100: verify `tail. call` remains immediately followed by `ret` and passes CLR JIT execution.
- Test with `ControlFlow.Intensity = 0` over 500 methods confirming 0 methods are modified.

---

### OBF-006 — `FindHashOffset` non-unique magic match (self-obfuscation corruption) & Authenticode breakage

- **Wave:** Wave 1 · **Priority:** P0 · **Category:** Bug · **Area:** `AntiTamper` · **Status:** Done
- **Progress (Wave 1):** Encoded `AssemblyHashComputer.Magic` at runtime (removing contiguous marker bytes from `Obfy.Core.dll`) and made both `AssemblyHashComputer.FindHashOffset` and runtime `<AntiTamper>.FindHashOffset` fail closed when the marker appears more than once.
- **Progress (Wave 2 Phase 1):** Excluded PE `OptionalHeader.CheckSum` and Authenticode `DataDirectory[4]` certificate table + trailing certificate blob from both `AssemblyHashComputer` and runtime `<AntiTamper>.Verify` (with PE section-end bounds validation and overflow-safe 64-bit checks). Remaining: resolving `<AntiTamperBlob>._blob` by metadata/RVA instead of marker scan.
- **Progress (Wave 9):** Switched to a per-build CSPRNG 16-byte marker, metadata/RVA `<AntiTamperBlob>._blob` patching (`AntiTamperPePostProcessor` and `AssemblyHashComputer.PatchIntegrityHash` via `FindHashOffsetByMetadata`), and structural detection in `ProtectedInputGuard`.
- **Where:**
  - [AssemblyHashComputer.cs:30-51](../Src/Obfy.Core/Utilities/AssemblyHashComputer.cs#L30-L51) (`FindHashOffset`)
  - [AssemblyHashComputer.cs:56-62](../Src/Obfy.Core/Utilities/AssemblyHashComputer.cs#L56-L62) (`ComputeIntegrityHash`)
  - [AntiTamperObfuscator.cs](../Src/Obfy.Core/Obfuscators/Assembly/AntiTamperObfuscator.cs) (emitted `CreateFindHashOffsetMethod`)

**Root Cause.**
1. `AssemblyHashComputer.FindHashOffset` (and the IL emitted by `AntiTamperObfuscator.CreateFindHashOffsetMethod`) scans the entire PE byte array from offset `0` and returns the **first** match of the static `AssemblyHashComputer.Magic` byte sequence. There is no uniqueness check (unlike `MethodBodyPeEncryptor.PatchBlob`, which explicitly throws if `MethodEncryptionMetadata.Magic` appears more than once). When Obfy self-obfuscates `Obfy.Core.dll` with `AntiTamper` enabled, `Obfy.Core.dll` already contains the literal `Magic` bytes inside `AssemblyHashComputer`'s field initializer (`RVA` data), and `AntiTamperObfuscator` injects a *second* copy inside `Obfy.Runtime.<AntiTamperBlob>._blob`. `PatchIntegrityHash` matches the first copy in `AssemblyHashComputer`, overwriting 32 bytes of `Obfy.Core`'s own data/IL with the SHA-256 hash and leaving `<AntiTamperBlob>` zeroed!
2. `ComputeIntegrityHash` and runtime `Verify()` zero the 32-byte hash slot and `DataDirectory[14]` StrongNameSignature, but do **not** zero PE `OptionalHeader.CheckSum` (64 bytes after OptionalHeader start) or `DataDirectory[4]` (Authenticode `IMAGE_DIRECTORY_ENTRY_SECURITY` certificate table and its trailing bytes).

**Impact.**
- Self-obfuscating `Obfy.Core.dll` (or any assembly embedding `AssemblyHashComputer`) with `AntiTamper` corrupts the assembly and always fails runtime integrity verification.
- Authenticode-signing an `AntiTamper`-protected assembly after obfuscation invalidates the SHA-256 hash and causes `Environment.FailFast` on startup.

**Fix.**
- Generate a **per-build random 16-byte marker** (or locate `_blob` deterministically by field RVA during `AntiTamperPePostProcessor` via `ModuleDefMD` and patch the 16-byte marker + RVA into runtime `Verify` / `FindHashOffset`, OR generate a random 16-byte magic per run and verify uniqueness in `FindHashOffset`, failing loudly if >1 match). Even better: resolve `<AntiTamperBlob>._blob` by metadata/RVA in `AntiTamperPePostProcessor` (so `Obfy.Core` doesn't rely on a fixed static magic array at all), AND use a per-build random marker in `CreateFindHashOffsetMethod` (stored split/XOR'd so the search pattern itself isn't duplicated).
- Exclude PE `CheckSum` and Authenticode certificate table (`DataDirectory[4]` offset/size) from the hash range (see also [OBF-025](#obf-025--in-memory-il-integrity-hashing-multi-point-verification--authenticode-compatibility)).

**Test Plan.**
- Regression test embedding `AssemblyHashComputer.Magic` bytes inside a test assembly's existing field RVA and running `AntiTamper`: assert `AntiTamper` succeeds and passes runtime verification without corrupting the user field.
- Test appending a mock Authenticode certificate directory entry and non-zero `CheckSum` after obfuscation: assert `Verify()` still passes.

---

### OBF-007 — Missing constant cache, double-encrypted string indices, unsafe cast & `-0.0` skip

- **Wave:** Wave 1 · **Priority:** P0 · **Category:** Bug · **Area:** `ConstantEncryption` · **Status:** Done
- **Where:**
  - [ConstantEncryptionObfuscator.cs:489-528](../Src/Obfy.Core/Obfuscators/Assembly/ConstantEncryptionObfuscator.cs#L489-L528) (`CreateNumericDecryptMethod` — no cache)
  - [ObfuscationPhase.cs:21-24](../Src/Obfy.Core/Obfuscators/ObfuscationPhase.cs#L21-L24) & [ConstantEncryptionObfuscator.cs:68-100](../Src/Obfy.Core/Obfuscators/Assembly/ConstantEncryptionObfuscator.cs#L68-L100) (runs after `StringEncryption`)
  - [ConstantEncryptionObfuscator.cs:331](../Src/Obfy.Core/Obfuscators/Assembly/ConstantEncryptionObfuscator.cs#L331) (`(int)instr.Operand`)
  - [ConstantEncryptionObfuscator.cs:386, 394](../Src/Obfy.Core/Obfuscators/Assembly/ConstantEncryptionObfuscator.cs#L386) (`ShouldSkipSingle` / `ShouldSkipDouble` `value == 0.0`)

**Root Cause.**
1. **No caching in `ConstantEncryption`:** Unlike `StringEncryption` (which caches into `_c`), `ConstantEncryptionObfuscator.CreateNumericDecryptMethod` executes `BitConverter.To<T>(D(_d[index], _k), 0)` on **every** constant load. When `Algorithm == Aes256`, every single integer/double constant inside a loop allocates a `byte[]` IV, a `byte[]` ciphertext slice, `Aes.Create()`, `ICryptoTransform`, and a plaintext `byte[]`!
2. **Double-encryption of `<StringDecryptor>` index arguments:** `StringEncryption` (P10) emits `ldc.i4 (index ^ indexXor); call <StringDecryptor>.Decrypt` in user methods. `ConstantEncryption` (P11) immediately scans those same user methods; because `indexXor` is a random 32-bit odd int (`0x100..int.MaxValue`), almost every `index ^ indexXor` exceeds `IntegerThreshold` and gets replaced with `DecryptInt32(constIndex)` — turning every string load into a double decryption call (`Decrypt(DecryptInt32(i))`).
3. **Unsafe `(int)instr.Operand` cast:** `ExtractInt32Value` (line 331) performs an unchecked `(int)instr.Operand` cast on `Code.Ldc_I4` (and `(sbyte)` on `Code.Ldc_I4_S`, `(long)` on `Ldc_I8`, `(float)` on `Ldc_R4`, `(double)` on `Ldc_R8`). If an instruction has an unexpected/null operand (or `byte`/`short` in synthetic IL), it throws `InvalidCastException` / `NullReferenceException`.
4. **`-0.0f` / `-0.0` skipped:** `value == 0.0f` (line 386) and `value == 0.0` (line 394) evaluate `true` for IEEE-754 negative zero (`-0.0`), leaving `-0.0` unencrypted even though it is bit-distinct (`0x80000000` / `0x8000000000000000`) from `+0.0`.

**Impact.**
- `ConstantEncryption` with `Aes256` inside any tight loop degrades throughput by 100x–1000x and causes massive GC heap allocation storms.
- `StringEncryption` + `ConstantEncryption` doubles call overhead on every string literal and bloats the `_d` constant table with every string index.

**Fix.**
- Add typed primitive caches (or wait for [OBF-019](#obf-019--stateless-zero-allocation-primitive-cipher--masked-call-site-indices) to use a stateless zero-allocation primitive cipher, plus cache AES results in typed `T[]` + `bool[]`/`BitArray` or pre-decrypt in `.cctor` / lazy-init array).
- In `ConstantEncryptionObfuscator`, skip `ldc.i4` instructions whose immediate successor is a `call` to a known `<StringDecryptor>` method (or record/tag synthetic index loads in `PipelineContext`).
- Use safe pattern matching (`instr.Operand is int v ? v : null`, `instr.Operand is sbyte sb ? sb : ...`) in `Extract*Value`.
- Check `BitConverter.SingleToInt32Bits(value) == 0` / `BitConverter.DoubleToInt64Bits(value) == 0` so `-0.0` is encrypted if `SkipCommonFloats`/`SkipCommonDoubles` targets only `+0.0` (or keep `-0.0` intentionally documented).

**Test Plan.**
- Verify `StringEncryption` + `ConstantEncryption` combined does not wrap `<StringDecryptor>` index arguments in `DecryptInt32(...)`.
- Benchmark / allocation test (`GC.GetAllocatedBytesForCurrentThread()`) verifying repeated constant decrypt calls allocate 0 bytes after warmup.
- Test negative zero `-0.0` constant encryption preserves sign bit (`1.0 / -0.0 == double.NegativeInfinity`).

---

### OBF-008 — `*.g.resources` corruption, `\u0001` sentinel collision, `_c` cache race, missing prefix guard & no dedup

- **Wave:** Wave 1 · **Priority:** P0 · **Category:** Bug · **Area:** `StringEncryption` / `DecryptorIl` · **Status:** Done
- **Progress (Wave 1):** Excluded `*.g.resources`, pre-allocated `_c` in `<StringDecryptor>.cctor` to eliminate cache races, guarded instruction prefixes (`tail.`/`constrained.`) in `RewriteResourceManagerGetString`, deduplicated string literals via `stringIndexMap`, and preserved `cctorPrefixLocalCount` in `DecryptorIl.ResetRvaStorage`. (The `'\u0001'` `ResourceCipherPrefix` sentinel was subsequently replaced in Wave 9 below.)
- **Progress (Wave 9):** Removed dead `ResourceCipherPrefix` and replaced it with a per-build key-derived 6-char `ResourceCipherTag` (`'\u0001'` + 5 chars in `U+E000..U+E0FF`) verified with inline XOR char checks, with prior-build ciphertext detection supporting `MinStringLength = 0` empty strings (`>= 18` chars / `>= 8` decoded bytes).
- **Where:**
  - [StringEncryptionObfuscator.cs:150-152](../Src/Obfy.Core/Obfuscators/Assembly/StringEncryptionObfuscator.cs#L150-L152) (no string deduplication)
  - [StringEncryptionObfuscator.cs:342](../Src/Obfy.Core/Obfuscators/Assembly/StringEncryptionObfuscator.cs#L342) (`*.g.resources` included)
  - [StringEncryptionObfuscator.cs:420-426, 600-603](../Src/Obfy.Core/Obfuscators/Assembly/StringEncryptionObfuscator.cs#L420-L426) (`'\u0001'` sentinel collision)
  - [StringEncryptionObfuscator.cs:484-520](../Src/Obfy.Core/Obfuscators/Assembly/StringEncryptionObfuscator.cs#L484-L520) (missing `IsPrefix` guard in `RewriteResourceManagerGetString`)
  - [DecryptorIl.cs:380-415](../Src/Obfy.Core/Utilities/DecryptorIl.cs#L380-L415) (`_c` cache race condition)
  - [DecryptorIl.cs:599](../Src/Obfy.Core/Utilities/DecryptorIl.cs#L599) (`ResetRvaStorage` wipes all `.cctor` locals)

**Root Cause.**
1. **`*.g.resources` corruption:** `EncryptResourceStrings` filters `name.EndsWith(".resources", ...)` (line 342), which matches WPF/Silverlight compiled resource containers (`*.g.resources`). Those contain binary BAML streams and URI-keyed streams; rewriting them via `ResourceWriter` or assuming `ResourceManager.GetString` usage can break WPF pack URI loading or skip non-string entries that fail `ResourceReader` roundtripping.
2. **`'\u0001'` sentinel collision:** Encrypted resource strings are prefixed with `'\u0001'` (`ResourceCipherPrefix`). Any plaintext resource string in the input that legitimately starts with `'\u0001'` is treated as "already encrypted" during obfuscation (line 420) and skipped, then at runtime `Dr` strips `'\u0001'` and attempts `Convert.FromBase64String`, swallowing the `FormatException` and returning the string *still with `'\u0001'`*, or throwing/corrupting if it happens to look like valid Base64!
3. **`_c` cache race condition:** `DecryptorIl.CreateStringDecrypt` checks `if (_c == null) _c = new string[_s.Length];` after decrypting (lines 400–409) without synchronization or `Interlocked.CompareExchange`. Under multi-threaded startup:
   - Thread A and Thread B both observe `_c == null` and decrypt indices `0` and `1`.
   - Thread A creates `arr1`, stores `arr1` in `_c`, and writes `arr1[0]`.
   - Thread B creates `arr2` and overwrites `_c = arr2` — silently wiping `arr1[0]` (minor), OR more subtly if `_c` initialization and element read/write reorder on weak memory models (ARM64), a reader can observe `_c != null` before the array length/zeroing or miss volatile ordering. Using `Interlocked.CompareExchange(ref _c, new string[_s.Length], null)` (or initializing `_c` in `.cctor`) eliminates the race completely.
4. **Missing `IsPrefix` guard:** `RewriteResourceManagerGetString` replaces `callvirt ResourceManager.GetString` with static `call Ds`/`Ds2` without checking `i > 0 && ObfuscatorHelpers.IsPrefix(instructions[i - 1])`. A `tail. callvirt ResourceManager.GetString` or `constrained.` prefix produces invalid/unverifiable IL if replaced improperly or leaves a dangling prefix.
5. **No string deduplication:** Identical string literals across methods are encrypted separately and appended as duplicate blobs to `_s` (lines 150–152), bloating assembly size and `.cctor` initialization memory.
6. **Fragile `ResetRvaStorage`:** `DecryptorIl.ResetRvaStorage` (line 599) calls `cctorBody.Variables.Clear()`, wiping *all* locals rather than preserving locals declared before `cctorPrefixCount`. Currently `<StringDecryptor>.cctor` and `<ConstantDecryptor>.cctor` happen to have 0 prefix locals, so this silently relies on that invariant.

**Impact.**
- WPF applications with `*.g.resources` and `EncryptResourceStrings = true` can fail at BAML/resource load time.
- Resource strings beginning with `'\u0001'` are silently skipped or mis-decoded.
- Multi-threaded initialization of `_c` on ARM64 / high-concurrency startup can race and waste work.
- `tail. callvirt ResourceManager.GetString` produces invalid IL.

**Fix.**
- Skip `*.g.resources` in `EncryptResourceStrings` (or inspect resource entries and exclude `.baml` / non-string resources cleanly).
- Replace the raw `'\u0001'` single-char prefix with a distinct multi-byte/header tag (e.g., `"\u0001OBFY:"` + key-derived MAC or distinct private sentinel verified before Base64 decode, or track encrypted resource indices/keys per `.resources` file).
- Initialize `_c = new string[_s.Length]` in `<StringDecryptor>.cctor` (or use `Interlocked.CompareExchange`).
- Check `i > 0 && ObfuscatorHelpers.IsPrefix(instructions[i - 1])` in `RewriteResourceManagerGetString` (and keep `tail.` safely if applicable, skipping `constrained.`/`unaligned.`).
- Deduplicate plaintext strings via `Dictionary<string, int>` (when using distinct per-entry nonces/salts, share index/slot or deduplicate cache entries).
- Snapshot `cctorPrefixLocalCount` in `CreateDecryptorType` and truncate `Variables` back to `cctorPrefixLocalCount` instead of `Clear()`.

**Test Plan.**
- WPF fixture with `*.g.resources` + `StringEncryption.EncryptResourceStrings = true`: verify BAML loads cleanly.
- Test resource string starting with `'\u0001'` (e.g. `"\u0001hello"` and `"\u0001AAAA"`): verify roundtrip preserves exact string.
- Multi-threaded `Parallel.For` decryption stress test across 100 threads on newly initialized assembly.
- Test method ending with `tail. callvirt ResourceManager.GetString`.

---

### OBF-009 — Foreign-assembly stream corruption, typed namespace bug & loader detection false positives

- **Wave:** Wave 1 · **Priority:** P0 · **Category:** Bug · **Area:** `ResourceEncryption` · **Status:** Done
- **Where:**
  - [ResourceEncryptionObfuscator.cs:127-164](../Src/Obfy.Core/Obfuscators/Assembly/ResourceEncryptionObfuscator.cs#L127-L164) (`ContainsObfyResourceLoader`)
  - [ResourceEncryptionObfuscator.cs:275-408](../Src/Obfy.Core/Obfuscators/Assembly/ResourceEncryptionObfuscator.cs#L275-L408) (`CreateLoadResourceStreamMethod` omits `asm == ExecutingAssembly` check)
  - [ResourceEncryptionObfuscator.cs:455-466](../Src/Obfy.Core/Obfuscators/Assembly/ResourceEncryptionObfuscator.cs#L455-L466) (`CreateLoadResourceStreamTypedMethod` `ns == null` & `name == null`)
  - [ResourceEncryptionObfuscator.cs:498-584](../Src/Obfy.Core/Obfuscators/Assembly/ResourceEncryptionObfuscator.cs#L498-L584) (`RewriteResourceLoads` missing `IsPrefix` guard)

**Root Cause.**
1. **`LoadResourceStream(Assembly asm, string name)` does not check `asm` identity:** Every rewritten `asm.GetManifestResourceStream(name)` call checks only whether `name` is in `_n` (lines 331–351). If code calls `otherAssembly.GetManifestResourceStream("config.json")` where the current assembly also has an encrypted `"config.json"` resource, `LoadResourceStream` intercepts the foreign assembly's unencrypted stream, disposes it, and feeds plaintext bytes into `D(bytes, _k)` (AES/XOR decrypt), throwing `CryptographicException` or returning garbage!
2. **`LoadResourceStreamTyped(Assembly asm, Type type, string name)` bugs:**
   - Line 455 checks `Brtrue` (`ns != null`) instead of `string.IsNullOrEmpty(ns)`. If `type.Namespace` is `""`, it emits `".name"` instead of `"name"`.
   - If `name == null`, `string.Concat(ns, ".", null)` turns `null` into `ns + "."` instead of throwing `ArgumentNullException` or letting `asm.GetManifestResourceStream(type, name)` handle null matching BCL semantics.
3. **`ContainsObfyResourceLoader` false positives:** Matches *any* static `Stream (Assembly, string)` method in the input assembly that calls `GetManifestResourceStream` and `new MemoryStream(byte[])` (lines 127–164). Legitimate user helper libraries (e.g., an embedded-resource caching helper) trigger a false-positive "already protected" refusal.
4. **Missing `IsPrefix` guard in `RewriteResourceLoads`:** Rewrites `callvirt` to `call` without checking for `tail.` / `constrained.` prefixes.

**Impact.**
- Runtime `CryptographicException` or silent data corruption whenever an assembly loads a resource from *another* assembly whose name collides with a resource in `_n`.
- Legitimate assemblies containing a `Stream Load(Assembly, string)` helper are refused by `ProtectedInputGuard` / `ContainsObfyResourceLoader`.

**Fix.**
- In `LoadResourceStream`, check `ReferenceEquals(asm, typeof(<ResourceDecryptor>).Assembly)` (or `Assembly.GetExecutingAssembly()`) before checking `_n`; if `asm` is a different assembly, return the raw `GetManifestResourceStream` untouched.
- In `LoadResourceStreamTyped`, call `string.IsNullOrEmpty(ns)` and check `name == null` (pass `null` directly to `GetManifestResourceStream(type, name)` or mirror BCL semantics).
- Make `ContainsObfyResourceLoader` require a stronger Obfy signature (e.g., presence of the Obfy decryptor pattern + `_n` array / AES/XOR helper structure, or an internal marker) so normal user helpers don't false-positive.
- Add `IsPrefix` guard to `RewriteResourceLoads`.

**Test Plan.**
- Multi-assembly test where Assembly A encrypts `"data.txt"` and calls `assemblyB.GetManifestResourceStream("data.txt")`: verify Assembly B's plaintext resource is returned uncorrupted.
- Test user assembly containing a benign `static Stream ReadRes(Assembly a, string n)` calling `GetManifestResourceStream` + `new MemoryStream(bytes)`: verify `ResourceEncryption` does not falsely refuse it.

---

### OBF-010 — Self-contained framework embedding, stream leak, closed-set unobfuscated embed & transitive refs

- **Wave:** Wave 1 · **Priority:** P0 · **Category:** Bug · **Area:** `DependencyEmbedding` · **Status:** Done
- **Progress (Wave 1):** Checked `IsFrameworkAssembly` before probing disk directories (blocking self-contained `System.*`/`Microsoft.*`/`mscorlib` embedding), wrapped `Resolve` stream handling in `try/finally` and `new AssemblyName` in `try/catch` (with null `args` guard), and routed `<Embed>.Register()` through `RuntimeInjection.AppendHelperModuleInitializerCall`. (Transitive `AssemblyRef` traversal landed in Wave 2 Phase 1, and closed-set obfuscated re-embedding landed in Wave 9 below.)
- **Progress (Wave 9):** Implemented closed-set obfuscated dependency re-embedding in topological post-order before `SaveAsync` so embedded sibling resources contain obfuscated bytes instead of raw inputs.
- **Where:**
  - [DependencyEmbeddingObfuscator.cs:90-99](../Src/Obfy.Core/Obfuscators/Assembly/DependencyEmbeddingObfuscator.cs#L90-L99) (`IsFrameworkAssembly` only checked when `path is null`)
  - [DependencyEmbeddingObfuscator.cs:334-395](../Src/Obfy.Core/Obfuscators/Assembly/DependencyEmbeddingObfuscator.cs#L334-L395) (unhandled `new AssemblyName`, stream leak without `try/finally`)
  - [ClosedSetProcessor.cs:166-170](../Src/Obfy.Core/Services/Solution/ClosedSetProcessor.cs#L166-L170) (Phase 1 runs P8 reading raw on-disk DLLs before sibling obfuscation)

**Root Cause.**
1. **Self-contained builds embed `System.*.dll`:** In `DependencyEmbeddingObfuscator.ObfuscateAsync` (lines 90–99), `IsFrameworkAssembly(simple)` is **only** consulted when `FindSiblingInDirectories(...)` returns `null`! In a self-contained publish directory (where `System.Runtime.dll`, `System.Private.CoreLib.dll`, `Microsoft.CSharp.dll`, etc. sit beside the app `.dll`), every framework reference resolves on disk and gets embedded into `Obfy.Embedded.*`, massively inflating the binary and risking duplicate assembly loads in `AssemblyLoadContext`.
2. **Stream leak & unhandled `new AssemblyName`:** In the emitted `Resolve(object, ResolveEventArgs)` IL (lines 334–395):
   - `new AssemblyName(args.Name)` throws `FileLoadException` / `ArgumentException` if `args.Name` is malformed or empty, without catching it and returning `null`.
   - `stream.Dispose()` (line 387) is placed inline after `readLoop` with **no `try/finally`** (`ExceptionHandlerType.Finally`); any exception in `stream.Length` or `stream.Read` leaks the stream.
3. **Closed-set embeds unobfuscated on-disk sibling DLLs:** In `ClosedSetProcessor`, Phase 1 runs `<= SymbolRenaming` (which includes `DependencyEmbedding` at P8) sequentially across modules. `DependencyEmbedding` reads `File.ReadAllBytes(path)` directly from the *input* directory, embedding the **unobfuscated** original sibling DLLs before they are obfuscated and saved in Phase 3!
4. **Misses transitive `AssemblyRef`s:** Only direct `module.GetAssemblyRefs()` of the root module are walked. If `LibA.dll` is embedded and depends on `LibB.dll` (not directly referenced by `App.exe`), `LibB.dll` is omitted and fails to load at runtime.

**Impact.**
- Self-contained outputs bloat by tens of megabytes and risk CLR type-identity mismatches from loading duplicate framework assemblies.
- Closed-set + `DependencyEmbedding` silently ships plaintext unobfuscated dependencies inside the entry executable.
- Apps with transitive non-framework dependencies fail with `FileNotFoundException` at runtime.

**Fix.**
- Check `IsFrameworkAssembly(simple)` **before** probing `searchDirs` (unless explicitly matched by user `IncludePatterns` other than `"*.dll"`).
- Wrap `stream` usage in `Resolve` inside a `try/finally` EH block and guard `args.Name` / `new AssemblyName(...)` so invalid names return `null`.
- Perform transitive `AssemblyRef` traversal (reading metadata via `PEReader`/`ModuleDefMD` of each embedded dependency in `searchDirs`, skipping framework assemblies and cycles).
- In `ClosedSetProcessor`, run `DependencyEmbedding` **after** sibling closed-set modules have been obfuscated and serialized to `tempDir` (or re-pack `Obfy.Embedded.*` resources from obfuscated closed-set outputs when `DependencyEmbedding` is enabled).

**Test Plan.**
- Test with a mocked `System.Text.Json.dll` sitting next to input assembly: verify `IsFrameworkAssembly` prevents embedding it.
- Transitive test: `App` → `LibA` → `LibB` (where `App` has no direct ref to `LibB`): verify both `LibA` and `LibB` are embedded and resolve cleanly when sibling DLLs are deleted.
- Closed-set test with `DependencyEmbedding` + `SymbolRenaming` enabled: verify the embedded `Obfy.Embedded.LibA.dll` resource contains the **obfuscated** `LibA`, not the plaintext input.

---

### OBF-011 — Inclusions skipping helpers, name collisions, XAML over-exclusion & closed-set/metadata gaps

- **Wave:** Wave 1 · **Priority:** P0 · **Category:** Bug · **Area:** `SymbolRenaming` / `ClosedSet` · **Status:** Done
- **Progress (Wave 1):** Bypassed `Inclusions` for renamable injected helpers, seeded `NameGenerator` with existing symbols (stripping `get_`/`set_`/`add_`/`remove_`/`raise_`), isolated `closedSetXamlTypes` in `PipelineContext.XamlExcludedTypes`, preserved `.resx` `.resources` when `ResourceManager(string, Assembly)` is used (including alongside `StringEncryption` and short literals), resolved nested `ExportedType`s, skipped `[ComImport]` (`type.IsImport`), renamed `OtherMethods`/`InvokeMethod`, and unified overloaded indexer names to match `[DefaultMember]`. Remaining: per-TFM `AssemblyResolver` isolation in `ClosedSetProcessor.LoadRemainingAsync`.
- **Progress (Wave 9):** Added per-TFM `AssemblyResolver` isolation and per-TFM `AddModernRuntimeSearchPath` in `ClosedSetProcessor.LoadRemainingAsync` so multi-TFM closed sets never collide across target frameworks.
- **Where:**
  - [SymbolRenamingObfuscator.cs:65, 339](../Src/Obfy.Core/Obfuscators/Assembly/SymbolRenamingObfuscator.cs#L65) & [NameGenerator.cs:50](../Src/Obfy.Core/Utilities/NameGenerator.cs#L50) (unrenamed names not seeded)
  - [SymbolRenamingObfuscator.cs:169-191, 2003-2023](../Src/Obfy.Core/Obfuscators/Assembly/SymbolRenamingObfuscator.cs#L169-L191) (`OtherMethods` & `EventDef.InvokeMethod` not renamed)
  - [SymbolRenamingObfuscator.cs:1175-1183](../Src/Obfy.Core/Obfuscators/Assembly/SymbolRenamingObfuscator.cs#L1175-L1183) (`FindExportedTypeInSet` ignores nested `ExportedType`)
  - [SymbolRenamingObfuscator.cs:1278-1329](../Src/Obfy.Core/Obfuscators/Assembly/SymbolRenamingObfuscator.cs#L1278-L1329) (`RenameDerivedResources` ignores `ResourceManager` `ldstr`s)
  - [SymbolRenamingObfuscator.cs:1331-1359](../Src/Obfy.Core/Obfuscators/Assembly/SymbolRenamingObfuscator.cs#L1331-L1359) (`SyncDefaultMember` overloaded indexer mismatch)
  - [SymbolRenamingObfuscator.cs:1635, 1666](../Src/Obfy.Core/Obfuscators/Assembly/SymbolRenamingObfuscator.cs#L1635-L1667) (`Inclusions.HasAny` skips `Obfy.Runtime.*`)
  - [SymbolRenamingObfuscator.cs:1730-1755](../Src/Obfy.Core/Obfuscators/Assembly/SymbolRenamingObfuscator.cs#L1730-L1755) (`[ComImport]` / `type.IsImport` not skipped)
  - [ClosedSetProcessor.cs:151-158](../Src/Obfy.Core/Services/Solution/ClosedSetProcessor.cs#L151-L158) (`closedSetXamlTypes` pushed into `Exclusions.Types`)
  - [ClosedSetProcessor.cs:339-351](../Src/Obfy.Core/Services/Solution/ClosedSetProcessor.cs#L339-L351) (shared `AssemblyResolver` TFM collision)

**Root Cause.** Nine correctness and security defects cluster in assembly symbol renaming and closed-set coordination:
1. **`Inclusions.HasAny` skips all injected runtime helpers:** `ShouldSkipType` checks `RuntimeInjection.ShouldRename(context, type)` (returns `true`), then hits `if (!ObfuscationAttributeRules.TypeMayContainInclusions(type, inclusions)) return true;` (line 1666). Whenever any inclusion filter is active, `Obfy.Runtime.<StringDecryptor>`, `<AntiDebug>`, `<AntiTamper>`, `<Vm>`, etc. are never renamed.
2. **`NameGenerator` is not seeded with unrenamed symbols:** `_used` starts empty after `_nameGenerator.Reset()`. In `Sequential` (`a`, `b`, ...) or `Random` mode, if an unrenamed public/excluded type or method is already named `a` or `b` in the same scope, `NameGenerator` can hand out `a`, producing duplicate member/type names and invalid metadata!
3. **`ClosedSetProcessor` puts `closedSetXamlTypes` into `Exclusions.Types`:** Lines 151–158 add every XAML-referenced type across the closed set to `job.Settings.Exclusions.Types`. That disables **all** obfuscation passes (StringEncryption, ConstantEncryption, ControlFlow, Virtualization, MethodEncryption, ReferenceProxy), not just `SymbolRenaming`!
4. **`RenameDerivedResources` breaks `.resx` `ResourceManager` lookups:** Renaming a WinForms/component type renames `OldFullName.resources` and `<ResourceDecryptor>.cctor` strings (lines 1278–1329), but does *not* rewrite the `ldstr "Ns.OldForm"` argument passed to `new ResourceManager(string, Assembly)` inside the form's `.cctor`/`ResourceManager` property getter (`MissingManifestResourceException` at runtime!).
5. **Closed-set shared `AssemblyResolver` TFM collision:** `LoadRemainingAsync` (lines 339–351) creates one `AssemblyResolver` and calls `resolver.AddToCache(module)` for every loaded assembly. When a solution contains multi-TFM outputs of the same assembly identity (`net8.0` and `net8.0-windows`), the second TFM collides in the resolver cache and `Resolve()` returns the first TFM's module.
6. **Nested `ExportedType` resolution:** `FindExportedTypeInSet` (lines 1175–1183) calls `FindType(chosen, exported.TypeNamespace, exported.TypeName)` which only scans top-level `chosen.Types`; `[assembly: TypeForwardedTo(typeof(Outer.Inner))]` nested `ExportedType`s fail to update.
7. **`[ComImport]` not skipped:** `ShouldSkipType`/`CanRenameType` checks `IsComVisibleTrue`, but never checks `type.IsImport` (`[ComImport]`), renaming COM interop coclasses/interfaces and breaking RCW/CCW binding.
8. **`OtherMethods` and `EventDef.InvokeMethod` not renamed:** `PropertyAccessors` / `EventAccessors` (lines 2003–2023) inspect `property.OtherMethods`, `evt.InvokeMethod`, and `evt.OtherMethods` for eligibility, yet lines 169–191 only add `GetMethod`/`SetMethod` and `AddMethod`/`RemoveMethod` to `methodRenames`, leaving `OtherMethods`/`InvokeMethod` with stale unrenamed names (or skipping them inconsistently).
9. **Overloaded indexer `DefaultMemberAttribute` mismatch:** When a type defines two indexers (`this[int]` and `this[string]`), both share `Name == "Item"` and a single `[DefaultMember("Item")]` attribute. `SyncDefaultMember` (lines 1331–1359) updates `DefaultMemberAttribute` on the first indexer rename to `newName1`, then fails to match `"Item"` on the second indexer (giving them different names `newName1` and `newName2` while `DefaultMemberAttribute` only points to `newName1`, breaking reflection/dynamic indexing).

**Impact.**
- Inclusions leave `Obfy.Runtime.*` markers exposed; sequential renaming can corrupt types that already contain short names (`a`, `b`); multi-TFM closed sets mis-resolve types; WinForms `.resx` apps crash on startup when `RenameTypes` renames a form; COM interop interfaces break; XAML apps lose all IL/string/CF protection on ViewModels/code-behind.

**Fix.**
1. Allow `RuntimeInjection.IsInjectedHelper(context, type) && RuntimeInjection.ShouldRename(context, type)` to bypass `Inclusions` filtering (so helpers are always renamed when `SymbolRenaming.Enabled`).
2. Seed `NameGenerator` with all existing unrenamed type/member/namespace names in scope before generating renames (e.g., `SeedReservedNames(...)`), or scope uniqueness per declaring type/namespace after seeding existing names.
3. Pass `closedSetXamlTypes` as a dedicated `SymbolRenaming`-only preserved set (matching `xamlReferencedTypes`) instead of polluting `Exclusions.Types`.
4. Detect `new ResourceManager("...", ...)` `ldstr` arguments referencing `oldRuntimeNames` in `RenameDerivedResources` and rewrite them alongside `.resources` names (and handle `ComponentResourceManager(typeof(MyForm))` naturally).
5. Use a per-TFM or per-module `AssemblyResolver` (keyed by `ClosedSetPath.FindTfmSegment`) instead of sharing one `AssemblyResolver` cache across distinct TFMs.
6. Walk `exported.Implementation is ExportedType parent` recursively in `FindExportedTypeInSet` to resolve nested forwarded types.
7. Skip `type.IsImport` (and methods/interfaces on `[ComImport]` types) in `CanRenameType`/`ShouldSkipType`.
8. Rename `property.OtherMethods` and `evt.InvokeMethod` / `evt.OtherMethods` consistently alongside `get_`/`set_`/`add_`/`remove_` (or exclude properties/events with unrenamable `OtherMethods`).
9. Assign one shared obfuscated name to all indexer properties of the same declaring type (`group by (declaringType, originalName)` for `IsIndexer(property)`).

**Test Plan.**
- Inclusions test: set `Inclusions.Types = ["TargetClass"]` and verify `Obfy.Runtime.<StringDecryptor>` is still renamed.
- Collision test: input type containing an excluded method named `a` with `NamingMode.Sequential`: verify no duplicate method name `a` is emitted.
- WinForms `.resx` test with `RenameTypes = true` + `ResourceEncryption`: verify `ResourceManager` loads form resources at runtime.
- `[ComImport]` interface test, nested `[TypeForwardedTo]` closed-set test, overloaded indexer reflection test, and multi-TFM closed-set test.

---

### OBF-012 — Missing attribute targets, nullable preset breakage & watermark short-name hijack

- **Wave:** Wave 1 · **Priority:** P1 · **Category:** Bug · **Area:** `MetadataRemoval` / `Watermark` · **Status:** Done
- **Progress (Wave 1):** Updated `MetadataRemovalObfuscator` to strip return/argument `ParamDefs` and `GenericParameters` while honoring exclusions/`[Obfuscation]`/method-only `Inclusions`, and restricted `WatermarkObfuscator` to exact `Obfy.Runtime.WatermarkAttribute` namespace+name and `.ctor(string)`.
- **Progress (Wave 4):** Completed `MetadataSettings.StripNullabilityAttributes` opt-in split (default `false` in `Standard` and `Aggressive` presets so runtime NRT metadata for `System.Text.Json`/EF Core stays intact), alongside `StripAssemblyMetadata`, `StripParameterNames`, return/generic parameter and interface attribute targets, full exclusion honoring, and strict `WatermarkAttribute` full-name matching.
- **Where:**
  - [MetadataRemovalObfuscator.cs:50-61](../Src/Obfy.Core/Obfuscators/Assembly/MetadataRemovalObfuscator.cs#L50-L61) (ignores `Exclusions` on types/members)
  - [MetadataRemovalObfuscator.cs:120-131](../Src/Obfy.Core/Obfuscators/Assembly/MetadataRemovalObfuscator.cs#L120-L131) (`NullableAttribute` / `NullableContextAttribute` in `attributesToRemove`; missing compiler/build attributes)
  - [MetadataRemovalObfuscator.cs:146-149](../Src/Obfy.Core/Obfuscators/Assembly/MetadataRemovalObfuscator.cs#L146-L149) (`method.Parameters` misses return param `Sequence == 0`; misses `GenericParameters`)
  - [ObfySettings.cs:196, 212](../Src/Obfy.Core/Models/ObfySettings.cs#L196) (`Standard`/`Aggressive` enable `RemoveAttributes = true`)
  - [WatermarkObfuscator.cs:57-92](../Src/Obfy.Core/Obfuscators/Assembly/WatermarkObfuscator.cs#L57-L92) (hijacks any `WatermarkAttribute` by short name)

**Root Cause.**
1. **`MetadataRemovalObfuscator` skips attribute targets:** Line 146 iterates `method.Parameters`, which in dnlib omits the return parameter (`method.Parameters.ReturnParameter` / `method.ParamDefs` where `Sequence == 0`) — so `[return: Nullable]` and `[return: CompilerGenerated]` survive. It also skips `type.GenericParameters`, `method.GenericParameters`, `type.Interfaces`, `DeclSecurities`, and `ExportedTypes`.
2. **Ignores type/member exclusions:** `RemoveAttributes` only checks `exclusions.Attributes` (line 201), ignoring `Exclusions.Types`, `Exclusions.Namespaces`, `Exclusions.Methods`, and `[Obfuscation(Exclude = true)]`.
3. **Strips `NullableAttribute` / `NullableContextAttribute` in `Standard` & `Aggressive` presets:** `System.Text.Json` (.NET 9+ `RespectNullableAnnotations`), ASP.NET Core minimal APIs / model binding, and EF Core 8+ conventions inspect `NullableAttribute`/`NullableContextAttribute` at runtime to distinguish `string` from `string?`. Removing them in default `Standard`/`Aggressive` presets silently breaks JSON deserialization, OpenAPI schemas, and DB nullability.
4. **Misses fingerprintable compiler/build attributes:** Does not strip `TupleElementNamesAttribute`, `AsyncStateMachineAttribute`, `IteratorStateMachineAttribute`, `AsyncIteratorStateMachineAttribute`, `NativeIntegerAttribute`, `ScopedRefAttribute`, `RefSafetyRulesAttribute`, or build metadata (`AssemblyCompanyAttribute`, `AssemblyInformationalVersionAttribute`, etc. when requested).
5. **`WatermarkObfuscator` short-name hijack:** Lines 57–63 (`module.Types.FirstOrDefault(t => t.Name == AttributeTypeName)` and `assembly.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name == AttributeTypeName)`) match any user type named `WatermarkAttribute` regardless of namespace and grab `existingType.FindMethod(".ctor")` without checking for a `(string)` constructor signature.

**Impact.**
- `Standard` and `Aggressive` presets break `System.Text.Json`, ASP.NET Core validation, and EF Core apps that rely on runtime NRT metadata.
- Excluded public APIs lose their `[Nullable]` metadata even when explicitly excluded.
- A user assembly defining `MyApp.WatermarkAttribute` with a parameterless or `(int)` constructor has its attribute hijacked/crashed by `WatermarkObfuscator`.

**Fix.**
- Walk `method.ParamDefs` (including `Sequence == 0` return param), `type.GenericParameters`, `method.GenericParameters`, and respect `Exclusions` + `[Obfuscation]` rules in `MetadataRemovalObfuscator`.
- Split nullability stripping out of `RemoveAttributes` into an opt-in `StripNullabilityAttributes` flag (default `false` in `Standard`/`Aggressive`) — see [OBF-031](#obf-031--genericparam--entrypoint-renaming-internal-virtual-renaming--metadata-granularity).
- Add safe compiler metadata stripping options (`TupleElementNamesAttribute`, state-machine attributes, opt-in assembly build attributes).
- In `WatermarkObfuscator`, match strictly on `Obfy.Runtime.WatermarkAttribute` (namespace + name) and verify `.ctor(System.String)` exists before reusing/replacing.

**Test Plan.**
- `System.Text.Json` (`RespectNullableAnnotations = true`) + EF Core test obfuscated under `Standard`/`Aggressive`: verify non-nullable enforcement still holds.
- Test return-parameter `[Nullable]` and generic-parameter attribute removal when enabled, and verify `WatermarkObfuscator` ignores `CustomNamespace.WatermarkAttribute(int)`.

---

### OBF-013 — Unicode `Cf` compile errors, `ILocalSymbol` visibility bug, dead `RenameNamespaces` & missing syntax forms

- **Wave:** Wave 1 · **Priority:** P0 · **Category:** Bug · **Area:** `SourceSymbolRenamer` · **Status:** Done
- **Where:**
  - [NameGenerator.cs:53-64](../Src/Obfy.Core/Utilities/NameGenerator.cs#L53-L64) (`_unreadableChars` includes `\u200B`, `\u200C`, `\u200D`, `\u2060`, `\uFEFF`)
  - [SourceSymbolRenamer.cs:332-395](../Src/Obfy.Core/Obfuscators/Source/SourceSymbolRenamer.cs#L332-L395) (`TryGetDeclarationIdentifier` & `ShouldRenameDeclaration`)
  - [SourceSymbolRenamer.cs:541-558](../Src/Obfy.Core/Obfuscators/Source/SourceSymbolRenamer.cs#L541-L558) (`ImplementsInterfaceMember`)
  - [SourceSymbolRenamer.cs:560-582](../Src/Obfy.Core/Obfuscators/Source/SourceSymbolRenamer.cs#L560-L582) (`IsExternallyVisible` returns `true` for `ILocalSymbol`)
  - [SourceSymbolRenamer.cs:584-607](../Src/Obfy.Core/Obfuscators/Source/SourceSymbolRenamer.cs#L584-L607) (`CountDeclaration` ignores `SymbolKind.Local`)
  - [ObfySettings.cs:530](../Src/Obfy.Core/Models/ObfySettings.cs#L530) (`RenameNamespaces` unused in `SourceSymbolRenamer`)

**Root Cause.**
1. **Default `NamingMode.Unreadable` breaks C# compilation (`CS0101` / `CS0102`):** `_unreadableChars` contains 5 Unicode format (`Cf`) characters (`\u200B`, `\u200C`, `\u200D`, `\u2060`, `\uFEFF`). Per the C# language spec (ECMA-334 §6.4.3), formatting characters (`Cf`) are *stripped/ignored* when comparing C# identifier equivalence! Two distinct strings like `"_\u200Bl"` and `"_\u200Cl"` pass `NameGenerator._used` (which uses ordinal string equality) yet Roslyn compiles both as `_l`, causing `CS0101`/`CS0102` duplicate member errors!
2. **`IsExternallyVisible` treats `ILocalSymbol` as public:** `ILocalSymbol.DeclaredAccessibility` is `Accessibility.NotApplicable`. `IsExternallyVisible` (lines 560–582) allows `Accessibility.NotApplicable` to continue walking `ContainingSymbol` up to the enclosing `public` method and `public` class, returning `true`! Thus, when `PreservePublicApi = true`, **every local variable inside every public method is skipped**.
3. **Dead `RenameNamespaces` setting:** `SymbolRenamingSettings.RenameNamespaces` is never checked or implemented in `SourceSymbolRenamer`.
4. **Missing C# declaration syntax kinds:** `TryGetDeclarationIdentifier` only handles `Class`, `Struct`, `Interface`, `Enum`, `Record`, `Method`, `Property`, `Event`, `Parameter`, `VariableDeclarator`. It misses `DelegateDeclarationSyntax`, `TypeParameterSyntax`, `LocalFunctionStatementSyntax`, `ForEachStatementSyntax`, `SingleVariableDesignationSyntax` (pattern/out-var/tuple deconstruction), `CatchDeclarationSyntax`, and `ForStatementSyntax` / `UsingStatementSyntax` locals (and `VariableDeclaratorSyntax` checks `Parent.Parent is LocalDeclarationStatementSyntax`, rejecting `for (int i = 0; ...)` and `using (var x = ...)`!).
5. **Missing `SymbolKind.Local` stats:** `CountDeclaration` has no `case SymbolKind.Local` (and `ObfuscationStatistics` may need a counter or map entry).
6. **Base-class indirect interface implementation (`CS0535`):** If `class Base { public void Foo() {} }` (not implementing `IFoo`) is subclassed by `class Derived : Base, IFoo {}`, `ImplementsInterfaceMember` checks `Base.AllInterfaces` (which does not include `IFoo`), renames `Base.Foo`, and breaks compilation of `Derived` with `CS0535`.

**Impact.**
- Running `SourceSymbolRenamer` with default `NamingMode.Unreadable` frequently fails to compile (`CS0101`/`CS0102`).
- `PreservePublicApi = true` completely disables local-variable renaming in public methods.
- Modern C# (`foreach`, `for`, `using`, `out var`, pattern matching, local functions, delegates, generic type params, base-class interface satisfaction) fails or stays unrenamed.

**Fix.**
- Strip `Cf` / Unicode-normalized collisions or introduce a source-safe identifier mode / normalize `Cf` characters out of candidate keys in `NameGenerator._used` (and forbid `Cf` chars in `SourceSymbolRenamer` mode so generated C# identifiers never collide under C# identifier normalization).
- Return `false` immediately in `IsExternallyVisible` when `symbol is ILocalSymbol` (locals are never part of the public API surface).
- Extend `TryGetDeclarationIdentifier` & `ShouldRenameDeclaration` for `DelegateDeclarationSyntax`, `TypeParameterSyntax`, `LocalFunctionStatementSyntax`, `ForEachStatementSyntax`, `CatchDeclarationSyntax`, `SingleVariableDesignationSyntax`, and `ForStatementSyntax`/`UsingStatementSyntax` declarators.
- Implement `RenameNamespaces` in `SourceSymbolRenamer` (updating namespace declarations and `using`/qualified references via `SemanticModel`) or emit a clear warning if disabled/unsupported on partial scopes.
- Check all subtypes in the compilation (`SymbolFinder`/compilation walk) in `IsContractKeptMember` to preserve base-class methods satisfying an interface on any derived type.
- Track `LocalsRenamed` (or count under `ObfuscationStatistics`).

**Test Plan.**
- Stress-test `SourceSymbolRenamer` with `NamingMode.Unreadable` across 200 members in one class: verify zero `CS0101`/`CS0102` errors and successful Roslyn compilation.
- Test `PreservePublicApi = true` on a `public` method with locals (`int x`, `foreach`, `for`, `using`, `out var`, `catch (Exception ex)`): verify all locals rename and compile cleanly.
- Test `Base`/`Derived : Base, IFoo` indirect interface implementation and `Delegate`/`TypeParameter`/`LocalFunction` renaming.

---

### OBF-014 — Expression tree breakage, uncached AES, local-var rejection, `CS0162` & quadratic intensity

- **Wave:** Wave 1 · **Priority:** P1 · **Category:** Bug · **Area:** `SourceControlFlow` / `SourceStringEncryptor` · **Status:** Done
- **Progress (Wave 1):** Updated `SourceStringEncryptor` to skip `Expression<...>` lambdas and `IQueryable` query syntax, cache decrypted strings, emit C# 7.3-compatible `using` blocks, support `u8` literals (skipping `u8 + u8` concatenations), and avoid duplicate helper names; updated `SourceControlFlowObfuscator` with `OpaquePredicate` fallback in `Switch` mode, semantic `MethodNeedsReturnValue`, and non-quadratic `Intensity` gating. Remaining: local-variable hoisting in `SourceControlFlowObfuscator`, eliminating `CS0162` unreachable `throw` after terminal switch returns, and assembly-unique/IVT-safe helper naming in `SourceStringEncryptor`.
- **Progress (Wave 3C):** Local-variable hoisting (with `#nullable enable` reassigned-`var` and guarded-flow preservation), Fisher-Yates shuffled switch cases with XOR-delta transitions, and CSPRNG masked key reconstruction (`SourceRuntimeHelper.GenerateMaskedKeyMethod`) in `SourceStringEncryptor` are now completed. Remaining: eliminating `CS0162` unreachable `throw` after terminal switch returns and assembly-unique/IVT-safe helper naming in `SourceStringEncryptor`.
- **Progress (Wave 9):** Added deterministic 8-hex-char assembly-unique helper suffixes plus `GetTypesByMetadataName` collision checking in `SourceRuntimeHelper.ChooseHelperName` (`CS0162` unreachable throws were already eliminated).
- **Where:**
  - [SourceStringEncryptor.cs:349-361](../Src/Obfy.Core/Obfuscators/Source/SourceStringEncryptor.cs#L349-L361) (uncached `Aes.Create()` + C# 8+ `using var`)
  - [SourceStringEncryptor.cs:414-455](../Src/Obfy.Core/Obfuscators/Source/SourceStringEncryptor.cs#L414-L455) (rewrites inside `Expression<Func<...>>` lambda trees; ignores C# 11 `u8` literals; `InternalsVisibleTo` collision on `Obfy.Runtime.__ObfyStringDecryptor`)
  - [SourceControlFlowObfuscator.cs:117, 174](../Src/Obfy.Core/Obfuscators/Source/SourceControlFlowObfuscator.cs#L117) (quadratic `Intensity` gating)
  - [SourceControlFlowObfuscator.cs:222-245](../Src/Obfy.Core/Obfuscators/Source/SourceControlFlowObfuscator.cs#L222-L245) (syntactic `MethodNeedsReturnValue`)
  - [SourceControlFlowObfuscator.cs:293-349](../Src/Obfy.Core/Obfuscators/Source/SourceControlFlowObfuscator.cs#L293-L349) (`CanFlatten` rejects every method with any local variable, no fallback)
  - [SourceControlFlowObfuscator.cs:302-306, 403, 420-421](../Src/Obfy.Core/Obfuscators/Source/SourceControlFlowObfuscator.cs#L403) (`CS0162` unreachable code after terminal switch return)

**Root Cause.**
1. **`SourceStringEncryptor` breaks `Expression<Func<...>>` trees:** Rewriting a string literal inside `query.Where(x => x.Name == "admin")` into `Decrypt(...)` passes into LINQ/EF Core expression trees, where `Obfy.Runtime.__ObfyStringDecryptor.Decrypt` cannot be translated to SQL and crashes at runtime (`InvalidOperationException`).
2. **Uncached per-call `Aes.Create()`, C# 8+ requirement, `u8` skip & `InternalsVisibleTo` collision:**
   - Every `Decrypt(...)` call instantiates a new `Aes.Create()` and `ICryptoTransform` with zero memoization.
   - Emits C# 8+ `using var` syntax, breaking projects targeting `<LangVersion>7.3</LangVersion>` or earlier (`netstandard2.0` / .NET Framework defaults).
   - `VisitLiteralExpression` only checks `SyntaxKind.StringLiteralExpression`, skipping C# 11 UTF-8 string literals (`SyntaxKind.Utf8StringLiteralExpression`, `"..."u8`).
   - Emits `namespace Obfy.Runtime { internal static class __ObfyStringDecryptor ... }` with fixed namespace/name; two assemblies connected via `[InternalsVisibleTo]` produce `CS0433` ambiguity if both reference the same symbol or share source.
3. **`SourceControlFlowObfuscator` rejects all methods with locals:** `CanFlatten` returns `false` if *any* `LocalDeclarationStatementSyntax` (or loop/`try`/`using`/`out var`/pattern) exists anywhere in the method, and `ControlFlowMode.Switch` has **no fallback** to opaque predicates — leaving nearly every real-world C# method completely untouched!
4. **Syntactic `MethodNeedsReturnValue`, `CS0162`, and quadratic intensity:**
   - `MethodNeedsReturnValue` checks `returnType is "Task" or "ValueTask"` syntactically, failing on `global::System.Threading.Tasks.Task`, `using T = System.Threading.Tasks.Task;`, or `async` custom task-like types (`IAsyncMethodBuilder`).
   - Appending `throw new global::System.InvalidOperationException();` after the `while` loop when all switch cases end in `return`/`throw` causes `CS0162` unreachable code diagnostics (failing `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` builds).
   - Line 117 skips entire methods with `Intensity%` probability, and line 174 skips individual statements inside `InsertOpaquePredicates` with `Intensity%` probability — multiplying to `Intensity²` effective wrapping rate (e.g. `50%` → `25%`).

**Impact.**
- EF Core / LINQ source obfuscation breaks at runtime; `<LangVersion>7.3</LangVersion>` and `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` builds fail to compile; `SourceControlFlow` silently skips almost all realistic C# methods.

**Fix.**
- **Expression trees:** Check semantic `GetTypeInfo` of enclosing `LambdaExpressionSyntax` (or ancestor conversions to `System.Linq.Expressions.Expression` / `Expression<T>`) and skip string encryption inside expression trees.
- **String helper portability & caching:** Add `ConcurrentDictionary<string, string>` (or index-based `string?[]`) caching in `__ObfyStringDecryptor`, replace `using var` with classic `using (...) { ... }`, support `u8` literals (`DecryptUtf8`), and append a random/assembly-unique suffix to `__ObfyStringDecryptor_<id>` (checking `Compilation.AssemblyName` or GUID).
- **Variable hoisting in `SourceControlFlow`:** Hoist top-level `LocalDeclarationStatementSyntax` declarations (`int x;` before `while (__state >= 0)` with assignment `x = expr;` inside the switch case) so methods with local variables can be flattened! When `CanFlatten` still rejects (e.g. `try`/`yield`), fall back to `InsertOpaquePredicates` in `Switch` mode (with a report/log note).
- **Semantic return-type check & `CS0162`:** Use `_model.GetDeclaredSymbol(node)!.ReturnType` (`ReturnsVoid` or non-generic `System.Threading.Tasks.Task`/`ValueTask` when `IsAsync`), and emit an unreachable `if (__state == int.MinValue)` or exit-flag `break` path (or `default: throw ...` / guarded loop exit) rather than unconditional `CS0162` statements after `while`. Fix intensity gating so `Intensity` controls statement/method selection cleanly without squaring.

**Test Plan.**
- Compile & run Roslyn fixtures with: `<LangVersion>7.3</LangVersion>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `Expression<Func<User, bool>>`, `"secret"u8`, and a multi-local method under `ControlFlowMode.Switch`.

---

### OBF-015 — `AntiDecompiler` `.ctor` check, `AntiDump` proactive load/cache bug & `ProtectedInputGuard` bypass

- **Wave:** Wave 1 · **Priority:** P2 · **Category:** Bug · **Area:** `AntiDecompiler` / `AntiDump` / `ProtectedInputGuard` · **Status:** Done
- **Progress (Wave 1):** Updated `AntiDecompilerObfuscator` to validate decoy `.ctor(string)` with `RemovePinnedAndModifiers()` and deduplicate junk names, and updated `AntiDumpObfuscator` to invoke `FlushInstructionCache` and zero Debug Directory `Size` (`+52`).
- **Progress (Wave 2 Phase 1):** Replaced per-byte `Marshal.WriteByte` prologue patching in `AntiDumpObfuscator` with atomic `WriteInt32`/`WriteInt64` writes (x64/x86/ARM64).
- **Progress (Wave 2D):** Completed structural protection marker detection in `ProtectedInputGuard` across renamed outputs (`AntiTamper`, `MethodEncryption`, `ResourceEncryption`, `DependencyEmbedding`, `StringEncryption`, `ConstantEncryption`, `Virtualization`) with zero false positives on `Obfy.Core.dll` and updated `ClosedSetProcessor` refusal messaging.
- **Where:**
  - [AntiDecompilerObfuscator.cs:160-165, 385-402](../Src/Obfy.Core/Obfuscators/Assembly/AntiDecompilerObfuscator.cs#L160-L165) (`AddNamedDecoy` `.ctor` check & `GenerateConfusingName` non-unique names)
  - [AntiDumpObfuscator.cs:277-328, 476](../Src/Obfy.Core/Obfuscators/Assembly/AntiDumpObfuscator.cs#L277-L328) (proactive `LoadLibraryExW`, non-atomic byte patch without `FlushInstructionCache`, Debug Directory size non-zero)
  - [ProtectedInputGuard.cs:55-56](../Src/Obfy.Core/Services/ProtectedInputGuard.cs#L55-L56) (`IsRuntimeHelperFamily` bypassed once renamed)

**Root Cause.**
1. **`AntiDecompiler`:**
   - `AddNamedDecoy` (line 162) calls `attrType.FindMethod(".ctor")` without checking that the constructor signature takes `(System.String)`. If a pre-existing type in global namespace has a parameterless `.ctor()` first, `new CustomAttribute(ctor)` with a string argument produces broken metadata.
   - `GenerateConfusingName` (lines 385–402) does not deduplicate generated names across `JunkTypeCount` types, fields, or `JunkMethodsPerType` methods; two junk types or methods in one type can collide in `Enumerable` / metadata tables.
2. **`AntiDump`:**
   - Line 286 proactively calls `LoadLibraryExW("dbghelp.dll", 0, LOAD_LIBRARY_SEARCH_SYSTEM32)` even when the application has never loaded `dbghelp.dll` — forcing a ~2 MB debugging DLL into process memory and triggering AV/EDR suspicious-module alerts.
   - Lines 314–327 patch the prologue of `MiniDumpWriteDump` one byte at a time via `Marshal.WriteByte` while the page is marked `PAGE_EXECUTE_READWRITE` (`0x40`) and **without** calling `kernel32!FlushInstructionCache` (which can execute torn instructions on concurrent threads or non-coherent I-caches).
   - Line 476 zeroes `DataDirectory[6]` (Debug Directory) **RVA** (`dirBase + 48`), but forgets to zero **Size** (`dirBase + 52`) — unlike Import Directory (lines 472–473), which zeroes both RVA and Size.
3. **`ProtectedInputGuard`:**
   - `IsBlockingRuntimeHelper` (lines 55–56) relies exclusively on `RuntimeInjection.IsRuntimeHelperFamily(type)` (which checks `Namespace == "Obfy.Runtime"`). As noted in `ProtectedInputGuard.cs:14-15`, once `SymbolRenaming` renames `Obfy.Runtime.*`, `ProtectedInputGuard` silently lets an already-obfuscated assembly pass, risking double-encryption of resource strings or mismatched assumptions.

**Impact.**
- Occasional metadata corruption on decoy name collisions or non-string `.ctor` reuse; torn prologue patching / inconsistent Debug Directory header; AV noise from unsolicited `dbghelp.dll` load; unreliable double-obfuscation detection on renamed assemblies.

**Fix.**
- Check `.ctor(string)` signature explicitly in `AddNamedDecoy` and use a per-scope `HashSet<string>` in `GenerateConfusingName`.
- In `AntiDump`: only patch `dbghelp.dll` (and `dbgcore.dll` in Wave 2) if already loaded (`GetModuleHandleW`) unless configured to hook IAT / `LdrLoadDll`, patch atomically (single aligned `WriteInt32`/`WriteInt64` write under `PAGE_READWRITE`/`PAGE_EXECUTE_READWRITE`) followed by `FlushInstructionCache(GetCurrentProcess(), proc, size)`, and zero Debug Directory Size at `dirBase + 52`.
- In `ProtectedInputGuard`, supplement namespace detection with structural/heuristic detection (e.g., `ContainsObfyResourceLoader` + known helper method signatures / embedded `AntiTamper` or `MethodEncryption` markers / custom `ObfyProtected` watermark or metadata check).

**Test Plan.**
- Unit test verifying `AntiDecompiler` with `JunkTypeCount = 50, JunkMethodsPerType = 20` produces 100% distinct type/method/field names and verifies `AddNamedDecoy` skips/fails gracefully if an existing decoy type lacks `.ctor(string)`.
- Verify `AntiDump` leaves `dbghelp.dll` unloaded if not previously loaded (or configurable), zeroes both Debug Directory RVA and Size, and flushes instruction cache.
- Test re-obfuscating a `SymbolRenaming` + `StringEncryption`-protected assembly: `ProtectedInputGuard` detects and refuses it.

---

## Wave 2 — High-ROI Hardening of Existing Passes

### OBF-016 — Integrity-bound encryption keys ("Integrity Encryption")

- **Wave:** Wave 2 · **Priority:** P0 · **Category:** Hardening · **Area:** Cross-Pass (`AntiTamper` / `AntiDebug` / `String` / `Constant` / `Resource` / `Method` / `VM`) · **Status:** Done
- **Progress (Wave 2D):** Wired integrity-bound encryption keys for `StringEncryption`, `ConstantEncryption`, and `ResourceEncryption` via a 32-byte `IntegrityBridgeSecret` reconstructed from the live PE SHA-256 in `<AntiTamper>.Verify()` (`OpCodes.Volatile` release/acquire publication on `_bridge`/`_v`), with `UnmaskKey()` calling `Verify()` when `_bridge` is null and failing closed on a `Verify()` `ret` patch or tampered PE.
- **Progress (Wave 2E):** `MethodEncryption` is now also integrity-bound alongside `StringEncryption`, `ConstantEncryption`, and `ResourceEncryption` via `IntegrityBridgeSecret` / `<AntiTamper>.UnmaskKey()` for unpacked assemblies.
- **Progress (Wave 3B):** Coupled `Virtualization` (`VmImporter` / `VmSeed` `_xorKey`) to `<AntiTamper>.UnmaskKey()` / `IntegrityBridgeSecret`, completing cryptographic integrity binding across all 5 engines (`StringEncryption`, `ConstantEncryption`, `ResourceEncryption`, `MethodEncryption`, and `Virtualization`).
- **Where:**
  - [AntiTamperObfuscator.cs](../Src/Obfy.Core/Obfuscators/Assembly/AntiTamperObfuscator.cs)
  - [AntiDebugObfuscator.cs](../Src/Obfy.Core/Obfuscators/Assembly/AntiDebugObfuscator.cs)
  - [StringEncryptionObfuscator.cs](../Src/Obfy.Core/Obfuscators/Assembly/StringEncryptionObfuscator.cs)
  - [ConstantEncryptionObfuscator.cs](../Src/Obfy.Core/Obfuscators/Assembly/ConstantEncryptionObfuscator.cs)
  - [MethodEncryptionObfuscator.cs](../Src/Obfy.Core/Obfuscators/Assembly/MethodEncryptionObfuscator.cs)
  - [VmSeed.cs](../Src/Obfy.Core/Virtualization/VmSeed.cs)

**Current Weakness.**
All protection checks (`AntiTamper.Verify`, `AntiDebug.Check`, `AntiDump.Wipe`) are standalone `void` methods. An analyst can patch the first byte of each check to `0x2A` (`ret`) in 10 seconds and every encrypted string, constant, resource, method body, and VM handler still decrypts normally.

**Hardening Design.**
Entangle Anti-RE outputs directly into cryptographic key derivation (inspired by ConfuserEx's Integrity/AntiTamper coupling):
1. **Tamper-bound master session key (`AntiTamper`):** Split the `AntiTamper` digest (or specific immutable PE section hashes — e.g., `.text` IL/metadata hash computed after `MethodEncryptionPePostProcessor`!) into key-derivation material `K_integrity`. Derive runtime keys for `StringEncryption`, `ConstantEncryption`, `ResourceEncryption`, `MethodEncryption`, and `VmSeed` as `KDF(embedded_share XOR runtime_computed_section_hash)`.
2. **Patching breaks decryption:** If `<AntiTamper>.Verify` is patched to `ret` (never computing `K_integrity`) or if any IL/metadata byte in the hashed region is modified (including patching `AntiDebug.Check` or `AntiDump.Wipe` to `ret`!), `K_integrity` changes and every string/constant/VM opcode/method IL decrypts to garbage instead of failing loudly at a single identifiable `Environment.FailFast` call site.
3. **State-cookie propagation (`AntiDebug`):** Have `AntiDebug.Check` fold runtime environment state into an opaque 32/64-bit state cookie `S_dbg` (initialized to a specific constant only when all checks pass cleanly without tampering) used to unmask decryptor keys/indices.

**Compatibility / Risk.**
- **Default profile only** for PE/disk-hash entanglement (`NativeAot`/`UnityIl2Cpp`/`BlazorWasm` disable `AntiTamper` anyway, though `AntiDebug` managed state cookies still apply across all profiles).
- **Strong-name & Authenticode:** Ensure only invariant PE/metadata/IL sections (excluding Authenticode, PE CheckSum, StrongName signature, and the hash slot itself) are hashed so post-obfuscation signing does not alter `K_integrity` (see [OBF-025](#obf-025--in-memory-il-integrity-hashing-multi-point-verification--authenticode-compatibility)).
- **Packing compatibility:** Pass the verified in-memory/host-verified integrity digest into the payload via `PackedBootstrap` / `ManagedLauncherPacker` (see [OBF-029](#obf-029--native-packer-bootstrap-encryption-white-box-key-derivation--host-integrity-forwarding)).

**Verification.**
- E2E tamper test: NOP or replace `AntiTamper.Verify` / `AntiDebug.Check` with `ret` (`0x2A`) in an obfuscated assembly and verify string/VM/method decryption fails (producing garbage/exception) rather than executing cleanly.

---

### OBF-017 — Per-entry salted stream cipher, dynamic key reconstruction & Anti-RE self-protection

- **Wave:** Wave 2 · **Priority:** P0 · **Category:** Hardening · **Area:** `EncryptionHelper` / `DecryptorIl` · **Status:** Done
- **Progress (Wave 2 Phase 1):** Replaced offset-0 repeating XOR with an 8-byte CSPRNG-salted ARX stream cipher (`EncryptionHelper.EncryptSaltedXor`/`EncryptBytesSaltedXor` + `DecryptorIl.CreateSaltedXorDecryptBytes`), randomized shuffled key reconstruction in `EmitEncodedKey`, and XOR-masked RVA framing in `PackBlobs`/`EmitByteArrayArray`.
- **Progress (Wave 4):** Added `InlineStringEmitter` (`stackalloc char[]` + CSPRNG XOR-split character/integer emission) across `AntiDebugObfuscator`, `AntiDumpObfuscator`, and `AntiTamperObfuscator`, eliminating all plaintext `OpCodes.Ldstr` and signature magic constants from injected Anti-RE helpers across both `Default` and `NativeAot`/`UnityIl2Cpp`/`BlazorWasm` profiles.
- **Where:**
  - [EncryptionHelper.cs:114-137](../Src/Obfy.Core/Utilities/EncryptionHelper.cs#L114-L137) (`EncryptXor` / `DecryptXor` offset-0 repeating XOR)
  - [DecryptorIl.cs:431-453](../Src/Obfy.Core/Utilities/DecryptorIl.cs#L431-L453) (`EmitEncodedKey` constant mask)
  - [DecryptorIl.cs:570-588](../Src/Obfy.Core/Utilities/DecryptorIl.cs#L570-L588) (`PackBlobs` plain `[count][len][blob]` framing)
  - [ObfuscationPhase.cs](../Src/Obfy.Core/Obfuscators/ObfuscationPhase.cs) & [RuntimeInjection.cs](../Src/Obfy.Core/Pipeline/RuntimeInjection.cs)

**Current Weakness.**
- `EncryptionAlgorithm.Xor` uses static offset-0 repeating XOR across every string (`data[i] ^ key[i % key.Length]`), enabling trivial known-plaintext/crib attacks across strings of the same length/prefix.
- `EmitEncodedKey` reconstructs `_k` in `.cctor` using a deterministic formula `mask = (key.Length * 17 + 0x5A) & 0xFF` and `key[i] ^ mask ^ i` — a single static regex/de4dot pattern extracts `_k` without executing the assembly.
- `PackBlobs` stores an unmasked `[count][len][bytes]...` RVA blob.
- Anti-RE passes (P18–P22) run *after* `StringEncryption` (P10) and `ConstantEncryption` (P11), so Anti-RE helper strings/constants are unencrypted, and `RuntimeHelperOptions.Default` sets `EncryptIl = false`.

**Hardening Design.**
1. **Replace repeating XOR:** Upgrade `EncryptionAlgorithm.Xor` (or add a default fast stream cipher) to a **per-entry salted stream cipher** (e.g., 64-bit nonce/index + splitmix64/ChaCha-quarter-round/Feistel keystream keyed by `_k`, or HMAC-CTR) so identical plaintexts yield distinct ciphertexts without needing `Aes.Create()` overhead.
2. **Dynamic key reconstruction:** Replace `EmitEncodedKey`'s `(len * 17 + 0x5A) ^ i` loop with a randomized per-build sequence of arithmetic/bitwise operations (add/xor/rol/sub/mul with random 32-bit constants) and/or split `_k` across multiple fields/methods combined at first use.
3. **Masked RVA `<Blob>` framing:** XOR-mask the packed RVA blob length table and payload bytes with a keystream derived from the assembly/build seed before `EmitByteArrayArray` unpacks it.
4. **Anti-RE self-protection:** Either add a post-AntiRE second pass (or phase reordering / direct inline calls to `StringEncryptionFallback` & `ConstantEncryptionFallback`) to encrypt strings and constants inside `<AntiDebug>`, `<AntiDump>`, `<AntiTamper>` helpers, and support opt-in `EncryptIl = true` on non-`.cctor` Anti-RE helper methods (once [OBF-001](#obf-001--modulecctor-reverse-order-execution--maxstack-bump-hazard) and [OBF-027](#obf-027--csprng-stream-cipher-encrypted-rva-table-memory-scrubbing--lazy-per-type-decryption) land).

**Verification.**
- Verify two identical strings encrypted with `Xor` produce distinct ciphertexts when salted with distinct entry indices/salts.
- Inspect obfuscated Anti-RE helper IL in ILSpy/dnSpy: zero plaintext `"dbghelp.dll"`, `"MiniDumpWriteDump"`, or `"anti-tamper"` strings remain.

---

### OBF-018 — Multi-decryptor key partitioning, caller-derived salts & VM string pool encryption

- **Wave:** Wave 2 · **Priority:** P0 · **Category:** Hardening · **Area:** `StringEncryption` · **Status:** Done
- **Progress (Wave 2 Phase 1):** Added per-entry salted ARX cipher (`EncryptSaltedXor`) and distinct per-entry-point `(xorKey, offset)` masks across `Decrypt`/`Decrypt2`/`Decrypt3` (`VariantParams`).
- **Progress (Wave 7):** Added caller-derived per-call-site salt parameters (`Decrypt*(encodedIndex, siteSalt)`), `StringEncryptionSettings.CacheStrings` opt-out (omitting the `_c` `string[]` plaintext heap cache), `ConstantEncryption` skipping of both call-site arguments, and `ProtectedInputGuard` detection of 2-arg cacheless decryptors (paired with Wave 5 encrypted VM string pools).
- **Where:**
  - [StringEncryptionObfuscator.cs:54-62, 236-308](../Src/Obfy.Core/Obfuscators/Assembly/StringEncryptionObfuscator.cs#L54-L62) (single decryptor type, single `_k`, single `_s`)
  - [StringEncryptionObfuscator.cs:63-88](../Src/Obfy.Core/Obfuscators/Assembly/StringEncryptionObfuscator.cs#L63-L88) (VM downgrade skips string encryption)
  - [ObfySettings.cs](../Src/Obfy.Core/Models/ObfySettings.cs) (`StringEncryptionSettings`)

**Current Weakness.**
- All strings share one `<StringDecryptor>` class, one `_k` key, and one `_s` table (`Decrypt`, `Decrypt2`, `Decrypt3` are identical wrappers). Any tool that locates `_k` decrypts 100% of the binary's strings at once.
- When `Virtualization` is active, `StringEncryption` skips virtualized methods, leaving their strings plaintext inside the VM bytecode `Ldstr` UTF-8 operands ([OBF-028](#obf-028--rolling-keystream-encrypted-vm-pools-superoperators--obfuscated-member-resolvers)).
- `_c` caches decrypted strings permanently in managed heap memory (`string[]`), allowing a memory dump after startup to harvest all secrets in plaintext.

**Hardening Design.**
1. **Multi-decryptor partitioning:** Emit `N` (e.g., 3–8 configurable) independent decryptor classes/tables with distinct keys and distinct decoding pipelines (e.g., XOR-Feistel, rotated-AES, stack-decoded).
2. **Caller-derived salt parameter:** Change decryptor signature to `string Decrypt(int encodedId, int salt)` where `salt` combines a per-call-site compile-time mask (or caller metadata token / `MethodBase.GetCurrentMethod()` token variant on non-inlined callers) folded into the keystream so copying `Decrypt(id)` blindly fails without `salt`.
3. **VM string pool encryption:** Instead of skipping `StringEncryption` on virtualized methods (which exposes `Ldstr` strings in VM bytecode), either encrypt the VM string pool in `VmSeed`/`StringEncryption` or pass encrypted indices into `Vm` (see [OBF-028](#obf-028--rolling-keystream-encrypted-vm-pools-superoperators--obfuscated-member-resolvers)).
4. **Opt-out caching (`CacheStrings`):** Add `StringEncryptionSettings.CacheStrings` (default `true`; when `false`, decrypt on demand without retaining plaintext in `_c`, or wrap `_c` in short-lived/XOR-guarded entries for high-sensitivity strings).

**Verification.**
- Confirm multiple distinct decryptor classes and keys exist when string count > threshold.
- Verify virtualized methods do not contain plaintext UTF-8 strings in the VM bytecode blob.

---

### OBF-019 — Stateless zero-allocation primitive cipher & masked call-site indices

- **Wave:** Wave 2 · **Priority:** P1 · **Category:** Hardening · **Area:** `ConstantEncryption` · **Status:** Done
- **Progress (Wave 2 Phase 1):** Added pre-computed `.cctor` primitive caches (`_ci`, `_cl`, `_cf`, `_cd` — zero warm allocations), per-entry salted ARX encryption, and per-call-site masked indices (`index ^ _x ^ _salt`). (Stateless zero-allocation ARX cipher and inline MBA constant splitting landed in Wave 9 below.)
- **Progress (Wave 9):** Implemented a stateless zero-allocation 4-round ARX constant cipher in default `Xor` mode (eliminating `_d`/`_ci.._cd` tables), Int64 inline MBA splitting, and stateless decryptor detection in `ProtectedInputGuard`.
- **Where:**
  - [ConstantEncryptionObfuscator.cs:401-528](../Src/Obfy.Core/Obfuscators/Assembly/ConstantEncryptionObfuscator.cs#L401-L528)
  - [DecryptorIl.cs](../Src/Obfy.Core/Utilities/DecryptorIl.cs)

**Current Weakness.**
- `ConstantEncryption` stores all encrypted constants in a `byte[][]` table (`_d`) and runs `BitConverter.To<T>(D(_d[index], _k), 0)`, causing heap allocations on every call (especially severe with AES-256, see [OBF-007](#obf-007--missing-constant-cache-double-encrypted-string-indices-unsafe-cast---00-skip)) and exposing plain constant indices `ldc.i4 0`, `ldc.i4 1`, ... at call sites.

**Hardening Design.**
1. **Stateless zero-allocation primitive cipher:** Replace `byte[]` + `BitConverter` + `Aes.Create()` per-call decryption with a pure arithmetic IL decryptor using a **64-bit Feistel network / XXTEA / Speck / MBA-style permutation** (or `ulong[]` table + in-place register XOR/rotate/multiply) operating purely on `int`/`long` locals — zero heap allocations, ~10ns runtime cost, and works identically on `Default`, `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`.
2. **Inline arithmetic constant encoding option:** For high-frequency constants, emit inline expression splitting (`(a ^ b) + c` / MBA identities from [OBF-032](#obf-032--mixed-boolean-arithmetic-mba--arithmetic-expression-obfuscation)) so no central `_d` table lookup exists at all.
3. **Masked call-site indices:** XOR/affine-encode the index argument (`index ^ _x` or `(index * A + B)`) matching `StringEncryption`, or fold a per-call-site salt parameter into the stateless cipher keystream.

**Verification.**
- Verify 0 bytes heap allocation per call in `Benchmark`/GC allocation tests for `DecryptInt32`/`DecryptInt64`/`DecryptSingle`/`DecryptDouble`.
- Verify all 4 primitive types including `float`/`double` `NaN`, `Infinity`, `-0.0`, `MinValue`/`MaxValue` roundtrip bit-identically.

---

### OBF-020 — Hashed resource names, per-resource keys & encrypted dependency payloads

- **Wave:** Wave 2 · **Priority:** P1 · **Category:** Hardening · **Area:** `ResourceEncryption` / `DependencyEmbedding` · **Status:** Done
- **Progress (Wave 2 Phase 1):** Replaced plaintext `_n` `string[]` in `ResourceEncryption` with salted 64-bit name hashes (`_h`, `HashName`) and per-resource SHA-256-derived keys (`DeriveKey`, synced with `SymbolRenaming` via `ResourceRenameCallbacks`), and encrypted `Obfy.Embedded.*` payloads in `DependencyEmbedding` with salted XOR (`<Embed>.D`) plus transitive `AssemblyRef` traversal.
- **Progress (Wave 7):** Added `DeflateStream` payload compression with bounded 512 MiB decompression guard (`<Embed>.Inflate`), caller-`AssemblyLoadContext` isolation (`OnResolving` / `OnUnloading` via `AssemblyLoadContext.GetLoadContext` with `AppDomain.AssemblyResolve` fallback), and `FrameworkReferences` routing for `DeflateStream`, `CompressionMode`, and `AssemblyLoadContext`.
- **Where:**
  - [ResourceEncryptionObfuscator.cs:211-255](../Src/Obfy.Core/Obfuscators/Assembly/ResourceEncryptionObfuscator.cs#L211-L255) (plaintext `_n` array)
  - [DependencyEmbeddingObfuscator.cs:101-110, 276-404](../Src/Obfy.Core/Obfuscators/Assembly/DependencyEmbeddingObfuscator.cs#L101-L110) (plaintext `Obfy.Embedded.*` DLLs)

**Current Weakness.**
- `ResourceEncryption` stores every encrypted resource's exact plaintext name in `_n` (`string[]`), revealing which resources are encrypted and using one global `_k` for all resources.
- `DependencyEmbedding` stores embedded sibling DLLs verbatim as uncompressed, unencrypted `Obfy.Embedded.{name}.dll` resources — anyone opening the assembly in ILSpy sees every embedded DLL and can extract them directly with zero decryption.

**Hardening Design.**
1. **Hashed resource names & per-resource keys (`ResourceEncryption`):**
   - Replace plaintext `_n` `string[]` with an `ulong[]` / `byte[][]` table of salted SHA-256 (or FNV-1a/SipHash) hashes of resource names (or encrypted manifest resource names when resource names themselves can be scrambled).
   - Derive per-resource keys `K_r = SHA256(masterKey || utf8(resourceName))` so recovering one resource key does not expose others.
2. **Compress + encrypt `Obfy.Embedded.*` payloads (`DependencyEmbedding`):**
   - Compress (`DeflateStream` / `GZipStream`) and encrypt (AES-256 or salted stream cipher keyed via `DecryptorIl`) each embedded assembly payload, and obfuscate/hash the `Obfy.Embedded.` resource names (e.g., `Hash(simpleName)`) so embedded DLLs are not immediately extractable as valid MZ/PE files in decompilers.
   - Zero/clear intermediate decrypted byte buffers where practical, and support loading into the caller's `AssemblyLoadContext` (`AssemblyLoadContext.GetLoadContext(Assembly.GetExecutingAssembly())`) on .NET Core+ rather than relying solely on `AppDomain.AssemblyResolve` + `Assembly.Load(byte[])`.

**Verification.**
- Inspect output resources in ILSpy/PEReader: verify `Obfy.Embedded.*` resources do not start with `MZ` (`0x4D 0x5A`) and `_n` contains no plaintext resource names.
- Verify embedded dependency resolution succeeds inside non-default `AssemblyLoadContext`s as well as default context.

---

### OBF-021 — `OpCodes.Switch` dispatcher, shuffled blocks, MBA/affine state transitions & trap-armed predicates

- **Wave:** Wave 2 · **Priority:** P0 · **Category:** Hardening · **Area:** `ControlFlow` · **Status:** Done
- **Progress (Wave 2 Phase 1):** Replaced `beq` cascades with real `OpCodes.Switch` dispatchers, shuffled physical block order, XOR-delta state transitions (`state ^= delta`) with bogus trap arms, guarded `Code.Leave`/`Leave_S`, and upgraded opaque predicates to non-convergent trap arms with live-variable algebraic predicates (`((v * (v + 1)) & 1) == 0`).
- **Progress (Wave 7):** Added branchless conditional state transitions (`ceq`/`clt`/`cgt` + `neg`/`and`/`xor`) in `ControlFlowFlattener` and EH-internal region flattening (`TryFlattenEhRegions`) inside `try`/`catch`/`finally`/`using` blocks.
- **Where:**
  - [ControlFlowObfuscator.cs:255-282, 434-514](../Src/Obfy.Core/Obfuscators/Assembly/ControlFlowObfuscator.cs#L255-L282)
  - [ControlFlowFlattener.cs:100-170](../Src/Obfy.Core/Utilities/ControlFlowFlattener.cs#L100-L170)

**Current Weakness.**
- Despite the mode name `ControlFlowMode.Switch`, neither `ControlFlowFlattener` nor `FlattenLinearMethod` actually emits `OpCodes.Switch`! Both emit a linear `ldloc state; ldc.i4 X; beq blockHead` cascade (`if/else if` chain) with blocks laid out in **original sequential order** (no block shuffling!) and trivial constant state assignments (`stateVar = nextState`), which ILSpy/de4dot trivially de-flatten in one pass.
- `InsertOpaquePredicates` calls side-effecting/obvious constant properties (`Environment.TickCount`, `ProcessorCount`, `CurrentManagedThreadId`, `GC.MaxGeneration`) in fixed global forms where the false branch merely pops a constant and jumps to the same `target` (`dead = { ldc.i4 X; pop; br target }`) — a converging branch that decompilers/JIT fold as dead!
- Any method with `HasExceptionHandlers` or an existing `OpCodes.Switch` instruction is completely skipped by `ControlFlowFlattener`.

**Hardening Design.**
1. **Real `OpCodes.Switch` dispatcher + shuffled basic blocks:**
   - Map state IDs to dense `0..N-1` indices via an affine/XOR/multiplicative inverse or hash transform (`switch ((state ^ k1) * k2 & mask)` or `(state - offset) % N`), emit `OpCodes.Switch`, and **randomly permute** the physical order of basic blocks in the IL stream.
2. **Dynamic & branchless state transitions:**
   - Update `stateVar` dynamically from its previous value (`stateVar ^= delta` or `stateVar = stateVar * a + b` / MBA expression) rather than literal `ldc.i4 nextState`.
   - For conditional branches (`Cond_Branch`), use branchless arithmetic (`ceq`/`cgt` → `state = fallthrough ^ ((cond) * (target ^ fallthrough))`) where stack types permit, eliminating obvious `if/else` state assignments.
3. **Non-convergent, trap-armed opaque predicates on live locals/args:**
   - Drive predicates from **live integer/object method parameters or locals** (not `Environment.TickCount`) combined with number-theoretic / MBA invariants (e.g., `(x * x + x) & 1 == 0`, `(7 * y * y - 1) != z * z` over `int` or `4x^2 + 4 != ...`).
   - Make the false branch **non-convergent** (`throw new InvalidProgramException()`, corrupt `stateVar`, or jump into a decoy trap block) so static reachability cannot merge both arms into `target`.
4. **Broaden flattening scope (`EH`-internal & `switch` methods):**
   - Flatten basic blocks *inside* non-overlapping `try` / `catch` / `finally` regions (or isolate EH blocks as super-blocks) and support methods containing user `OpCodes.Switch` instructions by mapping switch arms into state assignments.

**Verification.**
- Verify obfuscated IL contains `OpCodes.Switch` and randomized block ordering (`blockIndices` not monotonically increasing).
- Decompile obfuscated output with `ICSharpCode.Decompiler` (ILSpy) in `QT-06`-style tests: confirm original linear control flow and conditional logic do not reconstruct cleanly.
- Test flattening on methods containing `switch` statements and internal `try/catch` blocks.

---

### OBF-022 — Encrypted function-pointer tables, `.ctor` (`newobj`) factories & argument permutation

- **Wave:** Wave 2 · **Priority:** P1 · **Category:** Hardening · **Area:** `ReferenceProxy` · **Status:** Done
- **Progress (Wave 2 Phase 1):** Dispersed proxies across 4 `<RefProxy*>` buckets, moved in-module non-virtual `Default`-profile targets into `.cctor`-shuffled `_ftn` `IntPtr[]` tables masked by `_fm` (keeping external `!inModule` targets as direct `ldftn` for lazy JIT safety), and added `newobj` constructor factories (excluding value types, attributes, exceptions, and `(object, IntPtr)` delegate constructors). (Parameter permutation, unused dummy args, and dispersal into existing internal user types landed in Wave 9 below.)
- **Progress (Wave 9):** Added deterministic argument permutation, dummy `int` arguments, and `.cctor`-safe dispersal into existing internal user types (excluding types with static constructors via `FindStaticConstructor()`).
- **Where:**
  - [ReferenceProxyObfuscator.cs:479-610](../Src/Obfy.Core/Obfuscators/Assembly/ReferenceProxyObfuscator.cs#L479-L610) (`CreateProxy` emits direct `ldftn`/`ldvirtftn` + `calli`)

**Current Weakness.**
Each `<RefProxy>` method is just `ldarg.* ; ldftn TargetMethod ; calli`. Any static analyzer or decompiler immediately reads the `ldftn` operand token in the proxy method body and inlines the target call back to the original method. Also, `newobj` (`.ctor`) calls, delegate/table indirection, and argument signature scrambling are not supported.

**Hardening Design.**
1. **Table-driven / `.cctor`-initialized encrypted function pointers (`Default` profile / non-AOT):**
   - Instead of `ldftn` inline in every proxy method, store runtime function pointers (`IntPtr` / `nint`) or `delegate` slots in a private array initialized in `.cctor` via `RuntimeHelpers.PrepareMethod` / `ldftn` + masked XOR/offset encoding (or `Delegate.CreateDelegate` / field-table dispatch with `AntiTamper` key entanglement from [OBF-016](#obf-016--integrity-bound-encryption-keys-integrity-encryption)), so static inspection of proxy call sites sees `ldsfld table[maskedIdx]; unbox/calli` with no direct `ldftn` token at the proxy method! (Keep direct `ldftn`/`calli` fallback for `NativeAot`/`UnityIl2Cpp`/`BlazorWasm` where dynamic `calli` over runtime-computed function pointers may be disallowed.)
2. **`.ctor` (`newobj`) factory proxies:**
   - Replace `newobj Foo::.ctor(args)` with static factory proxy `static Foo F(args) => new Foo(args)` (with parameter permutation/dummy args) so `newobj` object instantiations are also hidden.
3. **Argument permutation, dummy arguments & proxy dispersal:**
   - Shuffle parameter order in generated proxy signatures, inject unused dummy arguments derived from opaque constants, and disperse proxy methods across multiple random existing internal types (instead of concentrating all proxies in one `Obfy.Runtime.<RefProxy>` type).

**Verification.**
- Inspect proxy call sites in ILSpy: confirm `newobj` and `call` targets are obscured behind permuted arguments, dispersed proxy types, and (on `Default` profile) indirect pointer table slots rather than bare `ldftn` + `calli`.
- Verify `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm` tests continue passing with profile-safe direct/factory proxies.

---

### OBF-023 — Cross-platform anti-debug, `ntdll` checks, profiler/hook detection & stealth RASP responses

- **Wave:** Wave 2 · **Priority:** P1 · **Category:** Hardening · **Area:** `AntiDebug` · **Status:** Done
- **Progress (Wave 2 Phase 1):** Added OS platform gating (`Win32NT` vs `Unix`/`MacOSX`), `ntdll!NtQueryInformationProcess` (`ProcessDebugPort = 7`, `ProcessDebugObjectHandle = 30`, `ProcessDebugFlags = 31`), Linux `/proc/self/status` `TracerPid` parsing (`IsUnixTraced`), `CORECLR_ENABLE_PROFILING`/`COR_ENABLE_PROFILING` checks, and `500ms` `_lastDeepCheck`/`_deepChecked` throttling.
- **Progress (Wave 7):** Added `DOTNET_STARTUP_HOOKS` environment check, guarded 64-bit macOS `libc!sysctl` `P_TRACED` check (`IntPtr.Size == 8`, exact `648`-byte `kinfo_proc` validation, and `_unixProbe = -1` caching on failure), and `AntiDebugStealth` (`_tainted` + delayed `InvalidOperationException` omitting `Environment.Exit`/`FailFast`, plus atomic `Interlocked.CompareExchange`-guarded `<AntiTamper>.CorruptBridge()` key corruption when `AntiTamper` is active).
- **Where:**
  - [AntiDebugObfuscator.cs:114-313](../Src/Obfy.Core/Obfuscators/Assembly/AntiDebugObfuscator.cs#L114-L313)

**Current Weakness.**
- Uses only `Debugger.IsAttached`, `Debugger.IsLogging()`, `kernel32!IsDebuggerPresent`, `kernel32!CheckRemoteDebuggerPresent` (all trivially defeated by ScyllaHide/x64dbg `PEB!BeingDebugged` patching or Harmony hooking), and a dead-code `Environment.TickCount` read whose delta is explicitly ignored (`Tick reads stay as noise` at line 263).
- No Linux/macOS native debugger checks; no CLR profiler / startup hook / Harmony / dnSpy detection; immediate noisy `Environment.Exit(1)` / `FailFast("")` makes the check site trivial to pinpoint via breakpoint on `Exit`/`FailFast`.

**Hardening Design.**
1. **Deeper Windows native checks:**
   - Call `ntdll!NtQueryInformationProcess` for `ProcessDebugPort` (7), `ProcessDebugObjectHandle` (30), and `ProcessDebugFlags` (31) (plus `NtSetInformationThread(GetCurrentThread(), ThreadHideFromDebugger = 0x11)` on startup/watchdog threads so debuggers detach or miss events).
   - Check `CloseHandle` invalid-handle exception under debugger (guarded cleanly) and `OutputDebugString` / hardware breakpoint `DR0..DR3` inspection via `GetThreadContext` on an auxiliary thread.
2. **Cross-platform Linux / macOS checks (`Default` profile):**
   - **Linux:** Read `/proc/self/status` and parse `TracerPid:` != `0` (safe managed `File.ReadLines` / span scan, no `DllNotFoundException`).
   - **macOS:** P/Invoke `libc!sysctl` (`CTL_KERN`, `KERN_PROC`, `KERN_PROC_PID`, `getpid()`) checking `P_TRACED` (`0x00000800`) in `kp_proc.p_flag`.
3. **Managed CLR profiler & instrumentation detection (all profiles):**
   - Inspect `CORECLR_ENABLE_PROFILING`, `COR_ENABLE_PROFILING`, `DOTNET_STARTUP_HOOKS`, `COMPLUS_ProfAPI_ProfilerCompatibilitySetting` via `Environment.GetEnvironmentVariable`, and detect known managed instrumentation/hook patterns (e.g., `HarmonyLib` / `MonoMod` assemblies loaded in `AppDomain.CurrentDomain.GetAssemblies()` when configured).
4. **Real `Stopwatch.GetTimestamp()` timing check + background watchdog:**
   - Measure actual elapsed ticks across sensitive initialization/decryption blocks (using calibrated threshold to avoid VM/CI false positives, e.g. configurable or soft cookie corruption rather than hard crash on GC pause) and spawn a low-overhead background watchdog thread (daemon/background `Thread`) running periodic checks.
5. **Stealth RASP response policies (`AntiDebugSettings.ResponseMode`):**
   - Replace/supplement immediate `Environment.Exit`/`FailFast` with configurable policies: `Terminate` (current), `CorruptKey` (corrupt decryptor state cookie `S_dbg` from [OBF-016](#obf-016--integrity-bound-encryption-keys-integrity-encryption) so execution fails cryptographically downstream), or `DelayedCrash` (schedule delayed crash/corrupted state on a background timer to break causal attribution).

**Verification.**
- Linux container / WSL test confirming `TracerPid != 0` detection triggers under `gdb`/`lldb`/`strace`.
- Windows test confirming `NtQueryInformationProcess` + `CORECLR_ENABLE_PROFILING=1` triggers configured RASP response.
- Verify zero CI false positives under normal high CPU load when using `CorruptKey` / calibrated `Stopwatch` checks.

---

### OBF-024 — Expanded PE header wipe, `dbgcore.dll` coverage & ARM64 stub

- **Wave:** Wave 2 · **Priority:** P1 · **Category:** Hardening · **Area:** `AntiDump` · **Status:** Done
- **Progress (Wave 2 Phase 1):** Expanded `Wipe` to zero `PE\0\0` (`+0`) and COFF `TimeDateStamp`/`PointerToSymbolTable`/`NumberOfSymbols` (`+8/+12/+16`) while preserving EH unwinding and runtime reflection, added `dbgcore.dll` (`GetModuleHandleW`-only) alongside `dbghelp.dll` (`GetModuleHandleW` + `LoadLibraryExW`), added Windows `ARM64` (`mov w0, #0; ret`), and switched to atomic `WriteInt32`/`WriteInt64` + `FlushInstructionCache`.
- **Where:**
  - [AntiDumpObfuscator.cs:258-342, 429-480](../Src/Obfy.Core/Obfuscators/Assembly/AntiDumpObfuscator.cs#L258-L342)

**Current Weakness.**
- `Wipe` only zeroes the 4-byte `MZ` header (`0x00`), `CheckSum`, `ImportDir`, `DebugDir.RVA`, and `IAT`. Dumper tools (ExtremeDumper, MegaDumper, Scylla) reconstruct dumped assemblies by scanning for the `PE\0\0` signature, COFF/Optional header fields, `.text`/section headers, or the `BSJB` CLR metadata header — all of which remain completely intact!
- `NeutralizeDumpers` only patches `dbghelp.dll!MiniDumpWriteDump`, missing Windows 10/11 `dbgcore.dll!MiniDumpWriteDump` (where the actual implementation moved and which `dbghelp` forwards to or which dumpers call directly!) and completely skipping Windows ARM64 (`Architecture.Arm64` returns immediately at line 264).

**Hardening Design.**
1. **Expanded safe PE header wipe:**
   - Safely erase `MZ` (`0x00..0x3B`), `PE\0\0` signature (`e_lfanew`), COFF `NumberOfSections` / `TimeDateStamp` / `SizeOfOptionalHeader`, Optional Header magic/fields, data directories (`Export`, `Import`, `Resource` only if not needed by native resources, `Debug` RVA+Size, `IAT`, `CLR` header signature/offsets *only* when verified safe with lazy runtime reflection/metadata), and section names (`.text`, `.rsrc`, `.reloc`) — while **carefully preserving** `.pdata` / exception unwinding tables (`Exception` directory) and any ranges CLR lazy metadata loading still reads (test on .NET 8/9/10 JIT + reflection + exceptions!).
2. **Patch `dbgcore.dll` alongside `dbghelp.dll`:**
   - Check `GetModuleHandleW("dbgcore.dll")` as well as `"dbghelp.dll"` (using already-loaded check + optional IAT hook on loaded modules rather than unconditionally loading `dbghelp.dll` per [OBF-015](#obf-015--antidecompiler-ctor-check-antidump-proactive-loadcache-bug--protectedinputguard-bypass)).
3. **Windows ARM64 stub:**
   - Support `Architecture.Arm64` (`0x0C` in `Architecture` enum) using ARM64 machine code (`mov w0, #0; ret` = `00 00 80 52 C0 03 5F D6` — 8 bytes), followed by `FlushInstructionCache`.

**Verification.**
- Memory-inspection test reading the in-process PE base via `Marshal.ReadInt32` after `<Module>.cctor`: confirm `MZ`, `PE\0\0`, section names, and `DebugDir` RVA+Size are zeroed while exception throwing (`try/catch`), `typeof(T).GetMethods()`, and resource loading continue working cleanly.
- Verify `dbgcore!MiniDumpWriteDump` returns `0` (`FALSE`) when patched in-process on x64/x86/ARM64.

---

### OBF-025 — In-memory IL integrity hashing, multi-point verification & Authenticode compatibility

- **Wave:** Wave 2 · **Priority:** P1 · **Category:** Hardening · **Area:** `AntiTamper` · **Status:** Done
- **Progress (Wave 2 Phase 1):** Implemented PE `OptionalHeader.CheckSum` and Authenticode `DataDirectory[4]` certificate table + trailer exclusion (with section-end validation and 64-bit overflow guards) in `AssemblyHashComputer` and runtime `<AntiTamper>.Verify`.
- **Progress (Wave 4):** Added opt-in `AntiTamperSettings.VerifyInMemoryIl` (with `AntiTamperMetadata` + `AntiTamperPePostProcessor.PatchInMemoryIlHash`), computing a SHA-256 digest over up to 16 selected method IL bodies (`GetILAsByteArray()`) at runtime and closing `LoadFromStream`/single-file bypasses, prioritizing `EntryPoint`/externally visible methods (avoiding dead-code pinning with `PruneUnusedMetadata`) and falling back to unencrypted runtime helpers when `MethodEncryption` is active.
- **Where:**
  - [AntiTamperObfuscator.cs:137-141, 879-964](../Src/Obfy.Core/Obfuscators/Assembly/AntiTamperObfuscator.cs#L879-L964)
  - [AssemblyHashComputer.cs:56-138](../Src/Obfy.Core/Utilities/AssemblyHashComputer.cs#L56-L138)

**Current Weakness.**
- Whenever `Assembly.Location` is empty (single-file publish, `Assembly.Load(byte[])`, or `AssemblyLoadContext.LoadFromStream` packing) and `GetEntryAssembly() != ExecutingAssembly`, `AntiTamper.Verify` sets `_v = true` and **silently skips verification** — giving attackers a trivial `Assembly.Load(File.ReadAllBytes("tampered.dll"))` loader bypass!
- A single static `bool _v` field (line 137) caches verification permanently; flipping `_v = true` in memory or IL skips all future checks.
- Check runs at most twice (`.cctor` and `EntryPoint`).
- Authenticode signing post-obfuscation breaks the whole-file SHA-256 hash.

**Hardening Design.**
1. **In-memory IL hashing fallback (`GetILAsByteArray()`):**
   - For assemblies loaded via `Assembly.Load(byte[])` or single-file bundles where disk PE access is unavailable, hash a deterministic manifest of critical method bodies (`method.GetMethodBody()?.GetILAsByteArray()`) at obfuscation time (or verify critical methods' IL bytes against a baked SHA-256/HMAC digest), AND add `AntiTamperSettings.AllowInMemoryLoad` (default `true` for compatibility with packed/single-file, `false` to enforce on-disk PE presence or require in-memory IL verification).
2. **Eliminate single `bool _v` & add multi-point checks:**
   - Replace `bool _v` with an integrity-derived token/digest (linked to [OBF-016](#obf-016--integrity-bound-encryption-keys-integrity-encryption)) and inject lightweight verification checks across selected high-value/non-loop user methods (or periodic checks) rather than solely at `.cctor` / `EntryPoint`.
3. **Authenticode exclusion:**
   - In both `AssemblyHashComputer.ComputeIntegrityHash` and emitted `AntiTamper` IL, zero PE `CheckSum` (OptionalHeader `+64`), `DataDirectory[4]` (Certificate Table RVA/Size, 8 bytes), and strip/exclude the trailing Authenticode certificate blob `[certOffset .. certOffset + certSize)` when present.

**Verification.**
- Test loading a patched `AntiTamper`-protected assembly via `Assembly.Load(byte[])` with `AllowInMemoryLoad = false` / in-memory IL hashing: confirm tampering is detected.
- Test Authenticode-style trailer + `DataDirectory[4]` + `CheckSum` modification after `PatchIntegrityHash`: confirm `Verify()` still passes.

---

### OBF-026 — Live-method decompiler-breaking IL constructs

- **Wave:** Wave 2 · **Priority:** P2 · **Category:** Hardening · **Area:** `AntiDecompiler` · **Status:** Done
- **Progress (Wave 3B):** Added verifiable live-method decompiler confusion in `AntiDecompilerObfuscator` (`ExceptionHandlerType.Filter` + `endfilter` + dead `OpCodes.Switch` + irreducible 2-entry loop across top-level and nested types) with `ControlFlowFlattener.TryGetLeadingEhPreambleEnd` preamble compatibility for both switch flattening and opaque predicates.
- **Where:**
  - [AntiDecompilerObfuscator.cs:196-380](../Src/Obfy.Core/Obfuscators/Assembly/AntiDecompilerObfuscator.cs#L196-L380)

**Current Weakness.**
`AntiDecompilerObfuscator` adds `SuppressIldasmAttribute` (ignored by ILSpy/dnSpy/ILDasm), decoy `ConfusedByAttribute`/`DotfuscatorAttribute` markers (harmless to real decompilers), and *unreferenced* junk types whose methods are simple `for` loops never called from live code (trivially deleted by dead-code pruning).

**Hardening Design.**
Replace or supplement dead junk types with **valid ECMA-335 decompiler-hostile IL patterns inside live methods** (guarded to pass `ILVerify` / CoreCLR JIT):
1. **Irreducible control flow (two-entry loops):** Valid ECMA-335 IL where two branches enter a loop at distinct points — verifiable by JIT, unrepresentable as structured `while`/`for` in C# decompilers (forces `goto` spaghetti or decompiler fallback).
2. **`switch` fallthrough into loop headers & unreachable `pop`/`ldc` guards** that remain verifiable (`depthBefore` invariant satisfied).
3. **`filter`/`endfilter` exception blocks** (`ExceptionHandlerType.Filter`) wrapping dummy/unreachable throw triggers in live initialization paths, which confuse C# decompiler control-flow structuring.
4. **`modopt` (`OptionalModifierSig`) method overload disambiguation:** Emit multiple methods sharing the exact same name and parameter types differentiated only by `modopt(RandomInternalType)` — legal in CLR IL and `call` tokens, uncompilable/ambiguous in decompiled C#.

**Compatibility / Risk.**
- Must stay 100% ECMA-335 verifiable (`ILVerify` clean) and safe under `NativeAot` / `UnityIl2Cpp` / `BlazorWasm` (test `filter`/`endfilter` and `modopt` against ILC/IL2CPP/Mono AOT!).

**Verification.**
- Run `ICSharpCode.Decompiler` on protected methods and verify methods fail clean high-level C# structuring or produce degraded `goto`/IL fallback while executing identically under CoreCLR (and `PublishAot`).

---

### OBF-027 — CSPRNG stream cipher, encrypted RVA table, memory scrubbing & lazy per-type decryption

- **Wave:** Wave 2 · **Priority:** P0 · **Category:** Hardening · **Area:** `MethodEncryption` · **Status:** Done
- **Progress (Wave 2E):** Completed v2 CSPRNG 32-byte master key + per-method 64-bit nonce ARX stream cipher (`KeyStreamByte` / `<MethodCrypt>.KeyByte`), encrypted 20-byte RVA/header/size/nonce table, `<AntiTamper>.UnmaskKey()` integrity binding (for unpacked assemblies), `_blob` + local buffer (`table`, `keyBuf`) memory scrubbing (including exception catch handlers) + PE post-processor `MasterKey` clearing, and `MethodImageDecryptor` v2 support (with legacy v1 fallback).
- **Progress (Wave 6):** Added opt-in `ProtectionSettings.LazyMethodEncryption` with per-type contiguous v2 slices decrypted on first use by `<MethodCrypt>.DecryptGroup` (lock-free `_done[groupId]` fast path, `Monitor`-serialized unmasking, `_key` persisted before `_blob[24..56)` scrub, unconditional `finally` table/unpersisted-key scrubbing, per-type `.cctor` + `BeforeFieldInit` clearing, `NoInlining`, call-site / `MethodSpec` / `constrained.` / VM interpreter (`<dm_*>`, `<dc_*>`) instrumentation, eager `<Module>.cctor` decryption for entry type, value types, and reflection-dispatched VM `ResolveMethod` targets, and automatic bulk-decryption fallback with warning for class libraries).
- **Where:**
  - [MethodEncryptionObfuscator.cs:134-477](../Src/Obfy.Core/Obfuscators/Assembly/MethodEncryptionObfuscator.cs#L134-L477)
  - [MethodBodyPeEncryptor.cs:39-43, 152-187](../Src/Obfy.Core/Utilities/MethodBodyPeEncryptor.cs#L39-L43)

**Current Weakness.**
1. **1-byte XOR cipher:** Each method body's IL bytes are XOR'd with a **single repeating byte** (`1..255`), and keys repeat after 255 methods! Known IL epilogues/prologues (`nop`, `ldarg.0`, `ret`) allow instant brute-force of the 1-byte key in 255 tries without even reading the decryptor.
2. **Plaintext RVA/Key metadata table & fixed magic scan:** `_blob` starts with a fixed 16-byte `MethodEncryptionMetadata.Magic` and stores `[RVA, HeaderSize, IlSize, Key]` structs completely unencrypted in the PE image. Any dumper/unpacker scans for `Magic`, reads the plaintext RVA/Key table, and restores every method body statically on disk.
3. **`PAGE_EXECUTE_READWRITE` (`0x40`) + no memory scrubbing:** `DecryptBodies` calls `VirtualProtect(..., 0x40)` per method (slow + trips EDR W^X alerts) and leaves the plaintext `_blob` RVA table intact in memory after decryption.
4. **Eager all-or-nothing decryption:** All methods are decrypted at once during `<Module>.cctor`, so dumping the process immediately after startup captures 100% of plaintext IL.

**Hardening Design.**
1. **CSPRNG / ChaCha20 or AES-CTR stream cipher per method:** Derive a per-method 256-bit keystream (`K_m = KDF(masterKey, rva, ilSize, antiTamperDigest)` — see [OBF-016](#obf-016--integrity-bound-encryption-keys-integrity-encryption)) and XOR IL bytes with a full non-repeating keystream (not 1-byte!).
2. **Encrypt the `_blob` metadata table & remove static magic:**
   - Encrypt the `[RVA, HeaderSize, IlSize, Nonce/Salt]` table inside `_blob` using a key derived from `AntiTamper` + split `.cctor` constants.
   - Locate `_blob` in `MethodBodyPeEncryptor` via `FieldDef` RVA from `ModuleDefMD` rather than scanning the entire PE for a fixed static magic signature (eliminating the static `Magic` fingerprint AND fixing self-obfuscation collision risk).
3. **Batch `VirtualProtect` & scrub `_blob`:** Group adjacent/same-page method RVAs to minimize `VirtualProtect` calls, use `PAGE_READWRITE` (`0x04`) when the `.text` IL section is non-executable (note: IL bytes in Pure IL .NET assemblies sit in `.text` alongside native stubs/IAT in mixed-mode; verify page execution safety — keep `PAGE_EXECUTE_READWRITE` only for pages containing executable code or flush/restore cleanly), and **zero out `_blob`** in memory after decrypting!
4. **Opt-in lazy per-type decryption (`MethodEncryptionSettings.LazyPerType`):** Inject per-type `.cctor` triggers (decrypting only that type's methods on first type initialization and zeroing its table slice) so uninvoked types remain ciphertext in memory until touched.

**Verification.**
- Inspect PE file on disk with `MethodBodyPeEncryptor`: verify no static `Magic` bytes exist, metadata table entries are encrypted, and IL ciphertext exhibits uniform byte entropy.
- Verify `_blob` memory is zeroed after `<Module>.cctor` completes, and lazy per-type mode keeps untouched classes' IL encrypted in memory until invoked.

---

### OBF-028 — Rolling keystream, encrypted VM pools, superoperators & obfuscated member resolvers

- **Wave:** Wave 2 · **Priority:** P0 · **Category:** Hardening · **Area:** `Virtualization` (`Vm.cs`, `VmImporter.cs`, `VmSeed.cs`, `VmEncoder.cs`) · **Status:** Done
- **Progress (Wave 2 Phase 1):** Added IP-dependent rolling keystream (`VmSeed.KeyByte` / `Vm.KeyByte`), masked `_opMap`/`_xorKey`/method-ID dispatch (`_idMask`), exact-size `_localCounts`/`_maxStacks` frames, `VmOp.Switch` support (with stack-underflow guard in `VmEncoder`), and cached `Ldstr` literals (`ConcurrentDictionary`).
- **Progress (Wave 5B):** Completed encrypted VM string & constant pools (`_strPoolBlob` / `_constPoolBlob` / `_poolKey` bound to `<AntiTamper>.UnmaskKey()` with `Volatile` cached `ReadPoolString`), 8 merged superoperators (`LdlocLdcI4Add`, `LdlocIncStloc`, `LdlocLdlocAdd`, `Ldarg0Ldarg1Add`, `LdlocLdcI4Blt`, `LdlocLdlocBlt`, `LdargLdcI4Add`, `LdcI4Stloc`), masked `_opMap`/`_xorKey`/`_poolKey`/`_idMask` RVA initialization, and complexity-prioritized method selection.
- **Where:**
  - [Vm.cs:21-43, 55-120](../Src/Obfy.VmRuntime/Vm.cs#L21-L120)
  - [VmSeed.cs:40-99](../Src/Obfy.Core/Virtualization/VmSeed.cs#L40-L99)
  - [VmImporter.cs:19-62](../Src/Obfy.Core/Virtualization/VmImporter.cs#L19-L62)
  - [VirtualizationObfuscator.cs:130-165](../Src/Obfy.Core/Obfuscators/Assembly/VirtualizationObfuscator.cs#L130-L165)

**Current Weakness.**
1. **Exposed opcode map & static 8-byte XOR key:** `VmImporter.ReplaceCctor` initializes `_opMap` (`byte[256]`) and `_xorKey` (`byte[8]`) as plaintext static arrays in `Vm..cctor` (which is never flattened or obfuscated), and `VmSeed.Apply` XORs the entire bytecode blob with a **repeating 8-byte key** (`i % 8`). Extracting `_opMap` + `_xorKey` from `Vm..cctor` immediately recovers 100% of the virtualized IL!
2. **Plaintext strings & constants inside bytecode:** `VmOp.Ldstr` embeds raw UTF-8 strings directly in `_code` (only XOR'd by the 8-byte `_xorKey`), and `LdcI4`/`LdcI8`/`LdcR4`/`LdcR8` store unencrypted primitives.
3. **Predictable `VmSeed.Compute`:** Derived deterministically from `IncrementalCache.ComputeKey`, instead of CSPRNG + `AntiTamper` integrity secret.
4. **Plaintext member metadata tables & sequential method IDs:** `Vm..cctor` emits direct `ldtoken` tables for every resolved method, field, and type, and stubs pass sequential `0, 1, 2...` method IDs.
5. **Runtime performance & selection issues:** Every `CreateFrame` allocates `new VmValue[256]` + `new VmValue[64]` (~7.7 KB per call!), `ReadUtf8` allocates/decodes on every `Ldstr` with no caching, and `SelectSet` picks the *first* N eligible methods rather than prioritizing complex/sensitive methods.

**Hardening Design.**
1. **Remove plaintext `_opMap`/`_xorKey` + per-method IP-dependent rolling keystream:**
   - Replace the static 8-byte `i % 8` XOR with an **IP-dependent rolling keystream** (`op_enc = op ^ keystream(methodSeed, ip)`) coupled with [OBF-016](#obf-016--integrity-bound-encryption-keys-integrity-encryption) (`AntiTamper`/`AntiDebug` digest).
   - Encode opcode dispatch dynamically via a per-build affine/feistel/arithmetic decode expression or scrambled switch table rather than a clean 1:1 `byte[256] _opMap` array in `.cctor`.
2. **Encrypt VM string & constant pools:** Move `Ldstr` UTF-8 payloads and constant payloads out of inline bytecode into an encrypted constant/string pool decoded lazily (and cached for `Ldstr`).
3. **Superoperators & dead/polymorphic handlers:** Fuse common 2–3 opcode sequences (e.g. `Ldarg+LdcI4+Add`, `Ldloc+LdcI4+Clt+Brtrue`) into per-build synthetic superoperators and inject unreachable/polymorphic handler arms to thwart signature-based devirtualizers.
4. **Obfuscated member-table resolvers & scrambled method IDs:** Replace sequential `0, 1, 2...` method IDs with randomized 32-bit IDs mapped via hash/lookup; mask `ResolveMethod`/`ResolveField`/`ResolveType` index arguments and obfuscate `Vm`'s resolver helpers (now safe to flatten non-`.cctor` helpers or scatter resolvers across types).
5. **Complexity/attribute-prioritized method selection:** Prioritize methods marked with `[Obfuscation(Feature = "virtualization")]` (opt-in priority) and highest cyclomatic complexity / instruction count instead of arbitrary metadata declaration order.
6. **Exact-size / pooled `VmValue` frames + cached `Ldstr`:** Emit per-method `localCount` & `maxStack` metadata in the method header so `CreateFrame` allocates only `localCount`/`maxStack` slots (or uses `[ThreadStatic]`/`ArrayPool` frame stacks), and cache decoded `Ldstr` strings in a `string?[]` pool.

**Verification.**
- Inspect `Vm..cctor` in ILSpy: confirm no 256-byte `_opMap` or 8-byte `_xorKey` static arrays appear, and no plaintext strings exist in `_code`.
- Benchmark recursive/iterative virtualized methods: confirm frame allocation drops from ~7.7 KB/call to exact frame sizes or zero pooled allocations.

---

### OBF-029 — Native packer bootstrap encryption, white-box key derivation & host integrity forwarding

- **Wave:** Wave 2 · **Priority:** P0 · **Category:** Hardening · **Area:** `NativePacker` / `host.c` / `PackedBootstrap` · **Status:** Done
- **Progress (Wave 2E):** Completed v3 `OBP1` 148-byte header, `.text` + `.rsrc` SHA-256 host-binding key derivation authenticating both `host.c` and `BOOTSTRAP`, `.runtimeconfig.json` SHA-256 verification with `FILE_SHARE_READ` TOCTOU lock held across `hostfxr` initialization, `DOTNET_STARTUP_HOOKS` / `DOTNET_ADDITIONAL_DEPS` / profiler / diagnostic-port env stripping and `EnableDiagnostics=0`, `OBFY_FLAG_ANTI_DEBUG` native anti-debug checks (`IsDebuggerPresent`, `CheckRemoteDebuggerPresent`, `NtQueryInformationProcess`, `ThreadHideFromDebugger`), `FILE_SHARE_READ` on self executable, stack-decoded strings (`ObfyPackedRun`, `PackedBootstrap`, `BOOTSTRAP`), and pinned zeroed `PackedBootstrap` payload buffer.
- **Progress (Wave 6):** Encrypted the `BOOTSTRAP` RCDATA resource with AES-256-GCM using HMAC-SHA256 split shares generated at native build time (`host.generated.h` / `build.ps1`), forwarded the verified host binding digest from `host.c` through `PackedBootstrap` (scrubbing both unmanaged payload and digest buffers on every exit path) to `AppContext["Obfy.PackedHostDigest"]`, and enforced `AntiTamper` `VerifyPackedHostDigest` (non-zero 64-char hex) on native win-x64 packed assemblies alongside optional `VerifyInMemoryIl`.
- **Where:**
  - [NativePacker.cs:36-56, 176-231](../Src/Obfy.Core/Utilities/NativePacker.cs#L36-L56)
  - [host.c:28-44, 343-435, 480-573](../Src/Obfy.NativeHost/host.c#L480-L573)
  - [PackedBootstrap.cs:19-89](../Src/Obfy.PackedBootstrap/PackedBootstrap.cs#L19-L89)

**Current Weakness.**
1. **Self-contained key in `OBP1` header:** `NativePacker` splits the AES-256-GCM key into `key_share_a` and `key_share_b` (`key[i] = shareA[i] ^ shareB[i] ^ nonce[i % 12]`) and stores `shareA`, `shareB`, and `nonce` **all right next to each other inside the 116-byte `OBP1` header**! A 5-line Python script unpacks every packed binary statically without executing `Obfy.NativeHost.exe`.
2. **Unobfuscated plaintext `BOOTSTRAP` resource:** `Obfy.PackedBootstrap.dll` is embedded as a plaintext RCDATA resource `"BOOTSTRAP"` inside `Obfy.NativeHost.exe` — trivially extracted and inspected, revealing `ObfyPackedRun` and `MethodImageDecryptor`.
3. **Unauthenticated `.runtimeconfig.json` & env hijacking:** `host.c` loads `{name}.runtimeconfig.json` from disk with zero integrity verification and passes host environment variables unaltered. Setting `DOTNET_STARTUP_HOOKS`, `DOTNET_ADDITIONAL_DEPS`, or editing `.runtimeconfig.json` (`additionalProbingPaths` / `rollForward`) injects arbitrary managed assemblies into the hostfxr runtime before `ObfyPackedRun` even runs!
4. **Zero native anti-debug & plaintext strings in `host.c`:** `host.c` contains plaintext `"Obfy.Runtime.PackedBootstrap, Obfy.PackedBootstrap"`, `"ObfyPackedRun"`, `"BOOTSTRAP"`, and error strings, and performs no native anti-debug (`NtQueryInformationProcess` / `ThreadHideFromDebugger`) before decrypting the payload.
5. **Writable file sharing & unpinned managed `byte[]`:** `host.c:483` opens itself with `FILE_SHARE_READ | FILE_SHARE_WRITE`, and `PackedBootstrap.cs:30` copies the decrypted PE into an **unpinned** managed `byte[]` (which the CLR GC can relocate/copy on the managed heap before `CryptographicOperations.ZeroMemory(bytes)` runs, leaving plaintext MZ/PE copies behind in Gen0/Gen1!), then calls `MethodImageDecryptor.Decrypt(bytes)` decrypting all IL before `LoadFromStream`.
6. **Silent `AntiTamper` bypass when packed:** `PackedBootstrap` deliberately keeps `Assembly.GetEntryAssembly() == null` so `AntiTamper.Verify` skips disk verification, leaving the native stub & overlay unprotected if tampered in ways outside the GCM payload (e.g. modifying `host.c` binary or `BOOTSTRAP`).

**Hardening Design.**
1. **Encrypt, obfuscate, and authenticate `BOOTSTRAP` (`Obfy.PackedBootstrap.dll`):**
   - Run Obfy's own obfuscation passes (`SymbolRenaming`, `ControlFlow`, `StringEncryption`) over `Obfy.PackedBootstrap.dll` during build, encrypt it into the native host / overlay, and verify its SHA-256 hash inside `host.c` before calling `hostfxr`'s `load_bytes`.
2. **White-box / host-bound key derivation (replace `shareA ^ shareB ^ nonce`):**
   - Stop storing raw `shareA` and `shareB` trivially XOR'd in `OBP1`. Derive the AES-256-GCM key in `host.c` via a **key-schedule transform bound to `SHA256(native_code_section || Obfy.PackedBootstrap_hash || per_build_obfuscated_whitebox_tables)`** (so tampering with `host.c`'s code or `BOOTSTRAP` breaks overlay decryption and no 32-byte key sits in plaintext in the header).
3. **Authenticate `.runtimeconfig.json` & sanitize hostile `DOTNET_*` env vars:**
   - Embed/verify a hash (or generate runtimeconfig in-memory / verify its SHA-256 against authenticated `OBP1` header AAD) and clear/block `DOTNET_STARTUP_HOOKS`, `DOTNET_ADDITIONAL_DEPS`, `CORECLR_ENABLE_PROFILING`, `COR_ENABLE_PROFILING` in `host.c` before `hostfxr_initialize_for_runtime_config`.
4. **Native anti-debug & stack-built strings in `host.c`:**
   - Perform native `IsDebuggerPresent` + `NtQueryInformationProcess` (`ProcessDebugPort`, `ProcessDebugObjectHandle`, `ProcessDebugFlags`) + `NtSetInformationThread(ThreadHideFromDebugger)` in `host.c` prior to decrypting the overlay, and construct sensitive strings (`L"BOOTSTRAP"`, `L"Obfy.Runtime.PackedBootstrap..."`, `L"ObfyPackedRun"`) on the stack / XOR-decoded at runtime so `strings.exe` reveals nothing.
5. **Tighten file share & pin managed payload buffers:**
   - Change `CreateFileW` in `host.c:483` from `FILE_SHARE_READ | FILE_SHARE_WRITE` to `FILE_SHARE_READ`.
   - In `PackedBootstrap.cs`, allocate `bytes` via `GC.AllocateUninitializedArray<byte>(length, pinned: true)` (or `GCHandle.Alloc(..., Pinned)`) so the GC never moves/copies the plaintext PE on heap compaction before `CryptographicOperations.ZeroMemory` scrubs it!
6. **Forward host integrity digest & keep `MethodEncryption` alive past `LoadFromStream`:**
   - Pass an integrity state token / host verification digest from `host.c` → `PackedBootstrap` → payload `AntiTamper` cookie (via `AppContext.SetData` or shared state) so `AntiTamper` runs actively in packed apps.
   - Explore runtime/lazy method decryption (`VirtualProtect` / dynamic method / JIT hook [OBF-040](#obf-040--on-demand-jit-hook-icorjitcompilercompilemethod-in-obfynativehost)) instead of stripping all `MethodEncryption` in `MethodImageDecryptor.Decrypt` prior to `LoadFromStream`.

**Verification.**
- Attempt `DOTNET_STARTUP_HOOKS=evil.dll packed.exe`: confirm hook is stripped/ignored and never loads.
- Confirm modifying 1 byte of `BOOTSTRAP`, `.runtimeconfig.json`, or `.text` in `packed.exe` fails decryption/verification cleanly.
- Inspect `strings` on `Obfy.NativeHost.exe`: zero `"ObfyPackedRun"`, `"PackedBootstrap"`, or `"BOOTSTRAP"` literals.

---

### OBF-030 — Managed launcher payload encryption, self-obfuscation & secure memory zeroing

- **Wave:** Wave 2 · **Priority:** P0 · **Category:** Hardening · **Area:** `ManagedLauncherPacker` (`packing.rid: portable`) · **Status:** Done
- **Progress (Wave 2 Phase 1):** Encrypted embedded payload with AES-256-GCM under a randomized per-build resource name (XOR-masked key shares, pinned `plain` buffer zeroed via `CryptographicOperations.ZeroMemory`), added launcher self-obfuscation (`StringEncryption` `Xor` + `ControlFlow` `OpaquePredicate` + `SymbolRenaming` `Hash`), and honored `.NET 8+` payload TFMs (`ResolveLauncherMajor` + framework ref retargeting).
- **Progress (Wave 6):** Added `DeflateStream` payload compression prior to AES-256-GCM encryption (with bounded 512 MiB inflation check and pinned buffers across `raw`/`decrypted`/`plain`/keys), enabled `ConstantEncryption` (`Xor`) + `MetadataRemoval` on the emitted launcher, and relocated `MethodImageDecryptor` out of `Obfy.Runtime` into `Obfy.Launcher` during self-obfuscation so launcher decryption helpers receive full string, constant, control-flow, and symbol hardening.
- **Where:**
  - [ManagedLauncherPacker.cs:22, 43-73, 343-399](../Src/Obfy.Core/Utilities/ManagedLauncherPacker.cs#L43-L73)
  - [PackingApplicator.cs](../Src/Obfy.Core/Utilities/PackingApplicator.cs)

**Current Weakness.**
1. **Unencrypted `"packed.dll"` resource:** `ManagedLauncherPacker` embeds the raw obfuscated assembly verbatim as `"packed.dll"` (no compression, no AES-GCM encryption). Anyone can extract `"packed.dll"` with `ilspycmd` or a 3-line PowerShell script.
2. **Unobfuscated `{name}.launcher.exe`:** The generated launcher (`PackedHost` + `MethodImageDecryptor`) is compiled with Roslyn and emitted completely **unobfuscated** — exposing `PackedHost`, `"packed.dll"`, `MethodImageDecryptor.Decrypt`, and `alc.LoadFromStream` in plain readable C#.
3. **Plaintext `bytes` never zeroed & raw payload left on disk:** `var bytes = payload.ToArray();` is never pinned or zeroed after `alc.LoadFromStream`, and `ManagedLauncherPacker` leaves the original unpacked payload `.dll`/`.exe` sitting right next to `{name}.launcher.exe` (documenting `The original obfuscated assembly is left in place` while `PackingApplicator` / callers may leave it exposed).
4. **TFM mismatch floor:** `ResolveLauncherMajor` (lines 388–400) floors at `(uint)Environment.Version.Major` (the Obfy build host's .NET version, e.g. `.NET 10`), forcing a `.NET 8` payload to require `.NET 10` on end-user machines when built with a .NET 10 Obfy CLI!

**Hardening Design.**
1. **Compress + AES-256-GCM encrypt `"packed.dll"`:** Encrypt the payload (after `GZip`/`Deflate`) with AES-256-GCM using a per-build key reconstructed via obfuscated code inside `PackedHost` (and obfuscate the resource name instead of `"packed.dll"`).
2. **Self-obfuscate `{name}.launcher.exe`:** Run Obfy's portable assembly passes (`SymbolRenaming`, `ControlFlow`, `StringEncryption`, `ConstantEncryption`, `MetadataRemoval`) on the emitted launcher assembly in-memory before writing `{name}.launcher.exe` (preserving `EntryPoint` and `[STAThread]` attribute on `Main` if forwarded or inspecting payload).
3. **Pin & zero payload bytes + optional replace/clean mode:** Use `GC.AllocateUninitializedArray<byte>(..., pinned: true)` + `try/finally { CryptographicOperations.ZeroMemory(bytes); }` inside `PackedHost.Main`, and review `PackingApplicator` so portable mode optionally replaces or moves/cleans the raw payload when generating a standalone launcher+payload bundle.
4. **Respect payload TFM:** Compile `PackedHost` against the payload's own target framework / reference assemblies (or emit `net8.0`-compatible IL without bumping `.runtimeconfig.json` up to Obfy's host `.NET` major version unless needed).

**Verification.**
- Inspect `{name}.launcher.exe` in ILSpy: confirm no `"packed.dll"` resource or readable `PackedHost`/`MethodImageDecryptor` types appear.
- Test packing a `net8.0` assembly from a `.NET 10` Obfy host: verify `.runtimeconfig.json` targets `net8.0` (`8.0.0`).

---

### OBF-031 — `GenericParam` & `EntryPoint` renaming, internal virtual renaming & metadata granularity

- **Wave:** Wave 2 · **Priority:** P1 · **Category:** Hardening · **Area:** `SymbolRenaming` / `MetadataRemoval` · **Status:** Done
- **Progress (Wave 2D):** Added `GenericParam` renaming (with existing-symbol reservation and consistent inherited nested generic parameter names), granular XAML member/event-handler preservation, and 6 extra removable attributes (`AsyncIteratorStateMachineAttribute`, `TupleElementNamesAttribute`, `DebuggerDisplayAttribute`, `DebuggerBrowsableAttribute`, `DebuggerTypeProxyAttribute`, `DebuggerVisualizerAttribute`).
- **Progress (Wave 3A):** Added opt-in `MetadataSettings.StripAssemblyMetadata` stripping 8 identifying assembly informational/build attributes while keeping `AssemblyVersion`/`AssemblyFileVersion` and honoring `Exclusions.Attributes`.
- **Progress (Wave 4):** Added opt-in `SymbolRenamingSettings.RenameEntryPoint` and `SymbolRenamingSettings.RenameInternalVirtuals` (`VirtualSlotGraph` synchronizing internal virtual/interface families across single modules and closed sets, handling collapsed generic base/interface overloads, `ReuseSlot` private-ancestor skipping, explicit `MethodImpl` collisions, and `OverloadInduction`), plus `MetadataSettings.StripNullabilityAttributes`.
- **Where:**
  - [SymbolRenamingObfuscator.cs:1739-1740, 1767-1768, 1807](../Src/Obfy.Core/Obfuscators/Assembly/SymbolRenamingObfuscator.cs#L1739-L1768)
  - [MetadataRemovalObfuscator.cs:120-131](../Src/Obfy.Core/Obfuscators/Assembly/MetadataRemovalObfuscator.cs#L120-L131)
  - [ObfySettings.cs:734-757](../Src/Obfy.Core/Models/ObfySettings.cs#L734-L757)

**Current Weakness.**
1. **`GenericParam` names preserved:** Type and method generic parameters (`T`, `TKey`, `TValue`, `TStateMachine`) are never renamed, leaking domain semantics across every generic class and method.
2. **`EntryPoint` type and `Main` method never renamed:** Lines 1739–1740 and 1767–1768 unconditionally skip `EntryPoint` and `EntryPoint.DeclaringType` even though the CLR resolves the entry point strictly by metadata token (`CorHeader.EntryPointToken`), NOT by name `"Main"` / `"Program"`!
3. **Internal closed-set `virtual` / interface methods never renamed:** `TakesPartInVirtualDispatch` (`method.IsVirtual`) skips every `virtual`/interface method, even when both the interface/base and all implementations are `internal` (or closed-set) and not serialized/reflected!
4. **Over-broad XAML skip & enum literals:** `ShouldSkipType` (lines 1649–1653) skips the *entire* XAML-referenced type (including all `private` methods and `private` fields) instead of only public properties/events/named `x:Name` fields; enum field literals (`field.IsLiteral`) in `internal` enums are never optionally renamed (when `Enum.ToString()`/`Parse()` is unused).
5. **Coarse `MetadataSettings`:** `RemoveAttributes` bundles safe compiler noise (`CompilerGenerated`, `Debugger*`) with runtime-sensitive NRT attributes (`NullableAttribute`, `NullableContextAttribute`) while omitting `StripAssemblyMetadata` (`AssemblyCompanyAttribute`, `AssemblyProductAttribute`, `AssemblyCopyrightAttribute`, `AssemblyInformationalVersionAttribute`).

**Hardening Design.**
- **Rename `GenericParam` names** (`type.GenericParameters`, `method.GenericParameters`) when `RenameTypes`/`RenameMethods` (and not excluded by `PreservePublicApi` if desired, or configurable).
- **Allow renaming `EntryPoint` type & method** in assembly mode when `PreservePublicApi == false` (since PE `EntryPointToken` binds by RID/token, not `"Main"`).
- **Consistent internal/closed-set virtual hierarchy renaming:** Build a virtual-slot equivalence graph (union-find over `BaseType` overrides and `Interfaces` implementations inside the module/closed set); if **all** classes/interfaces in a connected slot group are internal/non-public (and non-excluded, not overriding an external BCL base/interface), rename the entire slot group to a single shared obfuscated name!
- **Narrow XAML preservation:** For XAML-bindable/referenced types, keep the type name and public bindable properties/events/`x:Name` fields (or `ICommand` properties), while still renaming `private` methods and `private` fields!
- **Opt-in `RenameEnumLiterals`** (default `false`) for non-public enums when safe.
- **Granular `MetadataSettings`:** Add `StripNullabilityAttributes` (default `false`) and `StripAssemblyMetadata` (default `false`, `true` opt-in for maximum stripping) separated from `RemoveAttributes`.

**Verification.**
- Rename a console app's `Program` and `Main` via `EntryPoint` token: verify executable runs normally.
- Rename an `internal interface IWorker { void Work(); }` + 2 implementing classes + callers: verify interface dispatch works cleanly.
- Test XAML ViewModel with `private void SecretHelper()` and `private int _secret`: confirm `SecretHelper` and `_secret` are renamed while `public string Title` stays intact for binding.

---

## Wave 3 — Strategic New Obfuscation Methods

### Profile Compatibility Summary Matrix (Wave 3)

| ID | Technique | Default (CoreCLR/Framework) | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` | Source Mode |
|----|-----------|:-:|:-:|:-:|:-:|:-:|
| [OBF-032](#obf-032--mixed-boolean-arithmetic-mba--arithmetic-expression-obfuscation) | Mixed Boolean-Arithmetic (MBA) | ✅ | ✅ | ✅ | ✅ | ✅ (via [OBF-045](#obf-045--source-parity--hardening-suite)) |
| [OBF-033](#obf-033--reflection-free-delegate-dispatch-vm) | Delegate-Dispatch VM | ✅ | ✅ | ✅ | ✅ | ❌ |
| [OBF-034](#obf-034--distributed-stack-allocated-inline-strings-stackalloc-char) | `stackalloc char[]` Inline Strings | ✅ | ✅ | ✅ | ✅ | ✅ |
| [OBF-035](#obf-035--noinlining-method-outlining--encoded-call-trampolines) | Method Outlining & Trampolines | ✅ | ✅ | ✅ | ✅ | ⚠️ Future |
| [OBF-036](#obf-036--overload-induction-renaming) | Overload Induction Renaming | ✅ | ✅ | ✅ | ✅ | ❌ (IL-only) |
| [OBF-037](#obf-037--native-webcil-wasm-container-support--automatic-unityblazor-exclusions--linkxml) | Webcil + Unity/Blazor `link.xml` | ➖ | ➖ | ✅ (`link.xml`) | ✅ (Webcil) | ❌ |
| [OBF-038](#obf-038--polymorphic-approach-b-vm--expanded-isa-eh-switch-generics-byrefstructs) | Approach-B VM + Expanded ISA | ✅ | ✅ (with OBF-033) | ✅ (with OBF-033) | ✅ (with OBF-033) | ❌ |
| [OBF-039](#obf-039--full-xaml--baml-resource-rewriting-wpf--winui--maui) | Full XAML / BAML Rewriting | ✅ (WPF/MAUI/WinUI) | ⚠️ | ❌ | ❌ | ❌ |
| [OBF-040](#obf-040--on-demand-jit-hook-icorjitcompilercompilemethod-in-obfynativehost) | On-Demand JIT Hook (`compileMethod`) | ✅ (Windows x64) | ❌ | ❌ | ❌ | ❌ |
| [OBF-041](#obf-041--pre-jit-native-offloading--multi-rid-linux-x64-osx-arm64-win-arm64--self-contained-nativehost) | Pre-JIT Offload + Multi-RID Host | ✅ | ❌ | ❌ | ❌ | ❌ |
| [OBF-042](#obf-042--unmanagedstring-sbyte-rva--opt-in-pecli-metadata-stream-hardening) | `UnmanagedString` + PE Hardening | ✅ (opt-in) | ❌ | ❌ | ❌ | ❌ |
| [OBF-043](#obf-043--steganographic--tamper-resistant-watermarking) | Steganographic Watermarking | ✅ | ✅ | ✅ | ✅ | ⚠️ Partial |
| [OBF-044](#obf-044--paramdef-name-stripping--reachability-based-dead-code-metadata-pruning) | `ParamDef` Strip & Dead Pruning | ✅ | ✅ | ✅ | ✅ | ❌ |
| [OBF-045](#obf-045--source-parity--hardening-suite) | Source Parity & Hardening Suite | ➖ | ➖ | ➖ | ➖ | ✅ |

---

### OBF-032 — Mixed Boolean-Arithmetic (MBA) & arithmetic expression obfuscation

- **Wave:** Wave 3 · **Priority:** P1 · **Category:** New Technique · **Area:** IL / AOT · **Status:** Done
- **Progress (Wave 3A):** Implemented verifiable Int32 MBA binary expressions (`Add`, `Sub`, `Xor`, `Or`, `And`) and runtime-opaque inline MBA constants (`ConstantEncryptionSettings.EnableMbaExpressions`) across all 4 runtime profiles (`Default`, `NativeAot`, `UnityIl2Cpp`, `BlazorWasm`).
- **Threat Addressed:** Decompilation readability, constant/comparison recovery, and static/symbolic analysis of business logic, license checks, and control-flow dispatcher state transitions.
- **Architecture Fit:** Pure IL-to-IL pass (new `ArithmeticObfuscator` at priority ~28, or integrated into `ControlFlow` / `ConstantEncryption`). Zero reflection, zero P/Invoke, zero `unsafe` code, zero heap allocations. Works inside AOT compilers (`ILC`, `IL2CPP`, Mono WASM) as pure bitwise/integer math and pairs directly with [OBF-021](#obf-021--opcodesswitch-dispatcher-shuffled-blocks-mbaaffine-state-transitions--trap-armed-predicates) (state transitions) and [OBF-019](#obf-019--stateless-zero-allocation-primitive-cipher--masked-call-site-indices) (constant decoding).
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ Full | ✅ Full | ✅ Full | ✅ Full |

- **Implementation Sketch:**
  - Rewrite `add`, `sub`, `xor`, `and`, `or`, `neg`, and integer constants (`ldc.i4`/`ldc.i8`) using linear MBA identities (e.g., `x + y -> (x ^ y) + 2 * (x & y)`, `x ^ y -> (x | y) - (x & y)`, `~x -> -x - 1`) and modular affine encodings (`x' = a * x + b mod 2^32` with `gcd(a, 2^32) == 1`) with configurable depth/intensity (`1..3` rounds) and a stack-safe local spill slot when operands aren't simple stack values.
  - Guard against `checked` overflow arithmetic opcodes (`add.ovf`, `sub.ovf`, `mul.ovf`) so overflow-throwing semantics are never silently altered.
  - Compose with `ControlFlow` state transitions (`state = MBA(state, key)`) and opaque predicates (`(x ^ y) + 2*(x & y) == x + y`).
- **Risk & Effort:** **Low Risk / Medium Effort.** Must carefully preserve `add.ovf`/`sub.ovf` and `Int32` vs `Int64` sign extension (`conv.i8`/`conv.u8`). Notice JIT/LLVM optimizers may simplify trivial 1-round MBAs; mitigate via multi-round non-linear/polynomial MBAs and live parameter inputs.
- **Verification:** Property-based fuzz test (all boundary values `0`, `-1`, `int.MinValue`, `int.MaxValue`, random pairs) asserting identical outputs, plus decompiler test confirming ILSpy renders bloated bitwise expressions instead of clear `+`/`^`/comparisons.

---

### OBF-033 — Reflection-free delegate-dispatch VM

- **Wave:** Wave 3 · **Priority:** P1 · **Category:** New Technique · **Area:** AOT / Unity / Blazor · **Status:** Done
- **Progress (Wave 3B):** Implemented reflection-free static IL dispatchers (`VmStaticDispatchRules`, `VmImporter` `<dm_*>`/`<dc_*>`/`<dfr_*>`/`<dfw_*>`/`<da_*>`/`<di_*>`/`<dk_*>`/`<db_*>`/`<du_*>` helpers, and `RuntimeProfileGating.AllowsManagedVm`) unlocking `Virtualization` across `Default`, `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm` with zero dynamic reflection calls on restricted profiles.
- **Threat Addressed:** `RuntimeProfileGating` currently disables `Virtualization` completely on `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm` because `Obfy.VmRuntime` calls `MethodBase.Invoke`, `FieldInfo.GetValue`/`SetValue`, `Array.CreateInstance`, and `Activator.CreateInstance` — leaving AOT/Unity/WASM apps with zero code virtualization.
- **Architecture Fit:** Add a `VmDispatchMode` (or automatic selection when `RuntimeProfile != Default`) in `VirtualizationObfuscator` / `VmImporter`: instead of reflection-based `_methods[i].Invoke(...)` and `_fields[i].GetValue(...)`, `VmImporter` generates **ahead-of-time typed static trampoline delegates/switch dispatchers** inside the target assembly for every distinct method signature, field access, `newobj`, and `newarr`/`box`/`unbox` referenced by the virtualized bytecode!
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ Full | ✅ Full | ✅ Full | ✅ Full |

- **Implementation Sketch:**
  - During `VirtualizationObfuscator`, for each unique referenced target `IMethod` (excluding open generics), emit a static adapter `object Wrap_k(VmValue[] args)` (or typed switch arm) using direct `call` / `callvirt` / `newobj` instructions in IL (so `ILC` / `IL2CPP` / `ILLink` sees static call edges and preserves trimming reachability without `rd.xml` or reflection!).
  - Same for `Ldfld`/`Stfld`/`Ldsfld`/`Stsfld` and `Newarr`/`Box`/`UnboxAny`/`Castclass`/`Isinst`: emit compile-time IL adapter helpers keyed by table index.
  - Eliminate `System.Reflection` and `MethodBase.Invoke` dependencies from the AOT VM interpreter runtime.
  - Update `RuntimeProfileGating.AllowsManagedVm` to allow delegate-dispatch virtualization across `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`.
- **Risk & Effort:** **Medium Risk / High Effort.** Requires careful handling of value-type boxing/unboxing at trampoline boundaries, `NativeAot` trimming (`ILLink`) static call preservation (which direct IL `call`/`newobj` in adapters naturally satisfies!), and keeping generated adapter count compact by sharing/grouping dispatch switches.
- **Verification:** Run `NativeAotTests` (`PublishAot` native binary), `BlazorWasm` test, and `UnityIl2Cpp` stub test with `Virtualization.Enabled = true` and verify end-to-end execution.

---

### OBF-034 — Distributed stack-allocated inline strings (`stackalloc char[]`)

- **Wave:** Wave 3 · **Priority:** P1 · **Category:** New Technique · **Area:** IL / AOT · **Status:** Done
- **Progress (Wave 3A):** Implemented distributed inline `char[]` string decoding (`StringEncryptionSettings.InlineStrings`) across all 4 profiles with per-site keystream decoding and zero central string table or `Aes` dependencies.
- **Threat Addressed:** Centralized `_s` string tables and `Aes.Create()` runtime helpers create a single dumpable choke point, add noticeable startup/WASM size bloat (`System.Security.Cryptography.Aes` pulls large crypto code in Blazor WASM), and are easy to batch-decrypt statically.
- **Architecture Fit:** Alternative `StringEncryptionAlgorithm` mode (e.g., `StackInline` or `InlineStackAlloc`) in `StringEncryptionObfuscator` (and `SourceStringEncryptor`) that emits **distributed, per-string inline decoding** at the call site or into small per-string/per-type helpers with zero central table and zero crypto API dependencies.
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ Full | ✅ Full | ✅ Full | ✅ Full |

- **Implementation Sketch:**
  - For eligible strings (e.g., up to 256 chars, non-`.cctor` or verifiable IL), allocate a `char` buffer via `localloc` (`stackalloc char[N]` via safe `Span<char>` or `string.Create(N, state, ...)` on `.NET Core 2.1+` / safe `char[]` local on `netstandard2.0` so `unsafe` / unverifiable `localloc` is never required when `AllowUnsafeBlocks` isn't desired!).
  - Encode characters using per-site affine/XOR/Feistel arithmetic expressions (`c[i] = (char)(((encoded[i] ^ k1) + k2) & 0xFFFF)` rolled with index `i`) and materialize `new string(charSpan)` / `string.Create`.
  - Mix with `StringEncryption` modes so short/hot/AOT strings can use `StackInline` while large/resource strings use salted cipher tables.
- **Risk & Effort:** **Low Risk / Medium Effort.** Note IL size inflation for very long strings (cap inline length at e.g. `MaxInlineLength = 128`, falling back to salted table cipher for larger blobs). Avoid raw `localloc` pointers in `BlazorWasm`/`PartialTrust` by preferring `Span<char>` + `stackalloc` (if verifiable `MemoryMarshal` / `new string(ReadOnlySpan<char>)`) or `string.Create` / pooled `char[]`.
- **Verification:** Verify output compiles/runs on `Default`, `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm` with zero occurrences of the plaintext string in PE `#US` heap or `strings.exe`, and zero `Aes` references added.

---

### OBF-035 — `[NoInlining]` method outlining & encoded call trampolines

- **Wave:** Wave 3 · **Priority:** P1 · **Category:** New Technique · **Area:** IL / AOT · **Status:** Done
- **Progress (Wave 3D):** Implemented `ControlFlowSettings.OutlineMethods` in `ControlFlowObfuscator`, extracting zero-stack-depth slices into `private static` `[NoInlining]` helpers with CSPRNG XOR-encoded `Int32` arguments, `ByRef` writes for mutated locals, and safety guards for `base.VirtualMethod()` calls, stack-sensitive calls/constructors (`StackTrace`/`StackFrame`), and `ref struct` storage types across all 4 runtime profiles.
- **Threat Addressed:** Even after `ControlFlow`, `ConstantEncryption`, and `MBA` obfuscation, JIT/ILC/LLVM optimizing compilers can inline small helpers and fold away wrappers; conversely, exposing an entire algorithm in one large method makes human reverse engineering and symbolic analysis straightforward.
- **Architecture Fit:** Post-encryption, pre-`ControlFlow`/`SymbolRenaming` IL pass (`MethodOutliningObfuscator` at priority ~27): extract coherent zero-stack-depth slices or sensitive constants/expressions into `[MethodImpl(MethodImplOptions.NoInlining)]` helper methods distributed across types, optionally chaining through encoded state-passing trampolines.
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ Full | ✅ Full | ✅ Full | ✅ Full |

- **Implementation Sketch:**
  - Identify stack-balanced instruction sequences (similar to `ControlFlowFlattener`'s `depthBefore == 0` blocks, without `leave`/EH cross-jumps or `ref struct` locals that break method signatures).
  - Promote live read/written locals in the extracted slice to explicit method parameters (`byref` `ref T` for mutated locals, value parameters for read-only locals) on a synthetic `static` `[NoInlining]` method placed in another existing internal type or scattered helper class.
  - Pass an extra obfuscated dummy/cookie parameter (`cookie` checked/folded via [OBF-032](#obf-032--mixed-boolean-arithmetic-mba--arithmetic-expression-obfuscation) MBA) so extracted helpers resist trivial dead-arg elimination and cannot be inlined by ILC/LLVM/RyuJIT.
- **Risk & Effort:** **Medium Risk / Medium Effort.** Must carefully check ECMA-335 `byref` rules (no `ref` to fields/locals across `await`/yield state machines, no `stackalloc` / `TypedReference`, verify `this` parameter access, skip generic open params unless forwarded cleanly).
- **Verification:** Verify extracted slices retain exact semantics across locals/branches, `[NoInlining]` flag is set (`MethodImplAttributes.NoInlining`), and `NativeAot` (`PublishAot`) executes cleanly without inlining the outlined helper.

---

### OBF-036 — Overload induction renaming

- **Wave:** Wave 3 · **Priority:** P1 · **Category:** New Technique · **Area:** IL (`SymbolRenaming`) · **Status:** Done
- **Progress (Wave 3A):** Implemented signature-scoped Overload Induction renaming (`SymbolRenamingSettings.OverloadInduction`) across both single-module and closed-set pipelines.
- **Threat Addressed:** Currently `NameGenerator._used` enforces **global** uniqueness across the entire assembly (`_used.Add(candidate)`), meaning every single method, field, and property gets a distinct name. An attacker knows each obfuscated name uniquely identifies a single member, aiding cross-referencing and call-graph tracking.
- **Architecture Fit:** Enhancement to `SymbolRenamingObfuscator` + `NameGenerator` (`NamingScope` / `UseOverloadInduction` setting). Because the CLR distinguishes methods by `(Name, MethodSig)` (and fields/properties by `(Name, TypeSig)` in IL metadata!), unrelated members with different signatures in the same type — and members across different types — can intentionally **reuse the exact same obfuscated name**!
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ Full | ✅ Full | ✅ Full | ✅ Full |

- **Implementation Sketch:**
  - Replace global `NameGenerator._used` collision suppression with **scope-keyed uniqueness sets**:
    - Types: unique per `(Namespace)` (ignoring existing unrenamed types).
    - Methods: unique per `(DeclaringType, NormalizedMethodSignature)` — allowing `void a()`, `int a(int)`, `string a(bool, int)` in the same class AND `a()` in every other class!
    - Fields/Properties/Events: unique per `(DeclaringType, FieldType/PropertySig)` in IL metadata (note: `CLS` / C# prohibits fields differing only by type, though CLR metadata permits it; add an option `ClSCompliantOverloads` vs `AggressiveOverloads` depending on whether decompiler confusion or C# source compatibility is desired, and verify `NativeAot`/`IL2CPP` compatibility — `IL2CPP` maps C# signatures to mangled C++ names safely when `MethodSig` differs, while same-name fields with different types can collide in `IL2CPP`'s C++ struct member generation, so restrict field overload induction to distinct types/classes on `UnityIl2Cpp`!).
  - Update `SymbolMap` keys (`MethodSymbolKey`, etc.) which already include signature to remain unambiguous in reports/UI!
- **Risk & Effort:** **Low-Medium Risk / Medium Effort.** Watch for `DefaultMemberAttribute` on indexers, `virtual`/`override` slot signatures (always keep distinct from unrenamed base/interface slots), and `UnityIl2Cpp` field-name C++ codegen collisions (keep fields unique per type on `UnityIl2Cpp`, induce overloads only on methods with distinct signatures).
- **Verification:** Run `SymbolRenaming` with overload induction on multi-class libraries + `PublishAot` + `BlazorWasm`: verify distinct-signature methods share identical names (`a`, `b`), pass `ILVerify`, and execute cleanly.

---

### OBF-037 — Native Webcil (`.wasm`) container support + automatic Unity/Blazor exclusions & `link.xml`

- **Wave:** Wave 3 · **Priority:** P1 · **Category:** New Technique · **Area:** AOT / Blazor / Unity · **Status:** Done
- **Progress (Wave 5A):** Implemented pure-C# Webcil v0/v1 `.wasm` unwrap/rewrap (`WebcilContainer`, active & passive data segments, memory growth & imported-global-aware `webcilSize` global patching, overflow/LEB128 validation), automatic `BlazorWasm` profile gating for `.wasm` targets across single-file and closed-set pipelines (and clean rejection in `MergeAndObfuscateAsync`), scoped Unity/Blazor rename-only exclusions (`PlatformExclusions` + `SymbolRenamingObfuscator` so component/lifecycle method bodies stay fully protected), and post-rename Unity `link.xml` generation (`UnityLinkXmlGenerator`).
- **Threat Addressed:**
  - Modern .NET 8/9/10 Blazor WebAssembly publishes `_framework/*.wasm` assemblies packaged inside **Webcil** containers (`.wasm` wrapping CLI metadata instead of PE `MZ` headers), which `ModuleDefMD.Load` cannot load directly today.
  - Unity IL2CPP stripping (`UnityLinker`) and .NET trimming (`ILLink`) aggressively strip reflection targets (such as `Obfy.Runtime.Vm` or reflection-accessed types) unless preserved via `link.xml` / `[DynamicDependency]` / `TrimmerRootDescriptor.xml`.
- **Architecture Fit:**
  - **Webcil codec** in `AssemblyProcessor` (or `WebcilContainer` utility): unwrap Webcil-wrapped `.wasm` → standard PE/CLI bytes for dnlib processing, then re-wrap the obfuscated CLI tables/IL back into valid Webcil `.wasm` (updating Webcil section headers, sizes, and Blazor `blazor.boot.json` integrity hashes when publishing).
  - **Platform auto-exclusions & linker descriptor emitter** (`PlatformExclusions.cs` + `LinkerDescriptorGenerator`): automatically exclude Unity engine callbacks (`Awake`, `Start`, `Update`, `FixedUpdate`, `OnEnable`, `OnDestroy`, `SerializeField`-marked fields, `MonoBehaviour`/`ScriptableObject` subclasses) and Blazor `[Inject]`, `[Parameter]`, `[CascadingParameter]`, `[JSInvokable]` members, and optionally emit Unity `link.xml` / `ILLink.Descriptors.xml` preserving any injected runtime helpers that use reflection.
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ➖ N/A | ✅ (`ILLink.Descriptors.xml`) | ✅ (`link.xml` + Unity callbacks) | ✅ (Webcil + `[JSInvokable]`/`[Parameter]`) |

- **Implementation Sketch:**
  - Implement Webcil header reader/writer matching dotnet runtime's `WebcilHeader` (`"WbIL"` magic, version, COFF sections mapping `.text`/`.rsrc`/CLI metadata RVA offsets) or leverage `System.Reflection.PortableExecutable`/minimal binary packer, plus optional `blazor.boot.json` SHA-256 manifest re-hasher.
  - Expand [PlatformExclusions.cs](../Src/Obfy.Core/Utilities/PlatformExclusions.cs) with Unity `MonoBehaviour` magic method names and Blazor component/JSInterop attribute rules, surfaced cleanly in `RuntimeProfileGating` / `ObfySettings`.
- **Risk & Effort:** **Medium Risk / Medium-High Effort.** Webcil format spec is small and stable (`WbIL` v0/v1), but updating `blazor.boot.json` / compressed `.br`/`.gz` `_framework` assets needs careful integration testing against `dotnet publish` Blazor WASM output.
- **Verification:** End-to-end `dotnet publish` of a .NET 8/9/10 Blazor WebAssembly app producing `.wasm` Webcil files → obfuscate `_framework` → re-verify Webcil structure and run/load in Playwright/WASM host; Unity stub test verifying `MonoBehaviour` magic methods & `[SerializeField]` fields stay intact and valid `link.xml` emits.

---

### OBF-038 — Polymorphic Approach-B VM + expanded ISA (EH, `switch`, generics, `byref`/structs)

- **Wave:** Wave 3 · **Priority:** P1 · **Category:** New Technique · **Area:** VM (`Obfy.VmRuntime`, `VmEncoder`, `VmImporter`) · **Status:** Done
- **Progress (Wave 5B):** Completed managed EH (`catch`/`finally`/`fault`/`using`/`rethrow`, nested `finally`/abort unwinding, and `CallVm` cross-frame unwind), `OpCodes.Switch`, encrypted VM pools, and 8 superoperators across both `Default` and reflection-free AOT/Unity/Blazor profiles; remaining: polymorphic Approach-B per-build handler mutation and generics/`byref`/custom structs.
- **Progress (Wave 8):** Completed polymorphic Approach-B dispatch mutation (`VmSeed.CreateHandlerPermutation` seeded bijection + 12 `Fault("invalid opcode")` decoy trap blocks in `VmImporter.MutateInterpreterDispatch`), closed generic calls/types/fields (`VmStaticDispatchRules` type/method parameter substitution + `VmEncoder.IsVirtualInstance` `TypeSpec` handling), and full `byref`/`out` + custom `struct` value-copy semantics (`Ldloca`, `Ldarga`, `Ldind.*`, `Stind.*`, `Initobj`, `Ldobj`, `Stobj`, `CallvirtConstrained`, `WriteByRefStub`, `EmitInvokeHelper`/`EmitNewobjHelper`/`EmitWriteFieldHelper` `finally` write-backs, `VmCell.SlotKind` unsigned preservation, and `RuntimeHelpers.GetObjectValue` struct cloning) across `Default` and reflection-free `NativeAot`/`UnityIl2Cpp`/`BlazorWasm` profiles.
- **Threat Addressed:** As noted in [Roadmap.md](Roadmap.md) (`PF-08 remaining`), `Obfy.VmRuntime` currently compiles one fixed `Obfy.VmRuntime.dll` (`Vm.cs`) shipped as an embedded resource — every Obfy-protected app shares the exact same interpreter C# structure, 77-opcode ISA (`VmOp`), `switch` loop, and `VmValue`/`Frame` layout. Additionally, any method using `try/catch/finally`, `switch`, generics, `byref` (`ref`/`out`), or custom structs/`Nullable<T>` is skipped!
- **Architecture Fit:** Evolve `Obfy.VmRuntime` into a **per-build polymorphic VM generator ("Approach B")** emitted dynamically (using Roslyn/IL generation, or IL-templated handler recombination + dead/shuffled handlers) paired with ISA expansions in `VmIsa`/`VmEncoder`:
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ Full | ✅ (with [OBF-033](#obf-033--reflection-free-delegate-dispatch-vm)) | ✅ (with [OBF-033](#obf-033--reflection-free-delegate-dispatch-vm)) | ✅ (with [OBF-033](#obf-033--reflection-free-delegate-dispatch-vm)) |

- **Implementation Sketch:**
  1. **Polymorphic Approach-B generator:** On each build, dynamically permute `VmOp` semantics, emit custom operand layouts (variable-width/encrypted immediates), generate **per-build handler methods/delegates or obfuscated `switch` bodies** containing only the opcodes actually used by the virtualized methods (plus decoy handlers), and randomize `Frame`/`VmValue` field ordering and stack encoding.
  2. **Expanded ISA:**
     - **Exception handling (`try`/`catch`/`finally`/`fault`):** Encode an EH region table `[tryStartIp, tryEndIp, handlerStartIp, handlerEndIp, kind, catchTypeIdx]` per method in the VM blob; execute VM loops inside a CLR `try { ... } catch (Exception ex)` dispatcher matching regions and unwinding VM stack frames cleanly (including `Leave` / `Endfinally` / `Rethrow`).
     - **`OpCodes.Switch`:** Emit `VmOp.Switch` with encoded jump-offset table.
     - **Generics:** Support closed generic calls (`MethodSpec`) and generic methods/types by passing/resolving concrete type arguments (`MakeGenericType` / `MakeGenericMethod` or specialized Approach-B/delegate trampolines).
     - **`byref` (`ref`/`out`) & custom structs/`Nullable<T>`:** Add `Ldloca`, `Ldarga`, `Ldflda`, `Ldsflda`, `Ldind.*`, `Stind.*`, `Cpobj`, `Initobj`, `Ldobj`, `Stobj` using managed ref wrappers / `TypedReference` or pinned/boxed struct slot handles (`ValueType` copy-in/copy-out semantics).
- **Risk & Effort:** **High Risk / Very High Effort.** Exception handling (`finally` execution across nested `leave` / `throw`) and `byref` struct aliasing have subtle ECMA-335 semantics; build incrementally (`switch` → `EH` → `byref`/structs → `Generics` → Approach-B generator) backed by exhaustive CLR vs VM differential tests.
- **Verification:** Differential test suite compiling complex C# methods (`try/catch/finally/using`, `switch`, `ref`/`out`, custom structs, `Nullable<T>`, generic calls) and asserting bit-identical results and exception types/stack unwind behavior between unvirtualized and virtualized runs.

---

### OBF-039 — Full XAML / BAML resource rewriting (WPF / WinUI / MAUI)

- **Wave:** Wave 3 · **Priority:** P2 · **Category:** New Technique · **Area:** Metadata (`SymbolRenaming` / XAML) · **Status:** Done
- **Progress (Wave 10):** Implemented opt-in `SymbolRenamingSettings.RewriteXaml` across config/schema/UI/CLI/profile gating (`BamlDocument` binary reader/writer with 7-bit varint framing, deferred dictionary offset patching including `StaticResourceStart`/`End` & `OptimizedStaticResource` key-table records, and header-placed `CloneOrUpdateStringInfo`), `XamlResourceRewriter` (BAML + safe embedded `.xaml` + `[XmlnsDefinition]` multi-namespace rewriting, `DataTemplate`/`HierarchicalDataTemplate`/`ControlTemplate` `DataContext` reset, `RelativeSource`/`Source` frame tracking, static field `BamlAttributeInfoRecord` rewriting, negative known `AttributeId`/`StringId` handling, and bracket-aware binding path splitting), `XamlIlStringSync` (DP/routed-event/INPC/`[CallerMemberName]` dependent-property & method sync, attached DP/routed-event cohesive preservation, and fixed-point `ControlFlow`-resilient local tracking), `ResourceEncryption` `.xaml` skip, `ReferenceProxy` `Type.GetTypeFromHandle` guard, nested fallback & partial-exclusion namespace preservation, and real WPF `--smoke` + `Baml2006Reader` end-to-end verification.
- **Threat Addressed:** Today `SymbolRenaming` relies on heuristics (`LooksLikeXamlBindable`, `XamlAssemblyInspector`) and simply **refuses to rename** every XAML-referenced type (`Window`, `UserControl`, `ViewModel`) and its public properties — exposing the entire UI/MVVM layer's names in plaintext!
- **Architecture Fit:** Upgrade `XamlAssemblyInspector` into a full **BAML + XAML resource rewriter** running during `SymbolRenaming`: instead of preserving XAML-referenced types and bindings, rewrite type names, namespaces, `x:Class`, `{Binding PropertyName}`, event handlers, and `pack://` type references simultaneously inside compiled `*.g.resources` BAML streams and MAUI `.xaml` embedded resources!
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ WPF / MAUI Win | ⚠️ WinUI/AOT (limited) | ❌ N/A | ❌ N/A |

- **Implementation Sketch:**
  - Build or embed a structured BAML binary reader/writer (`System.Windows.Markup`/dnlib-independent BAML record parser for `TypeInfoRecord`, `PropertyWithConverterRecord`, `AttributeInfoRecord`, `TextRecord`, `DefAttributeRecord`, `ClrNamespaceRecord`, etc.) and update records using `SymbolRenaming`'s `typeRenames`, `propertyRenames`, `eventRenames`, `methodRenames`, and `namespaceRenames` maps.
  - Handle WPF `PropertyInfo` / `DependencyProperty` metadata (`DependencyProperty.Register("PropName", ...)` string/name sync if opted in) and `INotifyPropertyChanged` (`PropertyChangedEventArgs("PropName")` / `[CallerMemberName]` rewriting where statically resolvable).
  - Keep `PreserveXaml` heuristic fallback when dynamic/reflection bindings (`DataContext` unknown at compile time) are present.
- **Risk & Effort:** **High Risk / High Effort.** Dynamic `{Binding Path}` strings, `DataTemplate`, and reflection-based `INotifyPropertyChanged` string literals cannot always be statically mapped 100%; gate behind opt-in `SymbolRenaming.RewriteXaml` (default `false` while `PreserveXaml` stays safe default).
- **Verification:** Real WPF + MAUI Windows SDK fixture (`Obfy.ScenarioTests`) launching window, clicking commands, and verifying data-bound properties update with `ViewModel` and property names fully renamed in both IL and BAML!

---

### OBF-040 — On-demand JIT hook (`ICorJitCompiler::compileMethod`) in `Obfy.NativeHost`

- **Wave:** Wave 3 · **Priority:** P2 · **Category:** New Technique · **Area:** Native / JIT · **Status:** Done
- **Progress (Wave 11):** Implemented opt-in `ProtectionSettings.JitHookMethodEncryption` across config/schema/UI/CLI/profile gating (single-warning `Default` fallback when native win-x64 packing is inactive), `MethodEncryptionObfuscator` (`NoInlining` + clearing `AggressiveInlining`, skipping `<MethodCrypt>`), `MethodBodyPeEncryptor` + `NativePacker` `OJT1` table payload (`OBFY_FLAG_JIT_HOOK`, pre-allocation validation, key zeroing), and `Obfy.NativeHost` (`host.c` `clrjit.dll` `ICorJitCompiler::compileMethod` vtable hook with XOR-masked key, constant-time SHA-256 IL lookup, `OJT1` RID/size/flags invariants, `ILCodeSize == 0` guard, SEH-safe key wiping, persistent hook lifetime through CoreCLR shutdown, and JIT env-var stripping). Verified across .NET 8/9/10 with TieredCompilation/DynamicPGO, >512 B heap fallback, EH, duplicates, concurrent first-time JIT, `ProcessExit` uncalled-method compilation, closed-set EXE+Library, and tamper/corrupt `OJT1` fail-closed tests.
- **Threat Addressed:** Current `MethodEncryption` decrypts **every** method body into plaintext in `.text` at `<Module>.cctor` startup (and when packed via `NativePacker`/`ManagedLauncherPacker`, `MethodImageDecryptor.Decrypt` decrypts every method before `LoadFromStream`!). Once `<Module>.cctor` finishes, a single memory dump recovers all IL in plaintext.
- **Architecture Fit:** Extend `Obfy.NativeHost` (`host.c`) on Windows x64 (`Default` profile) with an **in-process `clrjit.dll` `ICorJitCompiler::compileMethod` vtable hook** installed after `hostfxr` initializes the CLR and before invoking the payload's entry point.
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ Windows x64 (`NativePacker`) | ❌ | ❌ | ❌ |

- **Implementation Sketch:**
  - Resolve `clrjit.dll` (`getJit()` export) once `hostfxr` loads CoreCLR, locate the `ICorJitCompiler` vtable slot `0` (`compileMethod`), apply `VirtualProtect` to swap the pointer to Obfy's native `hook_compileMethod`.
  - When `compileMethod(thisPtr, comp, info, flags, nativeEntry, nativeSize)` fires for a method token belonging to the packed/encrypted module, **decrypt only that single method's IL bytes** into a temporary/protected buffer (or in-place temporarily), invoke the original `compileMethod`, and **immediately re-encrypt / `SecureZeroMemory`** the IL buffer before returning!
  - Works seamlessly with `LoadFromStream` (avoiding `MethodImageDecryptor.Decrypt` bulk pre-decryption!).
  - Validate against .NET 8, .NET 9, and .NET 10 `CORINFO_METHOD_INFO` struct layouts (probe/verify `ftn`/`scope`/`ILCode`/`ILCodeSize` offsets across `.NET` versions or query `ICorJitInfo` cleanly).
- **Risk & Effort:** **High Risk / High Effort.** `ICorJitCompiler` / `CORINFO_METHOD_INFO` is an internal CoreCLR ABI that can shift across major `.NET` versions, and ReadyToRun / TieredCompilation / DynamicPGO may call `compileMethod` multiple times (re-encryption + synchronization mutex/RWLock required so concurrent JIT threads never see zeroed/half-decrypted IL!).
- **Verification:** E2E packed Windows x64 test on .NET 8/9/10 with TieredCompilation enabled and multi-threaded execution: verify process memory dump *after* startup still shows untouched methods encrypted, and `compileMethod` successfully compiles and executes encrypted methods concurrently.

---

### OBF-041 — Pre-JIT native offloading + multi-RID (`linux-x64`, `osx-arm64`, `win-arm64`) & self-contained `NativeHost`

- **Wave:** Wave 3 · **Priority:** P2 · **Category:** New Technique · **Area:** Native (`Obfy.NativeHost`, `NativePacker`) · **Status:** Done
- **Progress (Wave 12A / 12B / 12C):** Implemented multi-RID `Obfy.NativeHost` (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`) in Wave 12A (`5f8c614`), self-contained `Obfy.NativeHost` via adjacent `dotnet_root` layout in Wave 12B (`3e6d9ed`), and opt-in experimental Pre-JIT IL-to-x86-64 `W^X` native offloading in Wave 12C (`IlToX64Compiler`, `X64Assembler`, `NativeOffloadObfuscator`: encrypted dual-ABI Win64/SysV AMD64 `HasFieldRVA` blobs mapped `RW -> RX`, unmanaged `calli` stubs with catchable `DivideByZeroException`/`OverflowException` fault propagation for `div`/`rem`/`div.un`/`rem.un`, `frameSize <= 4096` guard-page cap, pre-selected skip sets across P11/P18/P20/P22/P24, `RuntimeProfileGating`, and tightened `ProtectedInputGuard` structural detection).
- **Threat Addressed:** As noted in [Roadmap.md](Roadmap.md) (`PF-09 remaining`), `NativePacker` currently ships only a win-x64 framework-dependent (`FDD`) CLR host stub (`Obfy.NativeHost.exe`) — `linux-x64`, `osx-arm64`, `win-arm64`, and self-contained outputs fall back to the unobfuscated managed launcher (`portable`) or fail; furthermore, sensitive algorithms remain IL/VM bytecode rather than native machine code.
- **Architecture Fit:**
  1. **Multi-RID native host binaries:** Cross-compile `host.c` (extracting platform abstraction for PE/ELF/Mach-O overlay reading, `OpenSSL`/`CommonCrypto`/mbedTLS or platform crypto for AES-256-GCM, `dlopen` `libhostfxr.so`/`libhostfxr.dylib`, and native anti-debug) for `win-x64`, `win-arm64`, `linux-x64`, and `osx-arm64` (`PackingSettings.Rid`).
  2. **Self-contained native host option:** Bundle/resolve `hostfxr`/`coreclr`/BCL beside or within a single-file/self-contained native packer output (`PackingSettings.SelfContained`).
  3. **Pre-JIT native offloading (experimental/opt-in):** Compile selected pure/primitive-heavy C# methods ahead-of-time into a native DLL (e.g., via NativeAOT shared library / tiny C/LLVM stub) shipped inside `NativeHost` or embedded per-RID resource and called from the managed payload via `[UnmanagedCallersOnly]` / P/Invoke function pointers, eliminating IL entirely for those offloaded methods!
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ Multi-RID desktop/server | ❌ Already native | ❌ | ❌ |

- **Risk & Effort:** **Medium Risk (Multi-RID) / Very High Risk (Pre-JIT offloading) / High Effort.** Multi-RID requires CI build/test runners for Linux/macOS/ARM64; Pre-JIT offloading must manage GC transitions, pinned strings/arrays, and ABI marshalling across managed/native boundary.
- **Verification:** CI matrix building and executing packed outputs on `win-x64`, `linux-x64`, `osx-arm64`, and `win-arm64`.

---

### OBF-042 — `UnmanagedString` (`sbyte*` RVA) & opt-in PE/CLI metadata stream hardening

- **Wave:** Wave 3 · **Priority:** P2 · **Category:** New Technique · **Area:** Metadata · **Status:** Done
- **Progress (Wave 8):** Implemented opt-in `StringEncryptionSettings.UnmanagedStrings` (`HasFieldRVA` `<UnmanagedBlob>` + keystream-encrypted ASCII/UTF-16 decoding via `[NoInlining]` `localloc` + `string(sbyte*)` / `string(char*, int, int)` with heap fallback > 4096 chars, `PendingFallback` support, and `<AntiTamper>.UnmaskKey()` integrity binding) and opt-in `ProtectionSettings.AntiMetadataAnalysis` (`AssemblyProcessor` decoy custom CLI metadata heap + `AntiMetadataPePostProcessor` scrubbing DOS stub, COFF/Linker fingerprints, section names excluding `.rsrc`, and BSJB version padding with Webcil/`RuntimeProfileGating` guards).
- **Threat Addressed:** Standard managed `string` values in `#US` and `byte[]` RVA arrays still live in recognizable CLR metadata/heaps, and clean standard PE section/CLI header layouts allow tools like dnlib, `MetadataReader`, and de4dot to open any Obfy output effortlessly.
- **Architecture Fit:**
  1. **`UnmanagedString` (`sbyte*` RVA / `new string(sbyte*)`) option:** Store encrypted UTF-8/UTF-16 strings inside unmanaged PE RVA fields (without `#US` entries) and materialize via `new string((sbyte*)ptr)` or `Marshal.PtrToStringUTF8` inside a `ModuleInitializer`/decryptor, optionally mutating/encrypting the RVA data in-place with `VirtualProtect` before wiping after load.
  2. **Opt-in PE/CLI metadata stream hardening (`MetadataSettings.HardenPeHeaders`):** Strip unused metadata tables/flags, add bogus/unreferenced `#Strings`/`#US` noise entries, scramble PE section names (`.text` → random), strip Rich header/debug directories, and apply harmless ECMA-335-legal stream ordering/padding tweaks that break naive PE/metadata parsers while remaining 100% CoreCLR-loadable.
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ Opt-in | ❌ (`sbyte*` only if unsafe; PE tweaks break ILC) | ❌ | ❌ |

- **Risk & Effort:** **High Risk / Medium Effort.** Over-aggressive PE/CLI stream mangling breaks `ILVerify`, third-party Reflection/IL readers, `NativeAot` (`ILC`), and AV/SmartScreen reputation! Must stay strictly **opt-in** (`Default` profile only) and well-documented with compatibility warnings.
- **Verification:** Verify hardened PE loads and executes on CoreCLR .NET 8/9/10 across reflection, resources, and strong-name signing tests.

---

### OBF-043 — Steganographic / tamper-resistant watermarking

- **Wave:** Wave 3 · **Priority:** P2 · **Category:** New Technique · **Area:** Metadata (`Watermark`) · **Status:** Done
- **Progress (Wave 3D):** Implemented `WatermarkSettings.Steganographic` in `WatermarkObfuscator` using Encrypt-then-MAC (`HMACSHA256` with domain-separated SHA-256 keys and salted stream cipher) inside an opaque `HasFieldRVA` static field in the global namespace (leaving zero `WatermarkAttribute` or `Obfy.Runtime` strings in metadata and preserving re-obfuscation via `ProtectedInputGuard`), with `TryReadSteganographicWatermark` extraction across all 4 runtime profiles.
- **Threat Addressed:** Current `WatermarkObfuscator` emits a pinned plaintext `[assembly: Obfy.Runtime.WatermarkAttribute("customer-id")]` with a public `Id` field ([WatermarkObfuscator.cs](../Src/Obfy.Core/Obfuscators/Assembly/WatermarkObfuscator.cs#L13-L16)). Anyone opening the assembly sees the watermark immediately and removes/edits it in 5 seconds.
- **Architecture Fit:** Add `WatermarkMode` (`Attribute` [legacy], `Steganographic`, `Both`) in `WatermarkSettings` + a `verify-watermark` CLI/API decoder:
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ Full | ✅ (IL/symbol bits) | ✅ (IL/symbol bits) | ✅ (IL/symbol bits) |

- **Implementation Sketch:**
  - **Keyed HMAC encoding:** Encrypt/HMAC the watermark payload (customer ID + build timestamp) using an author-supplied private watermark key (`watermark.secretKeyEnvVar`) so unauthorized parties cannot forge or decode it without the secret.
  - **Distributed steganographic embedding:** Encode watermark bits redundantly (with Reed-Solomon / CRC error correction) across multiple invisible compiler/obfuscator degrees of freedom that survive standard re-inspection:
    1. Opaque-predicate constant parity / choice of predicate form in `ControlFlow` (`form % 2` / constant bit encoding).
    2. Basic block / state number least-significant bits in `ControlFlowFlattener`.
    3. Symbol rename alphabet parity / instruction ordering choices (`ldloc.0; ldloc.1` vs commutative swap, `nop` or harmless `ldc.i4` bit patterns).
  - Removing or mutating one region leaves redundant shares intact across the rest of the assembly.
- **Risk & Effort:** **Low-Medium Risk / Medium Effort.** Requires deterministic extractor (`ObfyWatermarkExtractor`) reading the obfuscated IL/symbols and applying error-correcting majority vote; in `NativeAot`/`IL2CPP`, IL-level watermarks survive in intermediate assemblies though stripped in final native codegen unless encoded into native data constants.
- **Verification:** Embed watermark `cust-42` into an obfuscated assembly, strip custom attributes & rename symbols, and verify the extractor recovers `cust-42` with 100% accuracy (even after tampering with 20% of methods).

---

### OBF-044 — `ParamDef` name stripping & reachability-based dead-code metadata pruning

- **Wave:** Wave 3 · **Priority:** P2 · **Category:** New Technique · **Area:** IL / Metadata (`MetadataRemoval` / `SymbolRenaming`) · **Status:** Done
- **Progress (Wave 4):** Added opt-in `MetadataSettings.StripParameterNames` (clearing `ParamDef.Name` while preserving return/public/IVT/virtual/interface/constructor/excluded/XAML parameters) and opt-in `MetadataSettings.PruneUnusedMetadata` (conservative reachability pass pruning unreachable private/internal types and methods while preserving `UnmanagedExport`/`InternalCall`/vararg generic calls, and compacting definition RIDs in `AssemblyProcessor.SaveAsync` with full-name fallback in `MethodBodyPeEncryptor.ResolveWrittenMethod`).
- **Threat Addressed:**
  - Even when `RenameParameters` is enabled, parameter entries still leave `ParamDef` rows in the metadata table (`#Strings` heap growth + reflection `GetParameters()[i].Name` visibility). Stripping `ParamDef` rows/names for non-public, non-reflection-preserved methods removes parameter names and shrinks `#Strings` completely.
  - Assemblies often carry unreferenced internal/private types, dead helper methods, and unused private fields (including leftovers after `ControlFlow` / `Virtualization` / `StringEncryption`) that bloat the PE and give analysts extra surface/strings to inspect.
- **Architecture Fit:**
  1. **`MetadataSettings.StripParameterNames`:** Clear `paramDef.Name = null` (or drop empty `ParamDef` rows that carry no default values, `[MarshalAs]`, `[Out]`/`[In]` flags, or custom attributes) for methods eligible for parameter renaming.
  2. **Opt-in `MetadataSettings.PruneDeadCode`:** Lightweight intra-module reachability pass seeded from `EntryPoint`, `<Module>.cctor`, public API types/members (when `PreservePublicApi`), reflection/XAML/serialization-excluded members, `[ModuleInitializer]`, and `InternalsVisibleTo` internals — removing unreachable `private`/`internal` types/methods/fields and unreachable `#Strings` entries.
- **Profile Compatibility:**

  | `Default` | `NativeAot` | `UnityIl2Cpp` | `BlazorWasm` |
  |:-:|:-:|:-:|:-:|
  | ✅ Full | ✅ Full | ✅ Full | ✅ Full |

- **Risk & Effort:** **Medium Risk (Dead pruning) / Low Risk (`ParamDef` strip) / Medium Effort.** Dead-code pruning can accidentally drop methods invoked solely via string-based reflection (`Type.GetMethod`, `Activator.CreateInstance`, XAML bindings) unless strictly opt-in (`PruneDeadCode = false` by default) and honoring all exclusions/`[DynamicDependency]`.
- **Verification:** Verify `ParamDef` rows without attributes/defaults are cleanly stripped (`GetParameters()[i].Name` empty/null) while preserving `[Optional]`, default parameter values, `[Out]`, and `[MarshalAs]`; test dead-code pruning drops an unreachable private helper class while preserving reflection-excluded/public/entry-point roots.

---

### OBF-045 — Source parity & hardening suite

- **Wave:** Wave 3 · **Priority:** P1 · **Category:** New Technique · **Area:** Source (`Src/Obfy.Core/Obfuscators/Source`, `SourceProcessor`) · **Status:** Done
- **Progress (Wave 3C):** Completed `SourceConstantEncryptor`, `SourceMetadataRemoval`, `SourceAntiDebug`, variable-hoisted shuffled `SourceControlFlow`, and masked `SourceStringEncryptor` with full source parity tests (`Wave3SourceParityTests`).
- **Progress (Wave 7):** Added zero-MSBuild-collision `.csproj`-aware `SourceProjectContext` (`TargetFramework`/`TargetFrameworks`, `DefineConstants` with Debug/non-matching-TFM filtering and macro guards, `LangVersion`, `Nullable`, `AllowUnsafeBlocks`, `HintPath`, recursive `ProjectReference`, `obj/project.assets.json` short+full NuGet target resolution, `bin/` probing, self-assembly TPA exclusion, and `obj`/`bin` `.cs` filtering; plus parse-options preservation across `SourceSymbolRenamer`).
- **Threat Addressed:** Previously, Source Mode (`TargetType.SourceCode`) supported only 3 passes (`SourceStringEncryptor`, `SourceControlFlowObfuscator`, `SourceSymbolRenamer`) and `SourceProcessor` only loaded raw `.cs` files with default framework assemblies ([SourceProcessor.cs:26-100](../Src/Obfy.Core/Services/SourceProcessor.cs#L26-L100)) — making source obfuscation unusable for real `.csproj`/NuGet/multi-file SDK solutions and vastly weaker than assembly mode.
- **Architecture Fit:** Comprehensive parity & hardening upgrade across `SourceProcessor` and `Obfy.Core.Obfuscators.Source`:
  1. **`.csproj` / MSBuild-aware `SourceProcessor`:** Integrate `Microsoft.CodeAnalysis.Workspaces.MSBuild` (`MSBuildWorkspace`) so `TargetType.SourceCode` can load real `.csproj` / `.sln` projects with NuGet `PackageReference`s, `ProjectReference`s, `<LangVersion>`, `<AllowUnsafeBlocks>`, implicit usings, and source-generated trees intact!
  2. **`SourceConstantEncryptor`:** Encrypt numeric constants (`int`, `long`, `float`, `double`) in C# source via a stateless zero-allocation Feistel/MBA decoder + inline expression splitting (skipping `const`, `case` labels, enum members, attribute arguments, default parameters, and `Expression<Func<...>>` trees!).
  3. **`SourceMetadataRemoval`:** Strip `///` XML doc comments (`DocumentationCommentTriviaSyntax`), non-directive comments, `#region`/`#line`/debug pragmas, `[DebuggerStepThrough]`/`[DebuggerDisplay]`/`[DebuggerNonUserCode]`, and optionally rename/collapse whitespace/formatting.
  4. **`SourceAntiDebug`:** Inject cross-platform managed anti-debug (`Debugger.IsAttached`, `Debugger.IsLogging()`, Linux `/proc/self/status` `TracerPid`, `CORECLR_ENABLE_PROFILING` env check, calibrated `Stopwatch` checks) directly in generated C# source.
  5. **Harden `SourceControlFlowObfuscator` & `SourceStringEncryptor`:** Add local-variable hoisting + shuffled switch `case` order + MBA state transitions ([OBF-032](#obf-032--mixed-boolean-arithmetic-mba--arithmetic-expression-obfuscation)) in `SourceControlFlow`, plus `ConcurrentDictionary`/index-array caching, C# 7.3 compatibility, `u8` support, and obfuscated/distributed decryption in `SourceStringEncryptor` (building on [OBF-013](#obf-013--unicode-cf-compile-errors-ilocalsymbol-visibility-bug-dead-renamenamespaces--missing-syntax-forms) and [OBF-014](#obf-014--expression-tree-breakage-uncached-aes-local-var-rejection-cs0162--quadratic-intensity)).
- **Profile Compatibility:** Applies to `TargetType.SourceCode` regardless of downstream runtime (`Default`, `NativeAot`, `UnityIl2Cpp`, `BlazorWasm` — pure portable C#!).
- **Risk & Effort:** **Medium Risk / High Effort.** `MSBuildWorkspace` requires locating the installed .NET SDK cleanly (`Microsoft.Build.Locator`) without colliding with `Obfy.Core` dependencies; `SourceConstantEncryptor` must rigorously respect C# constant-expression contexts (`const`, `switch case`, array fixed-size buffers, attributes).
- **Verification:** Load a real multi-file SDK `.csproj` with NuGet references and `Expression<Func<...>>` via `SourceProcessor`, apply all source passes (`SourceStringEncryption`, `SourceConstantEncryption`, `SourceControlFlow`, `SourceAntiDebug`, `SourceSymbolRenaming`, `SourceMetadataRemoval`), compile via `dotnet build`, and execute!

---

## Wave Execution Checklist

### Wave 1 — Critical Bugs & Cross-Pass Holes (`P0`/`P1`/`P2`)

- [x] **OBF-001** Fix `<Module>.cctor` execution order (stop `Insert(0)` inversion) and bump `MaxStack` in `RuntimeInjection` / `DependencyEmbedding`
- [x] **OBF-002** Eliminate per-method `DllNotFoundException` storm on non-Windows in `AntiDebug`, add OS gate + `500ms` deep-check throttle, guard `cctor.Body is null`, and use targeted threshold-based method injection with min-2 fallback
- [x] **OBF-003** Fix unresolved external `callvirt` emitting invalid `ldvirtftn` and block `ProxyHome.Nested` injection into excluded types in `ReferenceProxy`
- [x] **OBF-004** Populate `module.Location` and `AssemblyResolver.PostSearchPaths` in `AssemblyProcessor.LoadAsync`
- [x] **OBF-005** Protect `tail. call` + `ret` atomicity, handle `Code.Jmp`, fix `Intensity = 0` off-by-one, and cache `MemberRefUser`s in `ControlFlow`
- [x] **OBF-006** Fix `AssemblyHashComputer.FindHashOffset` non-unique magic match with per-build CSPRNG 16-byte markers, metadata/RVA `<AntiTamperBlob>._blob` patching, `ProtectedInputGuard` structural detection, and Authenticode `CheckSum`/`DataDirectory[4]` exclusion
- [x] **OBF-007** Fix `ConstantEncryption` per-call `Aes.Create()` storm, skip `<StringDecryptor>` index args, guard `(int)instr.Operand`, and handle `-0.0`
- [x] **OBF-008** Exclude `*.g.resources`, replace `\u0001` sentinel with per-build key-derived 6-char `ResourceCipherTag` (inline XOR char checks), synchronize `_c` cache init, add `IsPrefix` guard, deduplicate strings, and fix `ResetRvaStorage` in `StringEncryption`
- [x] **OBF-009** Restrict `LoadResourceStream` to executing assembly, fix `LoadResourceStreamTyped` empty/null handling, narrow `ContainsObfyResourceLoader`, and guard prefixes
- [x] **OBF-010** Filter `IsFrameworkAssembly` before disk probing, wrap `Resolve` stream in `try/finally` + safe `AssemblyName`, re-embed obfuscated closed-set dependencies in topological post-order before `SaveAsync`, and walk transitive `AssemblyRef`s
- [x] **OBF-011** Fix `Inclusions` skipping `Obfy.Runtime.*`, seed `NameGenerator` with unrenamed symbols, decouple XAML preservation from `Exclusions.Types`, update `ResourceManager` `ldstr`s, isolate per-TFM `AssemblyResolver` and modern runtime search paths in `ClosedSetProcessor`, and handle nested `ExportedType`, `[ComImport]`, `OtherMethods`, and overloaded indexers
- [x] **OBF-012** Walk return-param & `GenericParameters` attributes, honor exclusions, split `StripNullabilityAttributes` out of default presets, and match `WatermarkAttribute` by full namespace + `.ctor(string)`
- [x] **OBF-013** Fix `NamingMode.Unreadable` Unicode `Cf` Roslyn collisions, `ILocalSymbol` visibility under `PreservePublicApi`, `RenameNamespaces`, missing C# declaration forms, `SymbolKind.Local` stats, and indirect interface implementation `CS0535`
- [x] **OBF-014** Skip `Expression<Func<...>>` trees, add caching, C# 7.3 / `u8` support, and assembly-unique deterministic 8-hex-char helper suffixes (`GetTypesByMetadataName` collision check) in `SourceStringEncryptor`; fix `CanFlatten` local hoisting, `CS0162`, semantic `MethodNeedsReturnValue`, and quadratic intensity in `SourceControlFlow`
- [x] **OBF-015** Fix `AddNamedDecoy` `.ctor(string)` & decoy name dedup in `AntiDecompiler`, atomic prologue patch + `FlushInstructionCache` + DebugDir size in `AntiDump`, and structural renamed-output detection in `ProtectedInputGuard`

### Wave 2 — High-ROI Hardening (`P0`/`P1`)

- [x] **OBF-016** Implement Integrity-Bound Encryption Keys ("Integrity Encryption"): coupled all 5 engines (`StringEncryption`, `ConstantEncryption`, `ResourceEncryption`, `MethodEncryption`, and `Virtualization`) to live PE SHA-256 + `<AntiTamper>.Verify()` fail-closed + `Volatile` publication
- [x] **OBF-017** Upgrade `EncryptionHelper`/`DecryptorIl` to per-entry salted ARX stream cipher, shuffled key reconstruction, masked RVA `<Blob>` framing, and `InlineStringEmitter` Anti-RE helper self-protection
- [x] **OBF-018** Add distinct multi-entry-point `(xorKey, offset)` masks, salted ARX cipher, caller-derived per-site salts, `CacheStrings` opt-out (plus Wave 5 encrypted VM string pools), and 2-arg cacheless `ProtectedInputGuard` detection in `StringEncryption`
- [x] **OBF-019** Implement stateless zero-allocation 4-round ARX constant cipher in default `Xor` mode (eliminating `_d`/`_ci.._cd`), Int64 inline MBA splitting, masked call-site indices, and `ProtectedInputGuard` stateless detection in `ConstantEncryption`
- [x] **OBF-020** Hash resource names (`_h`), derive per-resource keys, `DeflateStream`-compress (512 MiB guarded) + salted-XOR encrypt `Obfy.Embedded.*` payloads, walk transitive dependencies, and isolate resolution to caller `AssemblyLoadContext`
- [x] **OBF-021** Emit true `OpCodes.Switch` dispatchers, shuffle basic blocks, add XOR-delta and branchless conditional state transitions, guard `Code.Leave`, flatten internal `try`/`catch`/`finally`/`using` EH regions, and emit non-convergent live-variable opaque predicates
- [x] **OBF-022** Disperse `<RefProxy*>` buckets, use `.cctor` `_ftn`/`_fm` pointer tables for in-module non-virtual calls, add `newobj` constructor factories, deterministic argument permutation, dummy `int` args, and `.cctor`-safe dispersal into existing internal user types
- [x] **OBF-023** Add OS platform gate, Linux `TracerPid` check, guarded 64-bit macOS `sysctl` `P_TRACED` check, `ntdll!NtQueryInformationProcess` (`7`/`30`/`31`), profiler + `DOTNET_STARTUP_HOOKS` env checks, `500ms` deep-check throttling, and `AntiDebugStealth` (delayed tainting + atomic `<AntiTamper>.CorruptBridge()`)
- [x] **OBF-024** Expand `AntiDump` PE header wipe safely (`PE\0\0` + COFF timestamps), cover `dbgcore.dll`, add Windows ARM64 stub, and use atomic writes + `FlushInstructionCache`
- [x] **OBF-025** Implement Authenticode `CheckSum` & `DataDirectory[4]` exclusion and opt-in `VerifyInMemoryIl` in `AntiTamper` / `AntiTamperPePostProcessor` / `AssemblyHashComputer`
- [x] **OBF-026** Replace dead junk loops in `AntiDecompiler` with verifiable live-method decompiler-breaking constructs (`ExceptionHandlerType.Filter`, `endfilter`, dead `Switch`, irreducible 2-entry loop, and `ControlFlowFlattener` preamble compatibility)
- [x] **OBF-027** Upgrade `MethodEncryption` to per-method CSPRNG stream cipher, encrypted RVA-located metadata table, `VirtualProtect` page restore, `_blob` scrubbing, and lazy per-type decryption (`LazyMethodEncryption`)
- [x] **OBF-028** Harden `Virtualization`: rolling IP-dependent keystream, masked `_opMap`/`_xorKey`/`_poolKey`/`_idMask`, encrypted VM string/constant pools bound to `AntiTamper`, 8 merged superoperators, `VmOp.Switch`, complexity-prioritized method selection, exact-sized frames, and cached `Ldstr` / `ReadPoolString`
- [x] **OBF-029** Harden `NativePacker` / `host.c` / `PackedBootstrap`: encrypt `BOOTSTRAP`, host-hash key derivation, authenticate `.runtimeconfig.json`, strip `DOTNET_*` hook vars, add native anti-debug, `FILE_SHARE_READ`, pinned `byte[]`, and forward host integrity digest to `AntiTamper`
- [x] **OBF-030** Harden `ManagedLauncherPacker`: Deflate-compress + AES-256-GCM encrypt payload under randomized resource name, self-obfuscate launcher (`StringEncryption` + `ConstantEncryption` + `ControlFlow` + `SymbolRenaming` + `MetadataRemoval`), pin & zero memory, and respect `.NET 8+` payload TFMs
- [x] **OBF-031** Harden `SymbolRenaming` & `MetadataRemoval`: `GenericParam`, `EntryPoint`, and closed-set internal virtual/interface renaming, granular XAML preservation, 6 extra removable attributes, opt-in `StripAssemblyMetadata`, and opt-in `StripNullabilityAttributes`

### Wave 3 — Strategic New Obfuscation Methods (`P1`/`P2`)

- [x] **OBF-032** Implement Mixed Boolean-Arithmetic (MBA) & arithmetic expression obfuscation pass (verifiable Int32 binary expressions + runtime-opaque inline MBA constants across all 4 profiles)
- [x] **OBF-033** Implement reflection-free static-dispatch VM unlocking `Virtualization` on `Default`, `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`
- [x] **OBF-034** Implement distributed inline `char[]` string decoding (`StringEncryption.InlineStrings`) with zero central table or `Aes` across all 4 profiles
- [x] **OBF-035** Implement `[NoInlining]` method outlining & encoded call trampolines (all 4 profiles)
- [x] **OBF-036** Implement overload induction renaming (signature-scoped name reuse across single-module and closed-set pipelines)
- [x] **OBF-037** Add native Webcil (`.wasm`) container support + automatic Unity/Blazor rename exclusions and `link.xml` generation
- [x] **OBF-038** Expanded ISA & Polymorphic Approach-B VM (seeded switch handler permutation + 12 decoy traps, `catch`/`finally`/`fault`/`using`/`rethrow` EH, `OpCodes.Switch`, encrypted VM pools, 8 superoperators, closed generics, and `byref`/`out`/custom struct semantics across `Default` and reflection-free AOT/Unity/Blazor profiles)
- [x] **OBF-039** Implement full XAML / BAML resource rewriting (WPF / WinUI / MAUI opt-in)
- [x] **OBF-040** Implement on-demand JIT hook (`ICorJitCompiler::compileMethod`) in `Obfy.NativeHost` (Windows x64)
- [x] **OBF-041** Add Pre-JIT native offloading + multi-RID (`linux-x64`, `osx-arm64`, `win-arm64`) & self-contained `Obfy.NativeHost`
- [x] **OBF-042** Implemented opt-in `UnmanagedStrings` (`HasFieldRVA` + `[NoInlining]` `localloc` `sbyte*`/`char*` decoding) and opt-in `AntiMetadataAnalysis` (decoy CLI metadata heap + PE/BSJB hardening on `Default` profile)
- [x] **OBF-043** Implement steganographic / tamper-resistant watermarking with keyed HMAC & redundant extraction
- [x] **OBF-044** Implement `ParamDef` name stripping & opt-in reachability-based dead-code metadata pruning
- [x] **OBF-045** Build Source Parity & Hardening Suite (`SourceConstantEncryptor`, `SourceMetadataRemoval`, `SourceAntiDebug`, variable-hoisted shuffled `SourceControlFlow`, masked `SourceStringEncryptor`, and `.csproj`-aware `SourceProjectContext`)
