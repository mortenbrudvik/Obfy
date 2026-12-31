# Obfuscation Techniques

Detailed documentation of each obfuscation technique in Obfy.

## Overview

Obfy applies techniques in a specific order (priority):

| Priority | Technique | Description |
|----------|-----------|-------------|
| 8 | Dependency Embedding | Deflate-compress and salted-XOR-encrypt sibling DLLs (transitive walk) as `Obfy.Embedded.*` resources |
| 10 | String Encryption | Salted ARX / AES-256 string encryption, caller-derived salts, optional `inlineStrings` / `unmanagedStrings` / `cacheStrings` |
| 11 | Constant Encryption | Stateless 4-round ARX (`Xor`) or `.cctor`-cached (`Aes256`) constants + opt-in Int32 binary arithmetic MBA & Int32/Int64 constant-splitting MBA |
| 15 | Resource Encryption | Encrypted embedded resources with hashed names, per-resource keys, and `OBF-016` key bridge |
| 16 | License Enforcement | Opt-in offline RSA-3072 `.obfylic` enforcement (`Obfy.Licensing` + `[ObfyRequireLicense]`): injects a self-contained XOR-masked-public-key verifier with zero runtime dependency on `Obfy.Licensing.dll` |
| 17 | Shelf-Life / Expiration | Opt-in UTC expiration & 24h clock-rollback checks (`protection.rasp.expirationDateUtc`) + warning & expiration RASP callbacks across all 4 profiles |
| 18 | Anti-Debug | Targeted cross-platform debugger/profiler/hook checks (500ms throttle), opt-in `antiDebugStealth`, opt-in `enableMobileRasp` (Android/iOS root/jailbreak + `/proc/self/maps` Frida/Magisk/Xposed/Substrate), and RASP `debugCallback` |
| 19 | Anti-Dump | Expanded PE header wipe; atomic `dbghelp`/`dbgcore` `MiniDumpWriteDump` patch; Windows process DACL hardening (`advapi32!SetSecurityInfo`) & `SetErrorMode` (Windows x86/x64/ARM64) |
| 20 | Anti-Decompiler | Live-method `Filter`/`endfilter` IL + dead `Switch` loops with 5-family `polymorphicConfusion` MBA/modular opaque predicates, junk types, SuppressIldasm, decoy attributes |
| 21 | Watermark | Pinned `WatermarkAttribute` or opt-in `steganographic` HMAC-SHA256 `HasFieldRVA` blob |
| 22 | Anti-Tamper | Per-build marker, metadata/RVA patch, Authenticode-safe SHA-256, `OBF-016` bridge, opt-in `verifyInMemoryIl`, and RASP `tamperCallback` |
| 23 | Native Offload (`v2`) | Opt-in pre-JIT IL-to-x64/ARM64 leaf compiler (Win64 + SysV AMD64 + AAPCS64: integer, scalar `float`/`double`, unmanaged pointers `byte*`/`int*`/`long*`/`double*`/`void*`, and GC-pinned managed `ref`/`out` primitive params) with encrypted `HasFieldRVA` + `W^X` `calli` stubs (`Default` profile only) |
| 24 | Virtualization (`ObfyVM v2`) | Polymorphic Multi-VM (`vmInstances: 1–4` independent per-build ISAs, 125 opcodes, `.ctor`, `Nullable<T>`, `nint`, open generics, `filter` EH, rolling keystream) across all 4 profiles + opt-in native-hosted C11 VM (`vm_core.c` / `ONV1` AES-GCM) |
| 25 | Method Encryption | v2 CSPRNG ARX stream cipher (including generic types/methods) + encrypted RVA table + scrubbing + opt-in `lazyMethodEncryption` / 4-RID `jitHookMethodEncryption` |
| 30 | Control Flow | Shuffled `OpCodes.Switch` + XOR-delta transitions + EH-internal flattening + opaque predicates + opt-in `outlineMethods` |
| 40 | Reference Proxy | Masked `_ftn`/`_fm` pointer tables, `newobj` factories, arg permutation/dummy args, `.cctor`-safe dispersal |
| 50 | Symbol Renaming | Identifiers + generic params + opt-in `overloadInduction`, `renameEntryPoint`, `renameInternalVirtuals`, `rewriteXaml` (BAML/`.xaml`/WinUI `.xbf` v2); `autoDetectFrameworks` (incl. Dapper, Godot, Refit, MassTransit, FluentValidation), `[InternalsVisibleTo]` closure, `obfy trace` lockfiles, Webcil + Unity `link.xml`, and ReadyToRun (`RTR\0`) stale-header stripping |
| 90 | Metadata Removal | Debug info, 14 attributes, split `stripNullabilityAttributes`, opt-in assembly/param/pruning, remapped private Portable PDBs (`emitPrivatePdb`), `stripObfyAttributes` + `antiMetadataAnalysis` |

**Encryption is obfuscation, not confidentiality.** String, constant, resource, method-IL, native-offload, virtualization, and packing “encryption” embed the key or interpreter in the output. Multi-RID packing hides the managed PE on disk inside an AES-256-GCM overlay with an encrypted embedded `BOOTSTRAP`; the decryption key shares still live in the binary. Anyone who runs or inspects the binary can recover IL or native code. Do not ship real secrets (API keys, tokens, credentials) inside an assembly and rely on Obfy to keep them secret.

**Determinism & reproducible builds.** By default, obfuscation output is intentionally non-reproducible across runs: control flow flattening, opaque predicates, symbol names (including per-run salted hashing in `Hash` mode), encryption keys/IVs, and native packer keys draw fresh cryptographic randomness on every run. To produce **byte-for-byte deterministic reproducible builds**, enable `reproducible: true` (`--reproducible`) and/or `seed` (`--seed <value>`). `ObfyRandom` routes all assembly, Roslyn source, native-packing (`PolymorphicKeySchedule`), AES IV, MVID, and zeroed COFF `TimeDateStamp` randomness through an isolated `AsyncLocal` SHA-256-CTR stream and emits ordinally sorted symbol maps (auto-seeding from input SHA-256 fingerprints when `seed` is omitted; `ShelfLife` skips wall-clock rollback checks with a warning so build time does not break determinism). Use `--incremental` (`incremental.enabled`) to skip rebuilding unchanged single-assembly or merged inputs.

## Assembly Obfuscation (dnlib)

### String Encryption

Encrypts string literals so they don't appear in plain text in the assembly.

**How It Works:**

1. Scans all methods for `ldstr` (load string) IL instructions
2. Encrypts each string using the configured algorithm
3. Injects a runtime decryptor class (`Obfy.Runtime.<StringDecryptor>`)
4. Replaces string loads with decryptor calls

**Before:**
```csharp
Console.WriteLine("Hello World");
```

**After (conceptual):**
```csharp
Console.WriteLine(StringDecryptor.Decrypt(encodedIndex));
// or Decrypt2 / Decrypt3 — call sites round-robin across several entry points
```

**Runtime Decryptor:**
- Stores encrypted strings in a static array and deduplicates identical literals
- Optionally caches decrypted strings in memory (`cacheStrings: true`, default). Set `cacheStrings: false` to omit the global plaintext `string[]` cache field completely
- Uses a per-entry 8-byte CSPRNG salt and a non-repeating keyed ARX stream cipher in `Xor` mode (or AES-256 with random IV in `Aes256` mode), plus caller-derived salts (`useSiteSalt`) so call sites do not pass raw table indices
- Emits three `string Decrypt*(int, ...)` entry points so a single `Decrypt(int)` is not a decompiler signature for every string
- Binds key unmasking to `<AntiTamper>.UnmaskKey` when `AntiTamper` is enabled (`OBF-016` integrity-bound keys)
- When control flow is enabled, decryptor methods (not `.cctor`) are flattened or given opaque predicates at full intensity
- When reference proxy is enabled, user call sites invoke the decryptor through a `calli` trampoline. A trampoline in `<RefProxy>` cannot `ldftn` a `private` helper (`MethodAccessException` / unverifiable); user `private` methods are still proxied.
- Encrypted resource strings are tagged with a per-build key-derived 6-char `ResourceCipherTag` (with inline XOR char checks) instead of a fixed sentinel prefix

**Delivery Modes & Algorithms:**

| Mode / Algorithm | Description |
|------------------|-------------|
| **AES-256** (`algorithm: "Aes256"`) | AES-256 obfuscation with random IV (not confidentiality; the key is in the assembly). Each encryption produces different ciphertext. |
| **XOR / ARX** (`algorithm: "Xor"`) | Per-entry 8-byte CSPRNG salt with a non-repeating keyed ARX stream cipher. Faster startup than AES-256. |
| **Inline Strings** (`inlineStrings: true`) | Distributed per-string inline `char[]` decoder helper methods with no central string table and no `Aes` reference. Compatible with all runtime profiles (including NativeAOT, IL2CPP, and Blazor WASM). Off in every preset. |
| **Unmanaged Strings** (`unmanagedStrings: true`) | Packs XOR-encrypted string bytes into a static `HasFieldRVA` buffer and decodes them onto stack memory via `localloc` inside `[NoInlining]` helpers using unmanaged `sbyte*`/`char*` `string` constructors, bypassing `ldstr`, `#US` entries, and central `byte[][]`/`Aes` tables. Key-bound to `AntiTamper` when active. `RuntimeProfile.Default` only; off in every preset. |

**Settings:**

```json
{
  "stringEncryption": {
    "enabled": true,
    "algorithm": "Aes256",
    "encryptConstantStrings": true,
    "encryptResourceStrings": true,
    "minStringLength": 3,
    "inlineStrings": false,
    "cacheStrings": true,
    "unmanagedStrings": false
  }
}
```

**Limitations:**
- Strings shorter than `minStringLength` are not encrypted
- Empty strings are skipped
- Adds slight runtime overhead for first access (or per access when `cacheStrings: false`)
- Methods with exception handlers and compiler-generated methods **and types** (async state machines, display classes, iterators) are encrypted
- `unmanagedStrings` is disabled with a warning on `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`
- When `rewriteXaml` is enabled, XAML-synchronized literal instructions are preserved so BAML/DP/INPC matching stays intact
- Resource strings shorter than `minStringLength` stay plaintext; encrypted resource strings carry the per-build 6-char `ResourceCipherTag` so `GetString` distinguishes them safely

---

### Constant Encryption

Encrypts numeric constants (int, long, float, double) so they don't appear as literal values in the assembly.

**How It Works:**

1. Scans all methods for constant-loading IL instructions:
   - `ldc.i4` variants (int constants)
   - `ldc.i8` (long constants)
   - `ldc.r4` (float constants)
   - `ldc.r8` (double constants)
2. Encrypts each constant using the configured algorithm (XOR or AES-256)
3. Injects a runtime decryptor class (`Obfy.Runtime.<ConstantDecryptor>`)
4. Replaces constant loads with decryptor calls

**Before:**
```csharp
int timeout = 30000;
double pi = 3.14159265359;
```

**After (conceptual):**
```csharp
int timeout = ConstantDecryptor.DecryptInt32(0);
double pi = ConstantDecryptor.DecryptDouble(1);
```

**Runtime Decryptor:**
- Provides type-specific decrypt methods: `DecryptInt32`, `DecryptInt64`, `DecryptSingle`, `DecryptDouble`
- Uses **masked call-site indices** (never raw sequential indices) and skips `ldc.i4` index arguments belonging to `<StringDecryptor>` calls so string indices are never double-encrypted
- Correctly handles IEEE-754 negative zero (`-0.0f` / `-0.0`) as bit-distinct from `+0.0`
- **XOR mode** uses a **stateless, zero-allocation 4-round ARX primitive cipher** (eliminating heap constant/cache arrays `_d` and `_ci.._cd` entirely)
- **AES-256 mode** stores encrypted blobs and caches decrypted primitives in typed arrays populated in `.cctor`
- Key material is embedded in the assembly (optionally bound to `<AntiTamper>.UnmaskKey` when `AntiTamper` is enabled)
- When `NativeOffload` is active, pre-selected offload-eligible leaf methods are skipped so they remain pure primitive leaves

**Algorithms & MBA:**

| Algorithm / Option | Description |
|--------------------|-------------|
| **XOR** (`algorithm: "Xor"`) | Stateless zero-allocation 4-round ARX cipher. Recommended for constants due to frequent access. Default. |
| **AES-256** (`algorithm: "Aes256"`) | AES-256 obfuscation with a random IV and `.cctor`-initialized primitive caches (not confidentiality; the key is in the assembly). |
| **MBA Expressions** (`enableMbaExpressions: true`) | Opt-in (off in every preset). Rewrites eligible expressions with verifiable **Int32 binary arithmetic MBA and Int32/Int64 constant-splitting MBA** identities. |

**Threshold Settings:**

To avoid performance overhead from encrypting ubiquitous values, thresholds allow skipping common constants:

| Setting | Default | Effect |
|---------|---------|--------|
| `integerThreshold` | 2 | Skip integers where \|value\| < 2 (skips -1, 0, 1) |
| `longThreshold` | 2 | Skip longs where \|value\| < 2 |
| `skipCommonFloats` | true | Skip 0.0f, 1.0f, -1.0f |
| `skipCommonDoubles` | true | Skip 0.0, 1.0, -1.0 |

**Settings:**

```json
{
  "constantEncryption": {
    "enabled": true,
    "algorithm": "Xor",
    "encryptIntegers": true,
    "encryptLongs": true,
    "encryptFloats": true,
    "encryptDoubles": true,
    "integerThreshold": 2,
    "longThreshold": 2,
    "skipCommonFloats": true,
    "skipCommonDoubles": true,
    "enableMbaExpressions": false
  }
}
```

**Limitations:**
- Only encrypts literal constants (and rewrites eligible integer expressions when `enableMbaExpressions: true`), not arbitrary runtime-computed values
- Adds slight runtime overhead for each constant access
- Not enabled by default (only in Aggressive preset; `enableMbaExpressions` is off in every preset)

---

### Resource Encryption

Encrypts embedded resources (images, configs, data files) so they are not visible in plain form.

**How It Works:**

1. Scans all `EmbeddedResource` entries in the assembly
2. Filters resources based on include/exclude patterns
3. Encrypts each resource in place with a **per-resource derived key** (configured algorithm: `Aes256` or salted ARX `Xor`)
4. Injects a runtime decryptor class (`Obfy.Runtime.<ResourceDecryptor>`) storing **salted 64-bit hashed resource names** (zero plaintext resource names in `.cctor`), optionally bound to `<AntiTamper>.UnmaskKey` (`OBF-016` key bridge)
5. Rewrites `GetManifestResourceStream` call sites to decrypt matching names

**Before:**
```
Assembly
└── Resources
    ├── Config.json (plaintext)
    ├── Data.xml (plaintext)
    └── Image.png (plaintext)
```

**After:**
```
Assembly
├── Obfy.Runtime.<ResourceDecryptor>  (key + encrypted-name table + load helpers)
└── Resources
    ├── Config.json (ciphertext)
    ├── Data.xml (ciphertext)
    └── Image.png (ciphertext)
```

**Runtime access:** The obfuscator rewrites `Assembly.GetManifestResourceStream(string)`, `GetManifestResourceStream(Type, string)`, and `Module` overloads so existing call sites decrypt automatically. Other load paths (`ResourceManager` for binary resources, `GetManifestResourceNames` plus a custom reader, native unpackers) are **not** rewritten; those resources stay ciphertext and the run emits a warning if no call site was rewritten.

```csharp
// Unchanged source — the call is rewritten in IL:
using var stream = Assembly.GetExecutingAssembly()
    .GetManifestResourceStream("Config.json");
```

**Algorithms:**

| Algorithm | Description |
|-----------|-------------|
| **AES-256** | AES-256 obfuscation with random IV (not confidentiality; the key is in the assembly). |
| **XOR** | Salted ARX stream cipher with per-resource SHA-256 derived keys. Faster startup than AES-256 (not confidentiality; the key is in the assembly). |

**Settings:**

```json
{
  "resourceEncryption": {
    "enabled": true,
    "algorithm": "Aes256",
    "includePatterns": ["*"],
    "excludePatterns": ["*.resources", "Obfy.Embedded.*"]
  }
}
```

**Pattern Matching:**
- `*` - matches all resources
- `*.json` - matches all JSON files
- `Config.*` - matches resources starting with "Config."
- `*.resources` - matches .NET resource files (typically excluded)

**Limitations:**
- Only rewritten `GetManifestResourceStream` overloads decrypt at runtime; other load paths see ciphertext
- System resources (`*.resources`) may cause runtime issues if encrypted (excluded by default)
- Packed dependency resources (`Obfy.Embedded.*`) are hard-skipped even if `excludePatterns` is overwritten
- Large resources increase assembly size slightly due to encryption overhead

---

### Shelf-Life Expiration & Application-Aware RASP Callbacks

Injects opt-in UTC expiration/clock-rollback checks (`ShelfLifeObfuscator`, Priority **17**) and wires custom application-level response handlers (`RaspCallbackResolver`) into `AntiDebug`, `AntiTamper`, and `ShelfLife`.

**Shelf-Life Expiration (`protection.rasp.expirationDateUtc` / `--expires`):**
- Stores the configured UTC expiration timestamp (and optional build-time rollback floor) as XOR-split 64-bit ticks using pure managed `DateTime.UtcNow` checks — works across **all four runtime profiles** (`Default`, `NativeAot`, `UnityIl2Cpp`, `BlazorWasm`).
- Injects checks into `<Module>.cctor` (`checkExpirationAtModuleInitializer`), the assembly entry point (`checkExpirationAtEntryPoint`), and up to 4 distributed non-trivial user methods so patching a single entry check does not trivially bypass expiration.
- **Clock-rollback detection (`checkClockRollback: true`):** Treats system clocks rolled back more than 24 hours before the obfuscation build timestamp as expired. Automatically skipped with a warning when `reproducible` / `seed` is active so wall-clock build time does not break byte determinism.
- **Pre-expiration warnings (`expirationWarningDays` + `expirationWarningCallback`):** Fires a once-per-process callback (`void()` or `void(int daysRemaining)`) when the current UTC time is within `expirationWarningDays` of expiration without blocking execution.

**Application-Aware RASP Callbacks (`[ObfyRaspCallback]` & `protection.rasp.*`):**
- Register static callback methods either declaratively via `[ObfyRaspCallback(ObfyRaspEvent.Debug | Tamper | Expiration | ExpirationWarning | All)]` from `Obfy.Attributes` (automatically stripped at obfuscation time) or via `protection.rasp.debugCallback` / `tamperCallback` / `expirationCallback` / `expirationWarningCallback` (or CLI `--rasp-*-callback`; config overrides attributes).
- `RaspCallbackResolver` emits reflection-free, `Interlocked`-re-entrancy-guarded static invokers supporting `void`/`bool` `()`, `(int eventCode)`, and `(string reason)` signatures (and `void(int daysRemaining)` for expiration warnings).
- **Suppression semantics:** `bool`-returning callbacks control suppression per call (`true` suppresses default termination/exception). `void` callbacks follow `protection.rasp.suppressDefaultAction` (`--rasp-suppress-default`).
- Wired into `AntiDebugObfuscator`, `AntiTamperObfuscator` (covering on-disk, packed host digest, and in-memory IL tamper paths, with user callback exceptions propagating cleanly outside `Verify()`'s `try/catch`), and `ShelfLifeObfuscator`.

**Limitations:**
- Client-side expiration and RASP callbacks rely on local clock/code checks and can still be bypassed by a determined reverse engineer who patches the binary or spoofs the clock. Not a replacement for server-side license validation.

---

### Pre-JIT Native Offloading (`NativeOffload`)

Experimental opt-in pass (`protection.nativeOffload`, default `false`, off in every preset) running at priority **23**, before `Virtualization` and `MethodEncryption`. Available on `RuntimeProfile.Default` only.

**How It Works:**

1. **Pre-selection & targeting:** `NativeOffloadObfuscator.SelectEligibleSet(context)` identifies eligible leaf methods ahead of neighboring passes so `ConstantEncryption`, `AntiDebug`, `AntiDecompiler`, `AntiTamper`, and `Virtualization` preserve leaf eligibility. Supports `protection.nativeOffloadTargetMode` (`All` or `AttributedOnly` for `[ObfyNativeOffload]` / `inclusions.rules`).
2. **Pure-C# AOT compilation (x64 & ARM64):** `X64Assembler` + `IlToX64Compiler` (Win64 + SysV AMD64) and `Arm64Assembler` + `IlToArm64Compiler` (AAPCS64) statically verify stack heights and `I4`/`I8`/`R4`/`R8` operand types, then compile each eligible method ahead of time to diversified position-independent machine code (constant splitting, x64/ARM64 MBA lowering, randomized frame/register layout, SSE2/FP scalar lowering with NaN-accurate comparisons and mixed int/FP ABI calling conventions, and scrambled jump tables) controlled by `protection.nativeOffloadAbi` (`All` | `Win64` | `SysVAmd64` | `Arm64`).
3. **Encrypted `HasFieldRVA` storage:** Selected ABI blob(s) are packed (16-byte aligned) and encrypted with a per-build 32-byte key into a static `HasFieldRVA` buffer alongside SHA-256 digests verified before transitioning memory from `RW` to `RX`. When `AntiTamper` (priority 22) is active, the embedded key is masked through the `OBF-016` integrity bridge (`<AntiTamper>.UnmaskKey`). Single-ABI targeting (`Win64`, `SysVAmd64`, or `Arm64`) omits unused code blobs, hashes, and P/Invokes.
4. **Strict `W^X` runtime loader:** At module initialization, the injected helper decrypts only the host-ABI blob into writable memory (`VirtualAlloc` / `mmap` with `RW`), transitions the mapping to execute-only/read-execute (`VirtualProtect` / `mprotect` to `RX` — never `RWX`), and caches function pointers (dispatching across Win64, SysV AMD64, and ARM64 at runtime when `All` is selected).
5. **Unmanaged `calli` stubs & fault propagation:** Each offloaded method body is replaced with a blittable unmanaged `calli` stub. For methods containing `div`/`rem` (`div`, `rem`, `div.un`, `rem.un`), an extra fault out-pointer parameter reports division-by-zero or overflow back to managed code so real `DivideByZeroException` / `OverflowException` exceptions are thrown.

**Eligible Subset:**
- Pure static managed methods with at least 3 IL instructions and no exception handlers
- Primitive integer, pointer, and scalar floating-point types: `bool`, `i1`/`u1`, `i2`/`u2`, `char`, `i4`/`u4`, `i8`/`u8`, `nint`/`nuint`, `float` (`R4`), `double` (`R8`) (plus `void` return)
- Up to **8 parameters** (or **7** when `div`/`rem` fault output is required) and a Win64-safe stack frame of at most **4096 bytes**
- Integer & scalar floating-point arithmetic, bitwise, shift, conversion, NaN-accurate comparison, branch, loop, and `switch` table operations

**Skip Reasons (original IL is kept):**
- Instance methods, missing IL body, fewer than 3 IL instructions, P/Invoke/native/unmanaged/abstract methods
- Generic methods or methods on generic declaring types
- Constructors, `.cctor`, `SpecialName`/`RuntimeSpecialName` methods, module entry point, or non-default calling conventions
- Exception handlers, `> 8` parameters (`> 7` with `div`/`rem`), or frame size `> 4096` bytes
- Non-primitive/unsupported parameter, local, or return types (e.g., strings, objects, structs, `byref`, `decimal`)
- Unsupported opcodes, mixed `I4`/`I8` branch comparisons, unreachable IL instructions, or stack verification mismatches

```json
{
  "protection": {
    "nativeOffload": true,
    "nativeOffloadAbi": "All",
    "nativeOffloadTargetMode": "All"
  }
}
```

**Limitations:**
- Experimental, `RuntimeProfile.Default` only (x64 & ARM64; gated off `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm` with a warning).
- Encrypted machine-code blobs and their key material still ship in the binary — this raises reverse-engineering cost, not confidentiality.

---

### Method IL Encryption

Stream-cipher encrypts method IL bytes and the method metadata RVA entry table in the PE image using a **v2 CSPRNG ARX stream cipher** (replacing the legacy single-byte XOR design), including **generic types, generic methods, and nested types inside generic parents** across eager, lazy, and JIT-hook modes.

Enabled in the Aggressive preset (`protection.methodEncryption`). Supports `protection.methodEncryptionTargetMode` (`All` or `AttributedOnly` for `[ObfyEncryptMethod]` / `inclusions.rules`).

**How It Works:**
- Generates a 32-byte CSPRNG master key, randomized per-build metadata constants, and unique per-method nonces, encrypting both method bodies and the RVA entry table in the PE post-write (`MethodEncryptionPePostProcessor`, with `ShareMethodBodies = false`).
- On unpacked runs with `AntiTamper` active, masks the master key behind the `OBF-016` integrity bridge (`<AntiTamper>.UnmaskKey`).
- At runtime, decrypts bodies using `kernel32!VirtualProtect` (`PAGE_READWRITE`) and scrubs the decrypted metadata blob and key material from memory.
- **Lazy per-type decryption (`protection.lazyMethodEncryption`, opt-in):** Groups each declaring type's encrypted methods into a contiguous slice decrypted inside that type's `.cctor` on first use rather than decrypting the entire assembly at module load. Falls back to module-initializer decryption for library assemblies (no entry point).
- **On-demand 4-RID JIT hook (`protection.jitHookMethodEncryption`, opt-in, native packing):** Supported across **all 4 native packing RIDs (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`)** in `host.c` and `host_posix.c`. Leaves method IL **encrypted in memory** inside the loaded PE image and attaches an authenticated `OJT1` table prefix to the native overlay. `Obfy.NativeHost` installs a persistent, read-only-sealed `ICorJitCompiler::compileMethod` vtable hook (with `clrjit` `.text` detour checks and anti-hook prologue checks) that decrypts each method on demand using lock-free pure-C SHA-256 + ARX v2 into a transient wiped stack/heap buffer (covering `ProcessExit`, finalizers, and Tier-1 JIT), always sanitizes hostile JIT env vars, marks encrypted methods `[NoInlining]` (clearing `AggressiveInlining`), and omits `<MethodCrypt>`. Supersedes `lazyMethodEncryption`. Falls back to managed `MethodEncryption` on libraries or unpacked runs.

**Limits (not a confidentiality guarantee):**
- Managed `VirtualProtect` mode is Windows-only; cross-platform protection requires native packing with `jitHookMethodEncryption` (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`). Missing `kernel32` in managed mode is swallowed (encrypted bodies stay ciphertext and invoking them fails); `VirtualProtect` failure triggers `Environment.FailFast`. Disabled with a warning on `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`.
- Methods already offloaded by `NativeOffload` are skipped.
- Keys still live in the PE or `OJT1` overlay; this is obfuscation, not confidentiality.

```json
{
  "protection": {
    "methodEncryption": true,
    "lazyMethodEncryption": false,
    "jitHookMethodEncryption": false,
    "methodEncryptionTargetMode": "All"
  }
}
```

---

### Virtualization

Replaces eligible **instance, static, generic, and reference-type constructor** methods with a stub that calls either the imported managed bytecode interpreter (`Obfy.Runtime.Vm.Run`) or—with `virtualization.nativeVm: true` (`--native-vm`)—the native-hosted C11 interpreter core (`vm_core.c`) inside `Obfy.NativeHost`. Enable with `--virtualize`, `--native-vm`, the **Virtualization** switch on the desktop Protection screen, or `virtualization.enabled`. Off in every level preset (Minimal, Standard, Aggressive). Runs at priority **24**, after `NativeOffload` and before `MethodEncryption`. Supports `virtualization.targetMode` (`All` or `AttributedOnly` for `[ObfyVirtualize]` / `inclusions.rules`).

This is a **deterrent, not confidentiality**. Even with native-hosted execution, the interpreter, key shares, and encrypted bytecode ship inside the executable. Anyone who runs or inspects the binary can recover the original logic.

**Architecture & Capabilities (125-Opcode ISA):**
- **Reflection-free static dispatch across all 4 runtime profiles (`OBF-033`):** `VmImporter` emits scrambled static IL dispatchers with encrypted `InitStatic` metadata across `Default`, `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`. On non-`Default` profiles, candidate selection restricts targets to statically dispatchable members so no dynamic `MethodBase.Invoke` reflection is required.
- **Tier-3+ Polymorphic VM & Hardening (`OBF-028`, `OBF-038`, `AUD-016`, `COMP-05`):**
  - 20 cloned/diversified opcode handlers, per-build `HMACSHA256` `Switch` handler permutation, live-state decoy traps, encrypted constant/string/member pools, fused superoperators, `OBF-016` integrity-bridge binding, and a **basic-block instruction-dependent rolling bytecode keystream** (`InitRoll`/`MixRoll`/`SyncRoll`).
  - **Expanded IL coverage:** reference-type instance **`.ctor`** virtualization (with clean base/this prologue splitting), **`Nullable<T>`** (`HasValue`/`Value`/`GetValueOrDefault`, `ref T?`, boxing/unboxing, and `constrained.` `ToString`/`GetHashCode`/`Equals` on `null`), **`IntPtr`/`UIntPtr`** (`nint`/`nuint`, `conv.i`/`conv.u`, `ldind.i`/`stind.i`, `ldelem.i`/`stelem.i`), ECMA-335 2-pass **`filter` exception handlers** (`catch ... when` + `endfilter`, nested inner `finally` ordering, swallowed filter exceptions, `rethrow`) alongside `catch`/`finally`/`fault`, **closed & direct open generic methods / generic-class instance methods** (`!0`/`!!0` with `ref T` `ldobj`/`stobj`), `switch`, custom structs (copy-on-write non-aliasing value semantics), `byref` (`ref`/`out`) parameters/locals, `newobj`, calls, `callvirt`, fields, `ldstr`, `i4`/`i8`/`r4`/`r8` arithmetic, arrays, casts, and `CallVm`.
- **Native-Hosted C11 VM Interpreter Core (`virtualization.nativeVm` / `--native-vm`, `COMP-04`):**
  - Compiles a thread-safe strict-C11 125-opcode interpreter (`Src/Obfy.NativeHost/vm_core.{h,c}`) into `Obfy.NativeHost` across **all 4 native RIDs** (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`), executing rolling bytecode decryption, opcode dispatch, stack arithmetic/branching, ByRef cell semantics, and full 2-pass `catch`/`finally`/`fault`/`filter` EH unwinding inside native C code via a GC-safe integer arena-handle bridge to `Obfy.VmRuntime/Vm.cs`.
  - Strips the managed interpreter switch loop and all bytecode/`opMap`/`xorKey`/`starts`/EH tables from the inner managed PE, storing them exclusively in an **AES-256-GCM-encrypted `ONV1` overlay section** scrubbed by the native host before managed payload execution. Requires `RuntimeProfile.Default` and native packing (falls back to managed Tier-3+ VM with a warning otherwise).

**Still Skipped** (original IL is kept):
- Static constructors (`.cctor`) and value-type `.ctor` where ineligible
- `ref struct` / byreflike types (`Span<T>`, `ReadOnlySpan<T>`)
- `byref` return types
- Compound open generics (beyond direct `!0`/`!!0` definitions)
- Inaccessible members, stack/index-range limits, and members that cannot be statically dispatched on `NativeAot` / `UnityIl2Cpp` / `BlazorWasm`
- Methods already offloaded by `NativeOffload`

Virtualization runs together with symbol renaming: the copied interpreter is declared in full before its bodies are copied (`VmImporter`), so every reference inside it points at the copied definition and follows renaming.

When virtualization is enabled, string encryption (priority 10) and constant encryption (priority 11) skip the selected methods so `ldstr` / `ldc.*` reach the VM encoder and end up inside the VM's encrypted pools.

**Settings:**

```json
{
  "virtualization": {
    "enabled": false,
    "maxMethods": 32,
    "nativeVm": false,
    "targetMode": "All"
  }
}
```

Off in every level preset. `maxMethods` must be 1–256 (default 32); out of range fails the run. Enable with `--virtualize` or `--native-vm`.

---

### Control Flow Obfuscation

Transforms the structure of methods to make them harder to analyze.

**Switch Mode:**

Rewrites eligible basic blocks into a **shuffled `OpCodes.Switch` dispatcher** with masked slot indices, **XOR-delta state transitions**, and bogus trap arms (plus branchless transitions so state assignments do not expose plain constants). Disjoint leaf `try`/`catch`/`finally` interiors are flattened in-place (**EH-internal flattening**, `ControlFlowFlattener.TryFlattenEhRegions`) without altering enclosing exception handler boundaries or external branches. `tail. call` + `ret` pairs remain atomic and `Code.Jmp` is handled as a method terminator.

**Before:**
```csharp
void Method()
{
    Step1();
    Step2();
    Step3();
}
```

**After (conceptual):**
```csharp
void Method()
{
    int state = 1234;
    while (true)
    {
        switch (state)
        {
            case 1234: Step1(); state = 5678; break;
            case 5678: Step2(); state = 9012; break;
            case 9012: Step3(); return;
        }
    }
}
```

**Opaque Predicate Mode:**

Inserts conditional branches that always evaluate the same way, using runtime values (`Environment.TickCount`, `TickCount64` on modern .NET, `ProcessorCount`, `CurrentManagedThreadId`, `GC.MaxGeneration`) so they are not compile-time constants. A decompiler may still see them as opaque, not as proven always-true. `TickCount64` is not emitted for .NET Framework / netstandard 2.0 modules.

**Before:**
```csharp
DoSomething();
```

**After (conceptual):**
```csharp
int x = Environment.TickCount;
if ((x ^ x) == 0)  // Always true, not a compile-time constant
{
    DoSomething();
}
```

**Combined Mode:**

Applies both switch flattening and opaque predicates for maximum obfuscation.

**Intensity:**

The `intensity` setting (0-100) controls how aggressively the technique is applied (`intensity == 0` performs zero rewrites):
- **0**: Disabled (no methods mutated)
- **1-25**: Light obfuscation, minimal blocks affected
- **26-50**: Moderate obfuscation
- **51-75**: Heavy obfuscation
- **76-100**: Maximum obfuscation, all eligible blocks affected

**Method Outlining (`outlineMethods: true`, opt-in):** Extracts eligible self-contained basic-block slices (up to 4 slices per method, up to 6 parameters, at least 3 instructions) into `[NoInlining]` helper methods invoked via XOR-encoded `Int32` call trampolines. Off in every preset.

**Dispatcher states:** Both block flattening and EH-internal flattening use shuffled `OpCodes.Switch` dispatchers with masked slot indices, XOR-delta transitions, and bogus trap arms rather than sequential `0, 1, 2…` cases.

**Skipped Methods:**
- Constructors and static constructors (including runtime helper `.cctor`)
- P/Invoke stubs and `calli` trampolines
- Very short methods (<5 instructions)
- Outer EH boundaries (disjoint leaf `try`/`catch`/`finally` interiors are flattened in-place; remaining EH methods still receive opaque predicates)

**Runtime helpers:** Decryptors, anti-debug `Check`, anti-tamper `Verify`, anti-dump `Wipe`, and method-body decrypt are control-flowed whenever control flow is enabled, at intensity 100 (user intensity is ignored for those methods). Helpers prefer flattening at intensity 100; EH / short / unflattenable-with-branches fall back to opaque predicates. Flattening can still no-op.

**Settings:**

```json
{
  "controlFlow": {
    "enabled": true,
    "mode": "Combined",
    "intensity": 75,
    "outlineMethods": false
  }
}
```

---

### Symbol Renaming

Renames types, methods, fields, properties, and parameters to meaningless names.

**Before:**
```csharp
public class UserService
{
    private readonly IUserRepository _repository;

    public User GetUserById(int userId)
    {
        return _repository.Find(userId);
    }
}
```

**After (Unreadable mode):**
```csharp
public class _‌‌‍‏‌
{
    private readonly _‌‌‍‏‍ _‌‌‍‏‎;

    public _‌‌‍‏‏ _‌‌‍‏​(int _‌‌‍‏‪)
    {
        return _‌‌‍‏‎._‌‌‍‏‫(_‌‌‍‏‪);
    }
}
```

**Naming Modes:**

| Mode | Output | Best For |
|------|--------|----------|
| **Unreadable** | `_‌‌‍‏‌` | Maximum obfuscation. Uses zero-width characters. |
| **Sequential** | `a`, `b`, `aa` | Smallest output size. Predictable naming. |
| **Hash** | `_8a5f2c1d` | Salted hash per run. Not a dictionary of the original name. |
| **Random** | `kQzX7pL9` | Unpredictable names. Good general choice. |

**What Gets Renamed:**

| Element | Renamed | Notes |
|---------|---------|-------|
| Classes/Structs | Yes | Unless public + `preservePublicApi` |
| Enums | Yes | Unless public + `preservePublicApi` |
| Methods | Yes | Except constructors; entry point & internal virtuals require opt-in flags below |
| Properties | Yes | Getters/setters renamed in lockstep |
| Events | Yes | add_/remove_ accessors renamed in lockstep |
| Fields | Yes | Except const/literal fields |
| Parameters | Yes | |
| Generic Parameters | Yes | Type and method generic parameters (`GenericParam`) |
| Namespaces | Yes | Public namespaces kept when `preservePublicApi` |
| Local Variables | No | IL doesn't preserve local names |

**Advanced Renaming, Framework Intelligence & Platform Options:**
- **`autoDetectFrameworks` (default `true`):** `FrameworkAutoExclusionAnalyzer` automatically applies rename-only preservation to EF Core (`DbContext`, `DbSet<T>` & entity navigation graphs, `Migration`, DataAnnotations, `IEntityTypeConfiguration<T>`), ASP.NET Core MVC/Web API (`ControllerBase`, `[ApiController]`/`[Http*]`/`[Route]`, Razor `TagHelper`), SignalR (`Hub`/`Hub<TClient>`), Serialization/RPC (`MessagePack`, `MemoryPack`, `ProtoBuf`/`Google.Protobuf`, gRPC, `DataContract`, `XmlSerializer`), `MediatR`, `AutoMapper` (`CreateMap<TSrc, TDst>`), `Orleans`, LINQ expression-tree `ldtoken` member bindings, and Avalonia UI (`AvaloniaObject`, `StyledProperty`/`DirectProperty`/`AttachedProperty`, `!AvaloniaResources` `.axaml`). Pair with `obfy analyze` (`IReflectionRiskAnalyzer`) for pre-flight reflection risk auditing.
- **`preserveInternalsVisibleTo` (default `true`):** `InternalsVisibleToClosure` automatically preserves friend-visible `internal`/`protected internal`/`private protected` types and members when `[assembly: InternalsVisibleTo]` targets an external (out-of-set) friend assembly, while traversing in-set friend edges in `ClosedSetProcessor` so solution-wide closed sets cohesively rename internals across friend assemblies. Multi-module runs emit ordinally sorted merged symbol maps (`SymbolMapMerger`) with `[ModuleLabel] ` collision disambiguation consumed by `obfy decode-trace`.
- **`overloadInduction` (off in presets):** Reuses obfuscated method names across methods with distinct parameter signatures within the same declaring type.
- **`renameEntryPoint` (off in presets):** Renames the assembly entry point method and its declaring type (when not excluded or preserved by `preservePublicApi`). The CLR binds entry points by metadata token rather than name.
- **`renameInternalVirtuals` (off in presets):** Cohesively renames internal virtual, override, and interface method families that have no external or unresolved base/interface links.
- **`rewriteXaml` (off in presets):** Rewrites compiled WPF BAML (`*.g.resources`), XXE-safe embedded `.xaml` resources, **WinUI/UWP `.xbf` v2.0/v2.1 binary resources** (`XbfDocument` across embedded and loose `.xbf` files), multi-namespace `[XmlnsDefinition]` attributes, and matching `DependencyProperty.Register*`, `EventManager.RegisterRoutedEvent`, `PropertyChangedEventArgs`, and `[CallerMemberName]` IL string literals to follow renamed symbols. Disabled with a warning on `UnityIl2Cpp` and `BlazorWasm`.
- **Blazor Webcil (`.wasm`) & Unity `link.xml`:** Reads and writes Blazor WebAssembly Webcil v0/v1 `.wasm` containers natively (`WebcilContainer`, automatically downgrading `Aes256` to `Xor` and emitting compacted `#~` tables on `BlazorWasm`), and emits/merges a deterministic Unity `link.xml` (`UnityLinkXmlGenerator`) preserving all injected helper types (using their final post-rename names) under `RuntimeProfile.UnityIl2Cpp`.

**Automatically Preserved (renaming):**
- Constructors (`.ctor`, `.cctor`) — also skipped by control-flow flatten
- Module entry point unless `renameEntryPoint: true`
- Interface implementations and `virtual` methods (overrides, finalizers, delegate `Invoke`) unless part of a closed internal family with `renameInternalVirtuals: true`
- `SpecialName` / `RuntimeSpecialName` members (property accessors, ctors)

Compiler-generated types (async state machines, display classes, lambdas) are **not** automatically preserved.

**References follow a rename** in a single assembly, a merge and a closed set. That covers the member references C# writes for a member of a closed generic type the module defines (`Box<int>.Item`, a method, an accessor, a closure over `T`), a reference whose parent is a derived type (the member is found on that type or up its base chain, with the base type's generic arguments substituted; when that substitution makes two methods share a signature, a virtual method is preferred and otherwise the last method in metadata order, which is the method the runtime calls), and the type and member names stored in custom attributes: the named arguments of `[Info(Note = "x")]`, and the type names inside `typeof` and enum arguments, arrays of them included. A member that is excluded, or kept because the public API is preserved, keeps its name in all of these.

**Reflection lookups by string name.** String-based reflection (`Type.GetType("MyApp.Service")`, `typeof(Target).GetMethod("Secret")`, `GetField`, `GetProperty`, or `nameof(...)` compiled before obfuscation into a string literal) is **not** rewritten to track new symbol names. If your code looks up private, internal, or unpreserved public members by string name, exclude them with `[Obfuscation(Feature = "renaming", Exclude = true)]` or `exclusions`; token-based reflection (`typeof(...)`, `MethodBase.GetCurrentMethod()`) continues to work without exclusion.

**What stays readable in the output.** The assembly is written with new string, user-string and blob heaps, and without the original MemberRef and MethodSpec rows, so a name that was renamed or a literal that was encrypted is not carried along beside its replacement. Names the renamer keeps are still in the bytes: virtual methods, a preserved public API, framework members, and the parameter names of constructors and accessors (see `metadata.stripParameterNames` for clearing non-public/non-virtual `ParamDef.Name`). String and constant literals are plaintext unless that encryption is on. The row ids of TypeDef, Field, Method, Param, Event and Property are kept, so a metadata token of one of those that is written into code still resolves; a MemberRef or MethodSpec token is renumbered.

**Settings:**

```json
{
  "symbolRenaming": {
    "enabled": true,
    "mode": "Unreadable",
    "renameTypes": true,
    "renameMethods": true,
    "renameProperties": true,
    "renameFields": true,
    "renameParameters": true,
    "renameEvents": true,
    "renameNamespaces": true,
    "preservePublicApi": false,
    "preserveXaml": false,
    "overloadInduction": false,
    "renameEntryPoint": false,
    "renameInternalVirtuals": false,
    "rewriteXaml": false,
    "autoDetectFrameworks": true,
    "preserveInternalsVisibleTo": true
  }
}
```

---

### Anti-Debug Protection

Injects code that detects and responds to debugging attempts. This raises the cost of casual debugging; it is not debugger immunity.

**How It Works:**

1. Injects a runtime class (`Obfy.Runtime.<AntiDebug>`)
2. Calls `Check` from the module initializer (runs at load)
3. Injects `Check` at the entry point and into **targeted threshold-qualified methods** (`QualifiesForDebuggerCheck`, sparing property/event accessors, global `.cctor`, and offload-eligible leaves) with a **minimum-2-user-call-site fallback** for small assemblies/libraries
4. Throttles deep OS/environment/file probes to run on first call and at most once every **500ms** (`_lastDeepCheck`/`_deepChecked`), and caches native probe availability (`_nativeProbe`) to prevent per-call `DllNotFoundException` storms

**Detection:**

- `Debugger.IsAttached` and `Debugger.IsLogging()` (checked immediately)
- ~1s delta between two `TickCount` reads inside `Check` (pauses/breakpoints in the probe)
- **Windows (`PlatformID.Win32NT`-gated):** `kernel32!IsDebuggerPresent`, `CheckRemoteDebuggerPresent`, and `ntdll!NtQueryInformationProcess` (`ProcessDebugPort=7`, `ProcessDebugObjectHandle=30`, `ProcessDebugFlags=31`)
- **Linux:** `/proc/self/status` `TracerPid:` check
- **macOS:** `libc!sysctl` `P_TRACED` (`0x800`) check on `kinfo_proc`
- **Profiler / startup-hook env vars:** `CORECLR_ENABLE_PROFILING`, `COR_ENABLE_PROFILING`, and `DOTNET_STARTUP_HOOKS`

Failure paths inside `Check` cycle through `Environment.Exit(1)`, `Environment.FailFast`, and `throw` (or invoke an application-aware RASP callback when `protection.rasp.debugCallback` / `[ObfyRaspCallback(ObfyRaspEvent.Debug)]` is configured). With opt-in **`protection.antiDebugStealth: true`**, conspicuous immediate `Exit`/`FailFast` calls are replaced with delayed stealth tainting (`_tainted` + delayed `InvalidOperationException`) and silent `<AntiTamper>.CorruptBridge` key corruption when `AntiTamper` is active.

**Settings:**

```json
{
  "protection": {
    "antiDebug": true,
    "antiDebugStealth": false,
    "antiTamper": { "enabled": false },
    "antiDump": false,
    "referenceProxy": false
  }
}
```

**Limitations:**
- Can be bypassed by experienced reverse engineers
- May cause issues with legitimate profilers or startup hooks
- Windows native checks are gated on `PlatformID.Win32NT`; Linux `TracerPid`, macOS `sysctl`, managed `Debugger`, profiler/startup-hook env, and TickCount checks run cross-platform
- NativeAOT, Unity IL2CPP, and Blazor WASM omit native P/Invoke checks and keep managed `Debugger` / TickCount checks only (a report warning is emitted)

---

### Anti-Dump Protection

Wipes expanded in-memory PE header fields at module load so dumpers that reconstruct the image from the loaded module get a corrupted header. On Windows, it also atomically patches the start of **`dbghelp!MiniDumpWriteDump`** (`GetModuleHandleW` with a `LoadLibraryExW(..., LOAD_LIBRARY_SEARCH_SYSTEM32)` fallback so lazy in-process loads are caught) and already-loaded **`dbgcore!MiniDumpWriteDump`** (`GetModuleHandleW`-only) with a return-0 stub across all three Windows architectures:
- **x64:** `31 C0 C3` (via `WriteInt32`)
- **x86:** `31 C0 C2 1C 00` (via `WriteInt64`)
- **ARM64:** `mov w0, #0; ret` (via `WriteInt64`)

After patching, `FlushInstructionCache` runs and page protection is restored. `VirtualProtect` failure or unloaded `dbgcore.dll` skips the write; missing modules and non-Windows throws are caught so the app still starts.

In addition, `<AntiDump>.HardenExternalAccess` applies **user-mode external dumper resistance** on Windows (`PF-19`):
- Replaces the current process kernel object's DACL with a protected DACL via `advapi32!SetSecurityInfo` (`D:P(A;;0x00101000;;;WD)`, encoded via `InlineStringEmitter` with zero plaintext `ldstr` and `LocalFree` in `finally`), retaining only `SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION` so parent process wait/exit-code checks continue working while non-elevated external callers fail `OpenProcess(PROCESS_VM_READ)` / `PROCESS_VM_WRITE` / `PROCESS_DUP_HANDLE` with `ERROR_ACCESS_DENIED`.
- Suppresses Windows Error Reporting crash-dump dialogs via `kernel32!SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX)`.
- In native-packed apps (`Obfy.NativeHost`), `run_native_anti_debug` additionally disables CoreCLR diagnostic/minidump hooks (`DOTNET_EnableDiagnostics=0`), sets `RLIMIT_CORE=0` on Linux/macOS (alongside `PR_SET_DUMPABLE=0` / `PT_DENY_ATTACH`), and sets `SetErrorMode` on Windows.

**Honest boundary:** User-mode protections cannot block elevated processes holding `SeDebugPrivilege` (e.g. Administrator ProcDump / Task Manager) or kernel-mode memory dumpers.

PE32 vs PE32+ data-directory layouts are selected from the optional-header magic. Enabled in the Aggressive preset. Gated off `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`.

---

### Reference Proxy

Replaces in-module `call`/`callvirt` targets and eligible `newobj` constructor allocations with proxy methods backed by **masked `_ftn`/`_fm` function-pointer tables**, **`newobj` factories**, **argument permutation**, and **dummy `int` parameters**. Proxies are dispersed across existing internal user types (`.cctor`-safe) rather than clustered in a single proxy container. Out-of-module calls (BCL and third-party) are left alone unless `protection.proxyExternalCalls` is true (opt-in; requires `referenceProxy`).

Safety rules:
- Unresolved `callvirt` targets on instance methods are **skipped** (never emitting invalid `ldvirtftn` for non-virtual methods).
- Nested `<RefProxy>` types are **never injected into excluded types**.
- When `rewriteXaml` is enabled, `newobj` sites feeding `DataContext` assignment stay direct.
- External calls skip compiler and interop types (including nested types), pointers, by-refs, function pointers, generic instantiations, varargs, and constructors. Instance calls require a known receiver; value-type receivers are passed by reference, while `callvirt` on a value type or prefixed calls (`constrained.`, `tail.`, `readonly.`, `unaligned.`) stay direct. Methods with more than 16 parameters stay direct.

Enabled in the Aggressive preset (`proxyExternalCalls` stays off).

---

### Dependency Embedding

Deflate-compresses and **salted-XOR-encrypts** sibling `{AssemblyRef.Name}.dll` files (walking **transitive `AssemblyRef`s**) as `Obfy.Embedded.*` resources, and registers a resolver in the **caller's `AssemblyLoadContext`** from `<Module>.cctor` (coordinated in deterministic stage order via `RuntimeInjection`). In closed-set runs, sibling dependencies are obfuscated and **re-embedded in topological post-order** before `SaveAsync`. Resource encryption hard-skips `Obfy.Embedded.*`. Gated off `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`. Does not probe NuGet or GAC, and does not embed `.exe` files.

---

### Anti-Decompiler Protection

Makes reverse engineering harder by disrupting control-flow recovery inside live methods and cluttering decompiler output with junk types and methods.

**How It Works:**

1. **Live-Method Decompiler-Breaking IL:** Wraps eligible live methods (skipping methods with `jmp`, `calli`, `localloc`, or existing `endfilter`) with valid ECMA-335 `Filter`/`endfilter` opaque traps and irreducible 2-entry dead `Switch` loops.
2. **SuppressIldasm Attribute:** Adds `[SuppressIldasm]`. Current disassemblers (ILDasm, ILSpy, dnSpy) ignore it; the attribute is legacy metadata, not a block.
3. **Junk Types / Methods / Fields:** Injects decoy types with confusing zero-width/look-alike names and dead loop/math/branch methods.
4. **Decoy attributes** (default on): injects internal `ConfusedByAttribute` / `DotfuscatorAttribute` types and assembly attributes pinned against renaming (name-based detector bait, not a de4dot block).

**Injected Junk Type Structure:**

```
_‌‍‏‎._‌‍‏‏ (junk type)
├── Fields
│   ├── _‌‍‏‏ (int)
│   ├── _‌‍‏‐ (string)
│   └── _‌‍‏‑ (byte[])
├── Methods
│   ├── _‌‍‏‒(int, int) → int  (junk math method)
│   ├── _‌‍‏–(int, int) → int  (junk math method)
│   └── .cctor()               (static initializer with confusing code)
```

**Junk Method IL:**

Each junk method contains valid but purposeless IL:
- Nested loops with counter variables
- XOR operations and bitwise math
- Conditional branches that clutter analysis
- Multiple local variables

```csharp
// Conceptual representation of junk method IL
static int JunkMethod(int a, int b)
{
    int loc0 = 0, loc1 = 1;
    while (loc0 < a)
    {
        loc1 = (loc1 + loc0) ^ b;
        loc0++;
    }
    return loc1 & 0xFF;
}
```

**Effectiveness by Decompiler:**

| Decompiler | SuppressIldasm | Junk Types |
|------------|----------------|------------|
| ILDasm | Ignored | N/A |
| dnSpy | Ignored | Visible (adds noise) |
| ILSpy | Ignored | Visible (adds noise) |
| dotPeek | Ignored | Visible (adds noise) |

**Settings:**

```json
{
  "protection": {
    "antiDecompiler": {
      "enabled": true,
      "injectJunkTypes": true,
      "addSuppressIldasmAttribute": true,
      "addDecoyAttributes": true,
      "junkTypeCount": 5,
      "junkMethodsPerType": 3
    }
  }
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `enabled` | false | Enable anti-decompiler protection |
| `injectJunkTypes` | true | Create junk types with dead code |
| `addSuppressIldasmAttribute` | true | Add SuppressIldasm assembly attribute |
| `addDecoyAttributes` | true | Inject pinned ConfusedBy/Dotfuscator attributes (name-based detector bait) |
| `junkTypeCount` | 5 | Number of junk types to inject (1-50) |
| `junkMethodsPerType` | 3 | Number of junk methods per type (1-20) |

**Limitations:**
- Current disassemblers (ILDasm, dnSpy, ILSpy) ignore SuppressIldasm
- Junk code adds to assembly size
- Experienced analysts can identify and filter junk types
- Works best when combined with other obfuscation techniques
- Decoy attributes do not stop de4dot; they only present ConfuserEx/Dotfuscator-like names

---

### Watermark

Embeds a customer or build identifier in one of two modes (requires `watermark.enabled` and a non-whitespace `watermark.id`; off in every preset; CLI: `--watermark-id`):
- **Standard attribute mode (`steganographic: false`, default):** Emits an assembly-level `Obfy.Runtime.WatermarkAttribute` (pinned against renaming) with the identifier stored as the constructor argument and public `Id` field (plaintext metadata, not confidentiality). Re-obfuscating with the same id is a no-op (warning); a different id replaces it (warning).
- **Steganographic mode (`steganographic: true`, opt-in):** Omits `WatermarkAttribute` entirely and embeds an **Encrypt-then-MAC (HMAC-SHA256 over masked header + ciphertext) salted-XOR payload** inside an opaque `HasFieldRVA` static field whose holder type lives in the global namespace and is renamed by symbol renaming.

---

### Anti-Tamper Protection

Verifies assembly integrity at runtime by computing and comparing cryptographic hashes, and cryptographically couples downstream decryption/VM/offload keys to the integrity check (`OBF-016` integrity bridge).

**How It Works:**

1. During obfuscation:
   - Injects `Obfy.Runtime.<AntiTamper>` with a **per-build 16-byte CSPRNG marker** and a 32-byte placeholder hash slot inside `<AntiTamperBlob>._blob`
   - Exposes `UnmaskKey` (`OBF-016` integrity-bound key bridge) for `StringEncryption`, `ConstantEncryption`, `ResourceEncryption`, `NativeOffload`, `Virtualization`, and unpacked `MethodEncryption`, plus `CorruptBridge` when `antiDebug` + `antiDebugStealth` are enabled
   - Adds verification calls at the entry point and/or module initializer (via ordered `<Module>.cctor` stage injection)
   - Post-write (`AntiTamperPePostProcessor`, Order 20), locates `<AntiTamperBlob>._blob` deterministically by **metadata/RVA** (`FindHashOffsetByMetadata`) and patches the SHA-256 of the PE with the hash slot, PE `OptionalHeader.CheckSum`, Authenticode `DataDirectory[4]` certificate table + trailing cert bytes, and `DataDirectory[14]` strong-name signature excluded (**Authenticode-safe hashing**)

2. At runtime:
   - Reads the assembly from disk (`Assembly.Location`, or `Environment.ProcessPath` for single-file self-entry), recomputes the Authenticode-safe SHA-256, and compares against the stored hash (native-packed payloads verify the **forwarded host integrity digest** instead of hashing the launcher)
   - Calls `Environment.FailFast` on mismatch or tamper/IO failure (or invokes a configured RASP `tamperCallback` / `[ObfyRaspCallback(ObfyRaspEvent.Tamper)]` with user callback exceptions propagating cleanly outside `Verify()`'s `try/catch`, or silently corrupts the bridge under `antiDebugStealth`)
   - With opt-in **`verifyInMemoryIl: true`**, also checks in-memory IL integrity hashes against runtime hooking or memory patching (works even on ALC/stream-loaded assemblies)

**Two-Pass Process:**

```
1. Inject <AntiTamper> type with per-build marker and 32-byte placeholder in <AntiTamperBlob>._blob
2. Write module to temp file (running MethodEncryptionPePostProcessor [10] & AntiMetadataPePostProcessor [15])
3. Resolve _blob deterministically by metadata/RVA (AntiTamperPePostProcessor [20]) and compute Authenticode-safe SHA-256
4. Patch placeholder with actual hash
5. Optionally strong-name sign in place and write final file
```

**Settings:**

```json
{
  "protection": {
    "antiTamper": {
      "enabled": true,
      "checkEntryPoint": true,
      "checkModuleInitializer": true,
      "verifyInMemoryIl": false
    }
  }
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `enabled` | false | Enable anti-tamper protection |
| `checkEntryPoint` | true | Inject verification at entry point |
| `checkModuleInitializer` | true | Inject verification in module initializer |
| `verifyInMemoryIl` | false | Also verify runtime in-memory IL integrity hashes |

**Limitations:**
- Automatically disabled (with a report warning) when `runtimeProfile` is `NativeAot`, `UnityIl2Cpp`, or `BlazorWasm`, because runtime integrity checking cannot hash an IL DLL on disk on those runtimes
- Disk-based verification requires file system access; `LoadFromStream` / packed ALC loads rely on forwarded host digest verification (native hosts) and/or `verifyInMemoryIl`
- Single-file published apps use the `Environment.ProcessPath` fallback (.NET 6+)
- Adds slight startup overhead for hash computation
- Can still be bypassed by a determined analyst who reverse-engineers both the check and the key bridge

---

### Metadata Removal

Removes debugging information, compiler/debugger attributes, documentation, and optionally informational metadata, parameter names, unused code, and PE/CLI fingerprints.

**What Gets Removed:**

**Debug Information (`removeDebugInfo: true`):**
- PDB file references, sequence points, local variable names, document references, and `DebuggableAttribute`

**Attributes (`removeAttributes: true` — 14 attributes):**
- `CompilerGeneratedAttribute`, `AsyncStateMachineAttribute`, `AsyncIteratorStateMachineAttribute`, `IteratorStateMachineAttribute`, `TupleElementNamesAttribute`
- `DebuggerNonUserCodeAttribute`, `DebuggerStepThroughAttribute`, `DebuggerHiddenAttribute`, `DebuggerDisplayAttribute`, `DebuggerBrowsableAttribute`, `DebuggerTypeProxyAttribute`, `DebuggerVisualizerAttribute`
- `SuppressMessageAttribute`, `GeneratedCodeAttribute`

**Nullability Attributes (`stripNullabilityAttributes: false`, split out from `removeAttributes`):**
- `NullableAttribute`, `NullableContextAttribute`

**Assembly Metadata (`stripAssemblyMetadata: false`, opt-in):**
- `AssemblyCompanyAttribute`, `AssemblyProductAttribute`, `AssemblyConfigurationAttribute`, `AssemblyInformationalVersionAttribute`, `AssemblyDescriptionAttribute`, `AssemblyCopyrightAttribute`, `AssemblyTrademarkAttribute`, `AssemblyMetadataAttribute`

**Parameter Names (`stripParameterNames: false`, opt-in):**
- Clears `ParamDef.Name` metadata on non-public, non-virtual methods.

**Unused Metadata Pruning (`pruneUnusedMetadata: false`, opt-in):**
- Conservatively prunes unreachable internal/private types and methods.

**Documentation (`stripDocumentation: true`):**
- Embedded XML documentation resources

**Remapped Private Portable PDBs (`emitPrivatePdb: false` / `--private-pdb <dir>`):**
- When a sibling input `.pdb` exists, emits a remapped private Portable PDB matching the obfuscated assembly's final `MethodDef` tokens and IL offsets (`<AssemblyName>.pdb` in `privatePdbDirectory` or `<AssemblyName>.private.pdb` beside the output) while keeping only a filename-only CodeView record in the public PE for private symbol-server / `obfy decode-trace --pdb` line lookup.

**Obfy Attributes Stripping (`stripObfyAttributes: true`):**
- Automatically strips `Obfy.Attributes.*` custom attributes (`[ObfyKeep]`, `[ObfyVirtualize]`, `[ObfyRaspCallback]`, etc.) and unreferenced `Obfy.Attributes` assembly references after obfuscation so shipped binaries carry zero Obfy markers and need no runtime dependency on `Obfy.Attributes.dll`.

**PE / CLI Anti-Metadata Analysis (`protection.antiMetadataAnalysis: false`, opt-in, `Default` non-Webcil only):**
- Adds a random-named benign non-standard CLI metadata heap stream during module write (`AssemblyProcessor.CreateDecoyMetadataHeap`)
- Runs `AntiMetadataPePostProcessor` (Order **15**, after `MethodEncryptionPePostProcessor` and before `AntiTamperPePostProcessor`) to scrub the DOS stub (random bytes with high bit set), zero COFF timestamp/symbol fields and linker fingerprints, randomize PE section names (preserving `.rsrc`), and scrub BSJB metadata version padding

**Settings:**

```json
{
  "metadata": {
    "removeDebugInfo": true,
    "removeAttributes": true,
    "stripDocumentation": true,
    "stripAssemblyMetadata": false,
    "stripParameterNames": false,
    "pruneUnusedMetadata": false,
    "stripNullabilityAttributes": false,
    "emitPrivatePdb": false,
    "privatePdbDirectory": null,
    "stripObfyAttributes": true
  },
  "protection": {
    "antiMetadataAnalysis": false
  }
}
```

---

## Source Code Obfuscation (Roslyn)

Obfy obfuscates C# source code files directly using **6 Roslyn passes** ordered by `ObfuscationPhase`:

| Priority | Pass | Description |
|----------|------|-------------|
| 10 | `SourceStringEncryptor` | Encrypts string literals and eligible interpolated text parts (XOR or AES-256) with masked key reconstruction |
| 11 | `SourceConstantEncryptor` | Encrypts numeric constants (`int`, `long`, `float`, `double`) with masked indices and salted decoding |
| 18 | `SourceAntiDebug` | Injects managed and profile-gated native anti-debug checks |
| 30 | `SourceControlFlowObfuscator` | Adds opaque predicates and switch-flattens eligible methods while maintaining compilability |
| 50 | `SourceSymbolRenamer` | Semantically renames identifiers and `nameof(...)` operands across files |
| 90 | `SourceMetadataRemoval` | Strips XML documentation comments, code comments, and `#region` directives while preserving conditional/compiler directives |

**Project Context & Helper Naming:**
- **`.csproj`-aware `SourceProjectContext`:** Discovers compilation options, preprocessor symbols, and metadata references from the nearest `.csproj` without invoking MSBuild.
- **IVT/CS0436-safe helper names:** `SourceRuntimeHelper.ChooseHelperName` appends a deterministic assembly-unique 8-hex-char fingerprint and checks both syntax trees and metadata names across the compilation and its referenced assemblies (`Obfy.Runtime.*`) so multi-assembly `InternalsVisibleTo` builds never collide.

### Source String Encryption

Encrypts string literals (including the text parts of interpolated strings; interpolation holes keep their format and alignment clauses as written) with the same XOR or AES-256 setting as assembly mode. Emits an assembly-unique helper (`Obfy.Runtime.__ObfyStringDecryptor_<hash>.Decrypt(...)`) with masked key reconstruction (not confidentiality). Attribute arguments, interpolated strings converting to `FormattableString`/handlers, and raw interpolated strings are left alone. A single `.cs` input stays one output file; a multi-file input gets a separate helper `.cs`. Honors `[Obfuscation(Exclude = true, Feature = "strings")]`.

**Before:**
```csharp
var message = "Hello World";
```

**After (conceptual):**
```csharp
var message = Obfy.Runtime.__ObfyStringDecryptor_a1b2c3d4.Decrypt("<encoded ciphertext>");
```

### Source Constant Encryption

Encrypts `int`, `long`, `float`, and `double` literals using `Obfy.Runtime.__ObfyConstantDecryptor_<hash>` with masked call-site indices and per-build salts while respecting `constantEncryption` thresholds and exclusions.

### Source Anti-Debug

Injects managed `Debugger`/TickCount checks (and `kernel32` checks when allowed by `runtimeProfile`) via `Obfy.Runtime.__ObfyAntiDebug_<hash>` at eligible method entries.

### Source Symbol Renaming

Renames identifiers using Roslyn semantic symbols (`ISymbol`), including attributes and record positional properties.

- Preserves compilation correctness
- Handles overloads and generics
- Maintains references across files
- Rewrites `nameof(...)` operands alongside the declarations they reference, so `nameof(MySymbol)` evaluates to the obfuscated name at runtime (unless the target symbol is excluded or preserved)
- Honors `[Obfuscation]` for `renaming`, plus `inclusions`, `exclusions` (including default exclusion attributes such as `[Serializable]`), and `preserveXaml`

### Source Control Flow

Transforms control flow structures in source code using opaque predicates and switch flattening on eligible methods while preserving compilability (and expression trees). Honors `[Obfuscation]` for `controlflow`.

### Source Metadata Removal

Removes XML documentation comments, code comments, and `#region` directives when `stripDocumentation` or `removeDebugInfo` is enabled, while preserving conditional compilation (`#if`/`#endif`) and compiler directives (`#pragma`, `#nullable`).

---

## Technique Combinations

### Recommended for Libraries

```json
{
  "level": "standard",
  "symbolRenaming": {
    "preservePublicApi": true
  }
}
```

### Recommended for Applications

```json
{
  "level": "aggressive"
}
```

### Recommended for Sensitive Code

```json
{
  "stringEncryption": {
    "enabled": true,
    "algorithm": "Aes256",
    "minStringLength": 1
  },
  "controlFlow": {
    "enabled": true,
    "mode": "Combined",
    "intensity": 100
  },
  "symbolRenaming": {
    "enabled": true,
    "mode": "Unreadable"
  },
  "protection": {
    "antiDebug": true
  }
}
```

## Post-processing: incremental cache

`incremental.enabled` (off in every preset; CLI `--incremental`) skips re-obfuscation when the Obfy build, input bytes, and serialized settings have not changed and the output is still the file the last run wrote. The cache file is `{outputPath}.obfycache`, a small JSON file with the SHA-256 key of those inputs, the statistics of the run that wrote the output, three counts (symbol-map entries, skipped items, warnings), and the length and SHA-256 of the output file and, when packing is on, of `{name}.runtimeconfig.json` (native RIDs) or the managed `{name}.launcher.exe` plus its `.runtimeconfig.json` (`portable`), plus local-runtime `hostfxr` fingerprinting when `packing.selfContained` is enabled. It holds numbers and hashes only, never a name or the symbol map.

A hit needs the key and every one of those fingerprints to match. An output that was replaced, edited or removed since (for example the unprotected original copied over it) is a miss and is rebuilt, and so is a locked, corrupt or older-layout cache. Changing the protected output after the run, such as Authenticode-signing it or a post-build step that touches it, is the common legitimate case: the next incremental run builds it again. A hit returns the cached statistics and says it reused the output, and how many items were skipped and warnings raised that it cannot list. `--map` rebuilds instead of taking a hit when the cached run renamed symbols. `--report` also rebuilds when it skipped items or raised warnings, and so does the desktop app, which lists the symbols on its Results screen and builds a report from every run.

Applies to a single assembly or a merge. Closed-set, solution, source and directory runs do not use it, and it is not used when the output replaces the input. The cache is written only after a successful write (including a successful pack when packing is on).

## Post-processing: packing (multi-RID native host & portable launcher)

`packing.enabled` (off in every preset; config-only, no `--pack` flag) supports four native CLR-host RIDs (`win-x64` default, `win-arm64`, `linux-x64`, `osx-arm64`) plus `portable` (`ManagedLauncherPacker`).

### Native Host (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`)

On a native RID success path:

- The file at the output path is an unmanaged binary (PE32+, ELF64, or Mach-O 64-bit; no CLR directory). dnlib / ILSpy cannot load it as a managed module. On macOS, `NativePacker` strips `LC_CODE_SIGNATURE`, extends `__LINKEDIT` to EOF, and ad-hoc codesigns the output; POSIX outputs are extensionless.
- The obfuscated assembly is stored as **AES-256-GCM** ciphertext inside a **v3 148-byte overlay** (`OBP1`, version 3, header prefix authenticated as AAD) carrying host-bound key shares, nonce, `.runtimeconfig.json` SHA-256 lock (**TOCTOU protection**), flags (`OBFY_FLAG_AES_GCM`, `OBFY_FLAG_VERIFY_RUNTIMECONFIG`, `OBFY_FLAG_ANTI_DEBUG`, `OBFY_FLAG_JIT_HOOK`, `OBFY_FLAG_SELF_CONTAINED`, `OBFY_FLAG_SINGLE_FILE_BUNDLE`, `OBFY_FLAG_POLY_KDF`, `OBFY_FLAG_NATIVE_VM`), and GCM tag.
- `Obfy.NativeHost` embeds an **encrypted `BOOTSTRAP`** (`Obfy.PackedBootstrap.dll`) and uses pure-C `host_core.{h,c}` (SHA-256 + NIST FIPS-197/SP800-38D AES-256-GCM + PE32+/ELF64/Mach-O 64-bit binding hash). When `antiDebug` is active, it also runs anti-hook prologue checks on `clrjit!getJit` and `hostfxr` entrypoints.
- The native host computes its own integrity digest and **forwards it to `AntiTamper`** inside the payload.
- There is no sibling `{name}.launcher.exe` and no second managed PE of the user assembly.
- A sibling `{name}.runtimeconfig.json` is written (preserving dotted names on POSIX).

**Custom Host (`packing.hostPath`):** Optionally points to a custom or pre-built native host binary, overriding `OBFY_NATIVE_HOST_PATH` and the embedded host resources.

**Polymorphic Key Schedule (`packing.polymorphicKeySchedule` / `--polymorphic-host`):** Generates a unique per-build 64-byte randomized 16-instruction ARX/odd-mul/affine-S-box key-schedule program authenticated inside the AES-256-GCM AAD (`OBFY_FLAG_POLY_KDF`) so every packed executable derives its overlay key through a distinct schedule.

**Self-Contained & Single-File Bundle (`packing.selfContained`, `packing.singleFileBundle`, `packing.runtimeRoot`):** Configures `Obfy.NativeHost` (`OBFY_FLAG_SELF_CONTAINED`) to resolve a bundled .NET runtime **strictly from app-local locations** (`exe_dir`, `exe_dir/runtime`, `exe_dir/runtime/host/fxr`, or `exe_dir/host/fxr`), clears `DOTNET_ROOT*`, sets `DOTNET_MULTILEVEL_LOOKUP=0`, forwards `params.dotnet_root`, and **fails closed** instead of falling back to a machine-wide runtime. Staging selects only required runtimepack frameworks into `<outputDir>/runtime/host/fxr/<ver>` and `shared/<Framework>/<ver>` with `rollForward=Disable` and two-phase rollback on commit failure. Setting **`packing.singleFileBundle: true`** (`OBFY_FLAG_SINGLE_FILE_BUNDLE`) instead embeds a SHA-256-authenticated, DEFLATE-compressed `OBB1`/`OBR1` runtime archive directly inside the native executable and extracts it once on first launch into a content-addressed local cache via pure-C inflate. When `runtimeRoot` is omitted, Obfy probes the input directory and its `runtime/` subdirectory.

**On-Demand 4-RID JIT Hook (`protection.jitHookMethodEncryption`):** Prepends an authenticated `OJT1` method table to the overlay and hooks `ICorJitCompiler::compileMethod` inside `Obfy.NativeHost` across **all 4 native RIDs** (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`) so encrypted method IL stays ciphertext in memory and decrypts transiently per method on compile.

**Native-Hosted C11 VM (`virtualization.nativeVm` / `--native-vm`):** Attaches an AES-256-GCM-encrypted `ONV1` VM bytecode/EH section to the overlay, scrubbed by `Obfy.NativeHost` before managed execution, and runs the 125-opcode interpreter core inside `vm_core.c` across all 4 native RIDs.

### Portable Managed Launcher (`packing.rid: "portable"`)

Leaves the obfuscated PE in place and writes `{name}.launcher.exe` + `{name}.launcher.runtimeconfig.json` (run with `dotnet`). `ManagedLauncherPacker` applies a hardened 5-stage pipeline:
1. Deflate-compresses the obfuscated payload with a 4-byte little-endian length prefix.
2. Encrypts the compressed payload with **AES-256-GCM** using split masked key shares inside pinned buffers (zeroed via `CryptographicOperations.ZeroMemory`).
3. Embeds the encrypted blob under a random hex resource name alongside `MethodImageDecryptor.cs` (for stream-loaded non-JIT-hook `MethodEncryption`).
4. Compiles a subsystem-matched (GUI/console) launcher with Roslyn, retargeting framework refs to the payload's .NET 8+ major version.
5. Self-obfuscates the launcher across **5 Obfy passes** (`StringEncryption`, `ConstantEncryption`, `ControlFlow`, `SymbolRenaming`, `MetadataRemoval`) before emitting and optionally strong-name signing.

### Common Notes & Security Caveat

Packing hides the managed PE on disk; the decryption key shares live in the binary (chosen randomly per pack; `.obfycache` is not that key). Anyone who runs or inspects the packed binary can recover IL. This is obfuscation, not confidentiality.

Packing requires an entry point; class libraries fail the run. Native hosts require a payload targeting **.NET 8 or later** (`Microsoft.NETCore.App`); .NET Framework, .NET Standard, and older .NET Core assemblies fail before any file is changed (use `portable` or retarget). Source inputs skip packing with a warning. `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm` turn packing off with a warning. Closed-set / solution / multi-assembly runs pack each entry-point output and leave libraries managed. Merge packs the merged entry-point assembly. Signing hashes the managed PE **before** pack, so native binaries are not strong-named. Runtimeconfig TFM prefers the assembly `TargetFrameworkAttribute` (then the input sibling JSON), otherwise the Obfy process version.

### ReadyToRun (`RTR\0`) Inspection & Stale-Header Stripping

ReadyToRun (R2R) assemblies embed precompiled native code inside the PE `ManagedNativeHeader`. If an obfuscated assembly retains a stale R2R header, the CLR can execute the precompiled unobfuscated native image instead of the obfuscated IL. `ReadyToRunInspector` automatically detects `RTR\0` headers in `AssemblyProcessor`, emits a clear report warning, and deterministically clears the stale `ManagedNativeHeader` directory so the CLR always JIT-compiles the protected IL.

### Offline Software Licensing (`Obfy.Licensing`)

`LicenseEnforcementObfuscator` (`ObfuscationPhase.LicenseEnforcement = 16`) reads `[ObfyRequireLicense(Feature = ...)]` attributes and `licensing.*` config settings, injects a self-contained RSA-3072-SHA256 `.obfylic` verifier with an XOR-masked public key directly into the protected assembly (zero runtime dependency on `Obfy.Licensing.dll`), and triggers `ObfyRaspEvent.LicenseInvalid` callbacks on invalid/expired/HWID-mismatched licenses. Subsequent passes (String Encryption, Control Flow, Symbol Renaming) harden the injected gate automatically.

## See Also

- [Configuration](Configuration.md) - Full settings reference
- [Advanced](Advanced.md) - Exclusions, `obfy trace`, `Obfy.Diagnostics`, and best practices
- [Benchmark Report](Benchmark-Report.html) - Reproducible ILSpy 11.2 decompiler-resistance & performance suite
