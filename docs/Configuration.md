# Configuration Reference

Complete JSON configuration schema for Obfy.

## Schema Overview

```json
{
  "$schema": "https://raw.githubusercontent.com/mortenbrudvik/Obfy/main/schemas/obfy.schema.json",
  "level": "standard",
  "stringEncryption": { ... },
  "constantEncryption": { ... },
  "resourceEncryption": { ... },
  "controlFlow": { ... },
  "symbolRenaming": { ... },
  "protection": { ... },
  "metadata": { ... },
  "assemblyMerge": { ... },
  "dependencyEmbedding": { ... },
  "inclusions": { ... },
  "exclusions": { ... },
  "watermark": { "enabled": false, "id": "", "steganographic": false },
  "runtimeProfile": "Default",
  "signing": { "enabled": false, "keyFile": null, "passwordEnvironmentVariable": null },
  "incremental": { "enabled": false },
  "packing": { "enabled": false, "rid": "win-x64", "hostPath": null, "selfContained": false, "singleFileBundle": false, "polymorphicKeySchedule": false, "runtimeRoot": null },
  "virtualization": { "enabled": false, "vmInstances": 1, "maxMethods": 32, "nativeVm": false, "targetMode": "All" },
  "licensing": { "enabled": false, "publicKeyPem": null, "publicKeyFile": null, "expectedProduct": null, "licenseFile": "license.obfylic", "enforceHardwareId": false, "hardwareSalt": null, "failCallback": null },
  "reproducible": false,
  "seed": null,
  "postBuildEnabled": false
}
```

Generated configs include `"$schema"` pointing at [`schemas/obfy.schema.json`](../schemas/obfy.schema.json) so editors can validate and autocomplete. Keys that start with `$` (such as `$schema`) are ignored when loading. Any other key that is not a setting is ignored too, but the command line prints a warning for it (so a misspelled technique does not silently run with its defaults). Key names are matched case-insensitively. `obfy config generate` writes PascalCase enum names (`"level": "Standard"`, `"algorithm": "Aes256"`) and omits null signing paths.

In the CLI a `-c` file is authoritative: `level` in the file is not re-applied as a preset. Copy the Minimal/Standard/Aggressive snippets only if you also include the flags you care about (or generate with `obfy config generate -l …`).

The desktop app handles a loaded file the same way in effect. When you open a configuration (Ctrl+L, or drop the `.json` file on the window) and the file's level-controlled settings are exactly what its `level` preset sets, the level card stays selected. When they are not (for example `"level": "standard"` with `controlFlow` also on), the app shows and runs the configuration as Custom, so a run uses the switches in the file and not the preset. The file on disk is not rewritten. The level-controlled settings are the protection switches, control flow mode and intensity, the constant encryption algorithm, the options that remove debug information and attributes, external call proxying, and virtualization, packing and the incremental cache (a preset turns those three off). Choosing the level card again applies the preset.

**Determinism & reproducible output:** By default, configuration files make the *settings* repeatable while every run draws fresh cryptographic randomness (control flow, symbol names including salted `Hash` mode, encryption keys/IVs, and native packer keys). To emit **byte-for-byte reproducible outputs**, set `"reproducible": true` (auto-seeding from input SHA-256 fingerprints) and/or `"seed": "<string>"` (implies `reproducible: true`). All passes, native key schedules, MVIDs, zeroed COFF timestamps, and ordinally sorted symbol maps then draw from `ObfyRandom`'s isolated SHA-256-CTR stream. Alternatively, use [`incremental`](#incremental) (`--incremental`) to skip rebuilding unchanged single-assembly or merged inputs.

## Complete Schema

The following block is a grammar of keys and enum values, not a valid `obfy.json` (do not copy the `"minimal | standard | …"` unions). Example files further down are valid JSON.

```json
{
  "$schema": "https://raw.githubusercontent.com/mortenbrudvik/Obfy/main/schemas/obfy.schema.json",
  "level": "minimal | standard | aggressive | custom",

  "stringEncryption": {
    "enabled": true,
    "algorithm": "Aes256 | Xor",
    "encryptConstantStrings": true,
    "encryptResourceStrings": true,
    "minStringLength": 3,
    "inlineStrings": false,
    "cacheStrings": true,
    "unmanagedStrings": false
  },

  "constantEncryption": {
    "enabled": false,
    "algorithm": "Xor | Aes256",
    "encryptIntegers": true,
    "encryptLongs": true,
    "encryptFloats": true,
    "encryptDoubles": true,
    "integerThreshold": 2,
    "longThreshold": 2,
    "skipCommonFloats": true,
    "skipCommonDoubles": true,
    "enableMbaExpressions": false
  },

  "resourceEncryption": {
    "enabled": false,
    "algorithm": "Aes256 | Xor",
    "includePatterns": ["*"],
    "excludePatterns": ["*.resources", "Obfy.Embedded.*"]
  },

  "controlFlow": {
    "enabled": false,
    "mode": "Switch | OpaquePredicate | Combined",
    "intensity": 50,
    "outlineMethods": false
  },

  "symbolRenaming": {
    "enabled": true,
    "mode": "Unreadable | Sequential | Hash | Random",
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
  },

  "protection": {
    "antiDebug": false,
    "antiDebugStealth": false,
    "antiDump": false,
    "referenceProxy": false,
    "proxyExternalCalls": false,
    "methodEncryption": false,
    "lazyMethodEncryption": false,
    "jitHookMethodEncryption": false,
    "antiMetadataAnalysis": false,
    "nativeOffload": false,
    "nativeOffloadAbi": "All | Win64 | SysVAmd64 | Arm64",
    "nativeOffloadTargetMode": "All | AttributedOnly",
    "methodEncryptionTargetMode": "All | AttributedOnly",
    "antiTamper": {
      "enabled": false,
      "checkEntryPoint": true,
      "checkModuleInitializer": true,
      "verifyInMemoryIl": false
    },
    "antiDecompiler": {
      "enabled": false,
      "injectJunkTypes": true,
      "addSuppressIldasmAttribute": true,
      "addDecoyAttributes": true,
      "junkTypeCount": 5,
      "junkMethodsPerType": 3,
      "polymorphicConfusion": true
    },
    "rasp": {
      "debugCallback": null,
      "tamperCallback": null,
      "expirationCallback": null,
      "expirationWarningCallback": null,
      "suppressDefaultAction": false,
      "enableMobileRasp": false,
      "expirationDateUtc": null,
      "expirationWarningDays": 0,
      "checkExpirationAtEntryPoint": true,
      "checkExpirationAtModuleInitializer": true,
      "checkClockRollback": true
    }
  },

  "dependencyEmbedding": {
    "enabled": false,
    "includePatterns": ["*.dll"],
    "excludePatterns": ["*.resources.dll"]
  },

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

  "assemblyMerge": {
    "enabled": false,
    "internalize": true,
    "preserveDebugInfo": false,
    "searchDirectories": [],
    "excludePatterns": []
  },

  "inclusions": {
    "namespaces": [],
    "types": [],
    "methods": [],
    "rules": []
  },

  "exclusions": {
    "namespaces": [],
    "types": [],
    "methods": [],
    "attributes": [
      "SerializableAttribute",
      "DataContractAttribute",
      "DataMemberAttribute",
      "JsonPropertyNameAttribute",
      "JsonPropertyAttribute",
      "XmlElementAttribute",
      "XmlAttributeAttribute"
    ],
    "rules": []
  },

  "watermark": {
    "enabled": false,
    "id": "",
    "steganographic": false
  },

  "runtimeProfile": "Default | NativeAot | UnityIl2Cpp | BlazorWasm",
  "signing": {
    "enabled": false,
    "keyFile": null,
    "passwordEnvironmentVariable": null
  },

  "incremental": {
    "enabled": false
  },

  "packing": {
    "enabled": false,
    "rid": "win-x64 | win-arm64 | linux-x64 | osx-arm64 | portable",
    "hostPath": null,
    "selfContained": false,
    "singleFileBundle": false,
    "polymorphicKeySchedule": false,
    "runtimeRoot": null
  },

  "virtualization": {
    "enabled": false,
    "vmInstances": 1,
    "maxMethods": 32,
    "nativeVm": false,
    "targetMode": "All | AttributedOnly"
  },

  "licensing": {
    "enabled": false,
    "publicKeyPem": null,
    "publicKeyFile": null,
    "expectedProduct": null,
    "licenseFile": "license.obfylic",
    "enforceHardwareId": false,
    "hardwareSalt": null,
    "failCallback": null
  },

  "reproducible": false,
  "seed": null,
  "postBuildEnabled": false
}
```

## Protection Levels

### Minimal

Symbol renaming and removal of debug information - fastest with least protection.

```json
{
  "level": "minimal",
  "stringEncryption": { "enabled": false },
  "controlFlow": { "enabled": false },
  "symbolRenaming": { "enabled": true },
  "protection": { "antiDebug": false },
  "metadata": { "removeDebugInfo": true, "removeAttributes": false }
}
```

### Standard (Default)

Balanced protection with string encryption, symbol renaming, debug information removal, and removal of the named compiler and debugger attributes.

```json
{
  "level": "standard",
  "stringEncryption": { "enabled": true },
  "controlFlow": { "enabled": false },
  "symbolRenaming": { "enabled": true },
  "protection": { "antiDebug": false },
  "metadata": { "removeDebugInfo": true, "removeAttributes": true }
}
```

### Aggressive

Most protections on (intensity 80). Does not enable watermark, packing, incremental, virtualization, embedding, or `proxyExternalCalls`.

```json
{
  "level": "aggressive",
  "stringEncryption": { "enabled": true },
  "constantEncryption": { "enabled": true },
  "resourceEncryption": { "enabled": true },
  "controlFlow": {
    "enabled": true,
    "intensity": 80
  },
  "symbolRenaming": { "enabled": true },
  "protection": {
    "antiDebug": true,
    "antiTamper": { "enabled": true },
    "antiDecompiler": { "enabled": true },
    "antiDump": true,
    "referenceProxy": true,
    "methodEncryption": true
  },
  "metadata": {
    "removeDebugInfo": true,
    "removeAttributes": true
  }
}
```

Aggressive enables the flags above at intensity **80** (not 100) and keeps `controlFlow.mode: Switch`, `constantEncryption.algorithm: Xor`, and `stringEncryption.cacheStrings: true`. It explicitly turns **off** (or leaves off) `inlineStrings`, `unmanagedStrings`, `enableMbaExpressions`, `outlineMethods`, `overloadInduction`, `renameEntryPoint`, `renameInternalVirtuals`, `rewriteXaml`, `antiDebugStealth`, `verifyInMemoryIl`, `lazyMethodEncryption`, `jitHookMethodEncryption`, `antiMetadataAnalysis`, `nativeOffload`, `stripAssemblyMetadata`, `stripParameterNames`, `pruneUnusedMetadata`, `stripNullabilityAttributes`, `proxyExternalCalls`, `virtualization`, `packing` (clearing `hostPath`, `selfContained`, `runtimeRoot`), `incremental`, plus `watermark`, `dependencyEmbedding`, and `signing` (which presets leave untouched).

### Custom

Full control over individual settings.

```json
{
  "level": "custom"
}
```

## Settings Reference

### stringEncryption

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `true` | Enable string encryption |
| `algorithm` | enum | `Aes256` | Encryption algorithm: `Aes256` or `Xor` (salted ARX stream cipher) |
| `encryptConstantStrings` | bool | `true` | Encrypt string literals in code |
| `encryptResourceStrings` | bool | `true` | Encrypt embedded resource strings (tagged with a per-build 6-char `ResourceCipherTag`) |
| `minStringLength` | int | `3` | Minimum string length to encrypt (1-100) |
| `inlineStrings` | bool | `false` | Decode string literals through distributed per-string inline `char[]` helper methods without a central string table or `Aes`. Compatible with all runtime profiles. |
| `cacheStrings` | bool | `true` | Cache decrypted strings in an in-memory array after first access. Set to `false` to omit the global plaintext cache array. |
| `unmanagedStrings` | bool | `false` | Pack XOR-encrypted strings into a `HasFieldRVA` static blob and decode them onto stack memory via `localloc` and `sbyte*`/`char*` string constructors without `#US` entries or `Aes`. `Default` runtime profile only. |

**Algorithm Comparison:**

| Algorithm | Security | Performance | Use Case |
|-----------|----------|-------------|----------|
| `Aes256` | High | Slower | Production (random IV; still obfuscation, not confidentiality) |
| `Xor` | Medium | Faster | Salted ARX stream cipher; fast startup |

### constantEncryption

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `false` | Enable constant encryption |
| `algorithm` | enum | `Xor` | Encryption algorithm: `Xor` (stateless zero-alloc 4-round ARX) or `Aes256` (`.cctor`-cached tables) |
| `encryptIntegers` | bool | `true` | Encrypt int constants |
| `encryptLongs` | bool | `true` | Encrypt long constants |
| `encryptFloats` | bool | `true` | Encrypt float constants |
| `encryptDoubles` | bool | `true` | Encrypt double constants |
| `integerThreshold` | int | `2` | Skip integers where \|value\| < threshold (0-1000) |
| `longThreshold` | long | `2` | Skip longs where \|value\| < threshold (0-1000) |
| `skipCommonFloats` | bool | `true` | Skip 0.0f, 1.0f, -1.0f |
| `skipCommonDoubles` | bool | `true` | Skip 0.0, 1.0, -1.0 |
| `enableMbaExpressions` | bool | `false` | Rewrite eligible expressions with verifiable Int32 binary arithmetic MBA and Int32/Int64 constant-splitting MBA. |

**Algorithm Recommendation:**

`Xor` uses a stateless, zero-allocation 4-round ARX cipher and is recommended for constants because they are accessed frequently at runtime. `Aes256` caches decrypted primitives in `.cctor`-initialized typed arrays.

**Threshold Settings:**

Thresholds prevent encrypting ubiquitous values like 0, 1, and -1 which appear frequently in loops and conditionals:
- `integerThreshold: 2` skips -1, 0, 1
- `integerThreshold: 10` skips -9 through 9
- `skipCommonFloats/Doubles` skips 0.0, 1.0, -1.0 regardless of threshold (`-0.0f`/`-0.0` are treated as distinct and encrypted)

### resourceEncryption

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `false` | Enable resource encryption |
| `algorithm` | enum | `Aes256` | Encryption algorithm: `Aes256` or `Xor` |
| `includePatterns` | string[] | `["*"]` | Glob patterns for resources to include |
| `excludePatterns` | string[] | `["*.resources", "Obfy.Embedded.*"]` | Glob patterns for resources to exclude. `Obfy.Embedded.*` keeps packed dependency DLLs plaintext; the obfuscator also hard-skips that prefix. |

**Pattern Examples:**

| Pattern | Matches |
|---------|---------|
| `*` | All resources |
| `*.json` | All JSON files |
| `*.config` | All config files |
| `Config.*` | Resources starting with "Config." |
| `*.resources` | .NET resource files (typically excluded) |

**Note:** Exclude patterns take precedence over include patterns. System resources (`*.resources`) should typically be excluded to avoid runtime issues. Packed dependency resources (`Obfy.Embedded.*`) are also excluded by default and hard-skipped even if this list is overwritten.

### controlFlow

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `false` | Enable control flow obfuscation |
| `mode` | enum | `Switch` | Obfuscation mode |
| `intensity` | int | `50` | Complexity level (0-100; `0` performs no rewrites) |
| `outlineMethods` | bool | `false` | Outline eligible self-contained basic-block slices into `[NoInlining]` helper methods with XOR-encoded `Int32` call trampolines. |

**Mode Options:**

| Mode | Description |
|------|-------------|
| `Switch` | Shuffled `OpCodes.Switch` state-machine dispatcher with XOR-delta transitions, bogus trap arms, and EH-internal flattening |
| `OpaquePredicate` | Insert runtime-derived always-true/false conditional branches |
| `Combined` | Apply both switch flattening and opaque predicates |

### symbolRenaming

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `true` | Enable symbol renaming |
| `mode` | enum | `Unreadable` | Naming style for renamed symbols |
| `renameTypes` | bool | `true` | Rename classes, structs, enums |
| `renameMethods` | bool | `true` | Rename methods |
| `renameProperties` | bool | `true` | Rename properties |
| `renameFields` | bool | `true` | Rename fields |
| `renameParameters` | bool | `true` | Rename method parameters |
| `renameEvents` | bool | `true` | Rename events and add_/remove_ accessors |
| `renameNamespaces` | bool | `true` | Rename namespaces (public namespaces kept when `preservePublicApi`) |
| `preservePublicApi` | bool | `false` | Keep public members unchanged |
| `preserveXaml` | bool | `false` | Keep public instance properties on `*ViewModel`/`*View`/INPC/`DependencyProperty` types. The Protection screen of the desktop app can turn this on, and a solution or project run turns it on for WPF, WinForms and MAUI projects. |
| `overloadInduction` | bool | `false` | Reuse obfuscated method names across methods with distinct parameter signatures within the same type. |
| `renameEntryPoint` | bool | `false` | Rename the assembly entry point method and its declaring type when not excluded or preserved by `preservePublicApi`. |
| `renameInternalVirtuals` | bool | `false` | Cohesively rename internal virtual, override, and interface method families with no external or unresolved base/interface links. |
| `rewriteXaml` | bool | `false` | Rewrite compiled WPF BAML (`*.g.resources`), embedded `.xaml` resources, WinUI/UWP `.xbf` v2 binary resources (`XbfDocument`), `[XmlnsDefinition]`, and matching DP/`EventManager`/INPC/`[CallerMemberName]` IL string literals to follow renamed symbols. Disabled on `UnityIl2Cpp`/`BlazorWasm`. |
| `autoDetectFrameworks` | bool | `true` | Automatically detect EF Core, ASP.NET Core MVC/Web API, SignalR, Serialization/RPC (MessagePack, MemoryPack, ProtoBuf, gRPC, DataContract, XmlSerializer), MediatR, AutoMapper, Orleans, LINQ expression-tree `ldtoken` bindings, and Avalonia UI, applying rename-only preservation to framework-bound names. |
| `preserveInternalsVisibleTo` | bool | `true` | Preserve friend-visible `internal`/`protected internal`/`private protected` types and members when `[assembly: InternalsVisibleTo]` targets an assembly outside the current obfuscation set. In-set friends in a closed set are rewritten cohesively so internals remain renamable. |

**Naming Modes:**

| Mode | Example Output | Description |
|------|----------------|-------------|
| `Unreadable` | `_‌‌‍‏‌` | Zero-width and confusing characters |
| `Sequential` | `a`, `b`, `aa` | Short, sequential names |
| `Hash` | `_8a5f2c1d` | Salted SHA-256 of original name (per run) |
| `Random` | `kQzX7pL9mNv` | Random alphanumeric strings |

### protection

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `antiDebug` | bool | `false` | Inject targeted cross-platform debugger/profiler/startup-hook detection (500ms deep-probe throttle). Native P/Invoke checks omitted on `NativeAot` / `UnityIl2Cpp` / `BlazorWasm`. |
| `antiDebugStealth` | bool | `false` | When `antiDebug` is true, replace immediate `Exit`/`FailFast` calls with delayed stealth tainting (`_tainted` + delayed `InvalidOperationException`) and silent `<AntiTamper>.CorruptBridge` key corruption when `antiTamper` is active. |
| `antiDump` | bool | `false` | Wipe PE headers in memory at load, atomically patch `dbghelp!MiniDumpWriteDump` and already-loaded `dbgcore!MiniDumpWriteDump` (Windows x86/x64/ARM64), and apply Windows process DACL hardening (`advapi32!SetSecurityInfo`) & `SetErrorMode` (blocking non-elevated external `OpenProcess(PROCESS_VM_READ)` dumpers; elevated `SeDebugPrivilege`/kernel dumpers remain outside user-mode). Gated off `NativeAot` / `UnityIl2Cpp` / `BlazorWasm`. |
| `referenceProxy` | bool | `false` | Hide in-module call targets and `newobj` allocations behind masked `_ftn`/`_fm` pointer tables, factories, arg permutation/dummy `int` args, and `.cctor`-safe internal user-type dispersal. |
| `proxyExternalCalls` | bool | `false` | Also proxy selected out-of-module calls. Ignored unless `referenceProxy` is true. |
| `methodEncryption` | bool | `false` | v2 CSPRNG ARX stream cipher over method IL (including generic types and generic methods) and encrypted RVA table with memory scrubbing (Windows `VirtualProtect`, or all 4 native RIDs via `jitHookMethodEncryption`; `Default` profile only). |
| `lazyMethodEncryption` | bool | `false` | When `methodEncryption` is true, decrypt each type's methods lazily in its `.cctor` instead of all at module load. Falls back to module-init on libraries. |
| `jitHookMethodEncryption` | bool | `false` | When `methodEncryption` is true and native packing is enabled (`win-x64`, `win-arm64`, `linux-x64`, or `osx-arm64`), keep method IL encrypted in memory and decrypt on demand inside `Obfy.NativeHost`'s `ICorJitCompiler::compileMethod` hook (`OJT1` overlay). Supersedes `lazyMethodEncryption`; falls back to managed `methodEncryption` otherwise. |
| `antiMetadataAnalysis` | bool | `false` | Scrub DOS stub and COFF/linker fingerprints, randomize PE section names (preserving `.rsrc`), scrub BSJB padding, and inject a decoy non-standard CLI metadata stream. `Default` profile only (skipped for Webcil). |
| `nativeOffload` | bool | `false` | Experimental opt-in pre-JIT native offloading for eligible pure static primitive integer/`bool`/`char`/`nint`/scalar `float`/`double` leaf methods using encrypted Win64, SysV AMD64, and/or ARM64 (AAPCS64) blobs mapped into strict `W^X` memory. `Default` profile only. |
| `nativeOffloadAbi` | enum | `"All"` | Target native ABI(s) when `nativeOffload` is true: `"All"` (Win64 + SysV AMD64 + ARM64), `"Win64"`, `"SysVAmd64"`, or `"Arm64"`. Single-ABI targeting omits unused code blobs, hashes, and P/Invokes. |
| `nativeOffloadTargetMode` | enum | `"All"` | Selects all eligible leaf methods (`"All"`) or only methods/types marked with `[ObfyNativeOffload]` / `[ObfyInclude(ObfyFeature.NativeOffload)]` or matching `inclusions.rules` (`"AttributedOnly"`). |
| `methodEncryptionTargetMode` | enum | `"All"` | Selects all eligible methods (`"All"`) or only methods/types marked with `[ObfyEncryptMethod]` / `[ObfyInclude(ObfyFeature.MethodEncryption)]` or matching `inclusions.rules` (`"AttributedOnly"`). |

**antiTamper Settings:**

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `antiTamper.enabled` | bool | `false` | Enable anti-tampering protection (Authenticode-safe SHA-256, `OBF-016` key bridge, host digest forwarding on packed apps). Gated off `NativeAot` / `UnityIl2Cpp` / `BlazorWasm`. |
| `antiTamper.checkEntryPoint` | bool | `true` | Verify integrity at entry point |
| `antiTamper.checkModuleInitializer` | bool | `true` | Verify integrity at module init |
| `antiTamper.verifyInMemoryIl` | bool | `false` | Also verify in-memory IL integrity hashes against runtime hooking or memory patching. |

**antiDecompiler Settings:**

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `antiDecompiler.enabled` | bool | `false` | Enable anti-decompiler protection (live-method `Filter`/`endfilter` traps + dead `Switch` loops, plus options below) |
| `antiDecompiler.injectJunkTypes` | bool | `true` | Inject decoy types with dead code |
| `antiDecompiler.addSuppressIldasmAttribute` | bool | `true` | Add legacy `SuppressIldasm` attribute |
| `antiDecompiler.addDecoyAttributes` | bool | `true` | Inject pinned `ConfusedByAttribute` / `DotfuscatorAttribute` (name-based detector bait; does not block de4dot) |
| `antiDecompiler.junkTypeCount` | int | `5` | Number of junk types to inject (1-50) |
| `antiDecompiler.junkMethodsPerType` | int | `3` | Junk methods per type (1-20) |

**rasp Settings (Application-Aware RASP Callbacks & Shelf-Life Expiration):**

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `rasp.debugCallback` | string \| null | `null` | Optional static callback (`Namespace.Type.Method` or `Type.Method`) invoked on anti-debug detection. Overrides `[ObfyRaspCallback(ObfyRaspEvent.Debug)]`. Ignored unless `antiDebug` is true. |
| `rasp.tamperCallback` | string \| null | `null` | Optional static callback invoked on anti-tamper detection (on-disk, host digest, and in-memory IL paths). Overrides `[ObfyRaspCallback(ObfyRaspEvent.Tamper)]`. Ignored unless `antiTamper.enabled` is true. |
| `rasp.expirationCallback` | string \| null | `null` | Optional static callback invoked when `expirationDateUtc` has passed or a 24h clock rollback is detected. Overrides `[ObfyRaspCallback(ObfyRaspEvent.Expiration)]`. |
| `rasp.expirationWarningCallback` | string \| null | `null` | Optional static callback (`void()` or `void(int daysRemaining)`) invoked once per process when within `expirationWarningDays` of `expirationDateUtc`. |
| `rasp.suppressDefaultAction` | bool | `false` | When `true` and a `void` RASP callback is configured, suppress default termination/exception after the callback returns. Callbacks returning `bool` control suppression per call (`true` = suppress). |
| `rasp.expirationDateUtc` | string \| null | `null` | Optional ISO-8601 UTC expiration date or timestamp (e.g. `"2027-01-31"` or `"2027-01-31T23:59:59Z"`). Enables opt-in `ShelfLife` checks across all 4 runtime profiles (`Default`, `NativeAot`, `UnityIl2Cpp`, `BlazorWasm`). |
| `rasp.expirationWarningDays` | int | `0` | Number of days (0–365) before `expirationDateUtc` during which `expirationWarningCallback` fires without blocking execution. |
| `rasp.checkExpirationAtEntryPoint` | bool | `true` | Inject shelf-life expiration check at the assembly entry point when `expirationDateUtc` is set. |
| `rasp.checkExpirationAtModuleInitializer` | bool | `true` | Inject shelf-life expiration check at `<Module>.cctor` when `expirationDateUtc` is set. |
| `rasp.checkClockRollback` | bool | `true` | Treat system clocks rolled back more than 24 hours before the obfuscation build timestamp as expired (automatically omitted with a warning when `reproducible` / `seed` is active). |

### metadata

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `removeDebugInfo` | bool | `true` | Remove PDB references, debug symbols, and `DebuggableAttribute` |
| `removeAttributes` | bool | `true` | Remove 14 named compiler and debugger attributes (`CompilerGenerated`, `AsyncStateMachine`, `AsyncIteratorStateMachine`, `IteratorStateMachine`, `TupleElementNames`, `DebuggerNonUserCode`, `DebuggerStepThrough`, `DebuggerHidden`, `DebuggerDisplay`, `DebuggerBrowsable`, `DebuggerTypeProxy`, `DebuggerVisualizer`, `SuppressMessage`, `GeneratedCode`). Your own attributes are kept. |
| `stripDocumentation` | bool | `true` | Strip XML documentation |
| `stripAssemblyMetadata` | bool | `false` | Strip 8 assembly-level informational metadata attributes (`Company`, `Product`, `Configuration`, `InformationalVersion`, `Description`, `Copyright`, `Trademark`, `Metadata`). |
| `stripParameterNames` | bool | `false` | Clear `ParamDef.Name` metadata on non-public, non-virtual methods. |
| `pruneUnusedMetadata` | bool | `false` | Conservatively prune unreachable internal/private types and methods. |
| `stripNullabilityAttributes` | bool | `false` | Strip compiler-generated `NullableAttribute` and `NullableContextAttribute` annotations (split out from `removeAttributes`). |
| `emitPrivatePdb` | bool | `false` | Emit a remapped private Portable PDB matching the obfuscated assembly's final `MethodDef` tokens and IL offsets when a sibling input `.pdb` is present. Strips `DebuggableAttribute` and stores only the filename (never local paths) in the public PE's CodeView record for private symbol-server matching. |
| `privatePdbDirectory` | string? | `null` | Optional separate directory where private PDBs are written as `<AssemblyName>.pdb`. When omitted, writes `<AssemblyName>.private.pdb` next to the output assembly so the CLR does not load it automatically. |
| `stripObfyAttributes` | bool | `true` | Strip `Obfy.Attributes.*` custom attributes and unreferenced `Obfy.Attributes` assembly references after obfuscation so protected binaries carry zero Obfy markers and do not require `Obfy.Attributes.dll` at runtime. |

### assemblyMerge

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `false` | Enable assembly merging. On the command line this is the same as `--merge`: two or more input assemblies are merged into one. With a single input the setting is ignored (a warning is printed) |
| `internalize` | bool | `true` | Make merged types internal (improves obfuscation). `--internalize` on the command line overrides it only when typed |
| `preserveDebugInfo` | bool | `false` | Preserve debug information in merged assembly |
| `searchDirectories` | string[] | `[]` | Additional directories to search for dependencies |
| `excludePatterns` | string[] | `[]` | Assembly patterns to exclude from merging (e.g., `System.*`) |

**Use Cases:**

| Scenario | Configuration |
|----------|---------------|
| Merge app + libraries | `"enabled": true, "internalize": true` |
| Keep public APIs exposed | `"enabled": true, "internalize": false` |
| Exclude framework assemblies | `"excludePatterns": ["System.*", "Microsoft.*"]` |

### dependencyEmbedding

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `false` | Pack sibling `{AssemblyRef.Name}.dll` files as `Obfy.Embedded.*` resources and load via AssemblyResolve |
| `includePatterns` | string[] | `["*.dll"]` | File-name globs to include (empty means all) |
| `excludePatterns` | string[] | `["*.resources.dll"]` | File-name globs to skip (satellites). Exclude wins. |

Disabled automatically on `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`. Only files next to the input are packed.

**Use Cases:**

| Scenario | Configuration |
|----------|---------------|
| Embed sibling libraries | `"enabled": true` |
| Skip satellite assemblies | `"excludePatterns": ["*.resources.dll"]` (the default) |

### inclusions

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `namespaces` | string[] | `[]` | Namespace patterns to allow (wildcards `*`, `?`) |
| `types` | string[] | `[]` | Type name patterns to allow |
| `methods` | string[] | `[]` | Method name patterns to allow |
| `rules` | MemberSelectorRule[] | `[]` | Metadata-aware inclusion rules matching `hasAttribute`, `inheritsFrom`, `implements`, `visibility` (`Public` / `Internal` / `Protected` / `Private` / `NonPublic`), `namespace`, `type`, `member`, `returnType`, and optional `features` scope |

Empty lists mean no allow-list. When any list is non-empty, only matching namespaces, types, or methods are candidates (OR). A method-only list still visits types that contain a matching method. Honored by renaming, control flow, strings, and constants. Exclusions still apply.

### exclusions

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `namespaces` | string[] | `[]` | Namespace patterns to exclude |
| `types` | string[] | `[]` | Type name patterns to exclude |
| `methods` | string[] | `[]` | Method name patterns to exclude |
| `attributes` | string[] | See below | Attributes marking excluded members |
| `rules` | MemberSelectorRule[] | `[]` | Metadata-aware exclusion rules matching `hasAttribute`, `inheritsFrom`, `implements`, `visibility`, `namespace`, `type`, `member`, `returnType`, and optional `features` scope (e.g. `["renaming", "pruning"]`) |

**Default Excluded Attributes:**
- `SerializableAttribute`
- `DataContractAttribute`
- `DataMemberAttribute`
- `JsonPropertyNameAttribute`
- `JsonPropertyAttribute`
- `XmlElementAttribute`
- `XmlAttributeAttribute`

**Metadata-Aware Selector Rules (`inclusions.rules` / `exclusions.rules`):**

Each rule matches when all specified (non-null) predicates hold (`hasAttribute`, `inheritsFrom`, `implements`, `visibility`, `namespace`, `type`, `member`, `returnType`). An empty `features` array applies to all passes; specifying feature names (e.g. `["renaming", "pruning"]`, `["virtualization"]`, `["nativeoffload"]`) scopes the rule to those passes only:

```json
{
  "exclusions": {
    "rules": [
      {
        "implements": "MyApp.IPlugin",
        "visibility": "Public",
        "features": ["renaming", "pruning"]
      }
    ]
  },
  "inclusions": {
    "rules": [
      {
        "hasAttribute": "MyApp.CriticalLogicAttribute",
        "features": ["virtualization"]
      }
    ]
  }
}
```

### watermark

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `false` | Embed a customer/build identifier. Requires a non-whitespace `id`. |
| `id` | string | `""` | Identifier stored in `WatermarkAttribute` (plaintext) or encrypted inside the steganographic `HasFieldRVA` payload. Trimmed on validate. Do not put secrets in `id`. |
| `steganographic` | bool | `false` | Omit `WatermarkAttribute` and embed an HMAC-SHA256-authenticated, salted-XOR-encrypted payload inside an opaque `HasFieldRVA` static field whose holder type is renamed. |

Opt-in; not flipped by level presets. CLI: `--watermark-id`. The desktop app has a Watermark entry on the Protection screen.

### runtimeProfile

| Value | Effect |
|-------|--------|
| `Default` | All protections as configured |
| `NativeAot` | Disables `unmanagedStrings`, `methodEncryption`, `jitHookMethodEncryption`, `antiDump`, `antiMetadataAnalysis`, `nativeOffload`, `antiTamper`, `dependencyEmbedding`, and `packing` (incl. `selfContained`). `virtualization` stays **on** using reflection-free static IL dispatch; `antiDebug` stays **on** without native P/Invoke. Warns if `rewriteXaml` is enabled (`.xbf` not rewritten). |
| `UnityIl2Cpp` | Same PE/runtime gating as `NativeAot`, plus disables `rewriteXaml` with a warning. Emits/merges `link.xml` (`UnityLinkXmlGenerator`) for injected helpers; Unity wizard also excludes `UnityEngine`, `UnityEngine.*`, `Unity`, and `Unity.*`. |
| `BlazorWasm` | Same gating as `UnityIl2Cpp` (no `AppDomain.AssemblyResolve`, `VirtualProtect`, or native P/Invoke); automatically downgrades `Aes256` to `Xor` (with warning) and emits compacted `#~` tables for browser-wasm compatibility. `virtualization` stays **on** using reflection-free static IL dispatch. Native Webcil (`.wasm`) container read/write is built in. |

`RuntimeProfileGating.Apply` disables the gated options on the working clone at run time and logs a warning for each while keeping stored configuration values intact.

### signing

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `false` | Re-sign the output after obfuscation |
| `keyFile` | string \| null | `null` | Path to `.snk`, `.pfx`, or `.p12` |
| `passwordEnvironmentVariable` | string \| null | `null` | Name of the env var that holds the PFX password. **Required for `.pfx`/`.p12`**; unused for `.snk`. Empty PFX passwords are not supported. |

Signing runs after PE patches (`MethodEncryptionPePostProcessor`, `AntiMetadataPePostProcessor`, `AntiTamperPePostProcessor`) by refreshing the strong-name blob in place. The run fails if signing is enabled and the key cannot be applied.

### incremental

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `false` | Skip re-obfuscation when the Obfy build, input file, and settings JSON are unchanged and the output is still the file the last run wrote |

Cache file: `{outputPath}.obfycache`, a small JSON file. It holds the key (SHA-256 of the Obfy.Core build identity, the input bytes, the serialized settings, and the signing key file and embedded dependency bytes when those are in use); the statistics of the run that wrote the output; three counts (symbol-map entries, skipped items, warnings); and the length and SHA-256 of the output file and, for a packed output, of its `{name}.runtimeconfig.json` (native RIDs) or its managed `{name}.launcher.exe` plus `.runtimeconfig.json` (`portable`), plus local-runtime `hostfxr` fingerprinting when `packing.selfContained` is enabled. It holds numbers and hashes only: no names, paths or code, and never the symbol map, which lists the original names. The key is the cache identity only. It is not the native packing key.

A hit needs the key to match and every fingerprinted file to still match. A different Obfy build, input or setting is a miss. So is an output (or launcher file) that was replaced, edited or removed since the cache was written, for example the unprotected original copied over it by a build, and so is a locked, damaged or older-layout cache file: the run is done again, never an error. The most common legitimate case is changing the protected output after the run: Authenticode-signing it, or a post-build step that touches it, makes the next incremental run build it again. A hit returns the statistics of the run that wrote the output and says so (`Incremental: reused cached output`). It also says how many items that run skipped and how many warnings it raised, because their text is not kept.

When the caller needs the symbol map or a report, a hit is not taken if the cached run renamed symbols, and the result says why: the CLI's `--map` needs the map, `--report` needs the map and also the skipped items and warnings (so it also rebuilds when the cached run had any). The desktop app builds a report from every run and lists the symbols on its Results screen, so it asks for both: there the output is rebuilt whenever the cached run renamed symbols, skipped items or raised warnings, and the option only saves time when renaming is off and the run was clean.

The cache applies to a single assembly or a merge only. Closed-set (several assemblies, a solution or a project), source-file and directory runs do not use it: with `enabled` on, such a run says so once in a warning (`Incremental cache not used: it covers a single assembly or a merge, not a closed set (...)`, or `... not C# source (...)`; in a closed set it is on the first module's result) and obfuscates everything, and the desktop app shows the warning in its log. It is not used when the output replaces the input (`obfy app.dll -o <folder of app.dll>`); the run says so once. Written only after a successful write (including a successful pack). The entry is written to a temporary file next to the cache file and moved into place, so a crash in the middle of the write, or two runs on the same output, never leave a truncated entry, and an earlier valid entry survives a write that fails; a cache that cannot be written is a warning, not an error. Off in every preset. CLI: `--incremental` turns `enabled` on; cache path and packing extras stay in the config.

### virtualization

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `false` | Replace eligible methods with a bytecode interpreter stub. Enable with `--virtualize`. |
| `maxMethods` | int | `32` | Maximum methods to virtualize (1–256). Out of range fails the run (does not clamp). |
| `nativeVm` | bool | `false` | When `true` alongside native packing (`Default` profile + native `rid`), executes the 125-opcode VM interpreter core inside `Obfy.NativeHost` (`vm_core.c`) and strips the managed interpreter loop and bytecode/EH tables from the PE into an AES-256-GCM `ONV1` overlay. Enable with `--native-vm`. |
| `targetMode` | enum | `"All"` | Selects all eligible methods up to `maxMethods` (`"All"`) or only methods/types marked with `[ObfyVirtualize]` / `[ObfyInclude(ObfyFeature.Virtualization)]` or matching `inclusions.rules` (`"AttributedOnly"`). |

Uses **reflection-free static IL dispatch across all 4 runtime profiles** (`Default`, `NativeAot`, `UnityIl2Cpp`, `BlazorWasm`, restricting targets to statically dispatchable members on AOT/Unity/Blazor). Supports 125 VM opcodes, `catch`/`finally`/`fault`/`filter` EH (`catch ... when` + `endfilter`), reference-type instance `.ctor` (with base/this prologue splitting), `Nullable<T>`, `IntPtr`/`UIntPtr` (`nint`/`nuint`), closed & direct open generics (`!0`/`!!0`), custom structs (copy-on-write), `byref` (`ref`/`out`) parameters/locals, `switch`, encrypted pools, fused superoperators, `OBF-016` key binding, Tier-3+ handler cloning/diversification with live-state decoy traps, and a basic-block instruction-dependent rolling bytecode keystream. Skips `.cctor`, `ref struct`/byreflike (`Span<T>`), `byref` returns, and compound open generics. Off in every preset. Deterrent, not confidentiality.

### packing

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `enabled` | bool | `false` | After save, pack the output. Off in every preset. Config-only (no `--pack`). |
| `rid` | string | `"win-x64"` | `win-x64`, `win-arm64`, `linux-x64`, or `osx-arm64` emit a native CLR-host stub replacing the PE; `portable` writes the managed `{name}.launcher.exe` beside the PE. Unknown values fail validation. |
| `hostPath` | string \| null | `null` | Optional path to a custom or pre-built native host binary. Overrides `OBFY_NATIVE_HOST_PATH` and embedded native host resources. |
| `selfContained` | bool | `false` | Configure the native host to resolve a bundled .NET runtime strictly from app-local locations and fail closed instead of using a machine-wide runtime. Requires a native `rid`. |
| `singleFileBundle` | bool | `false` | When `true` alongside `selfContained` and a native `rid`, embeds a SHA-256-authenticated, DEFLATE-compressed `OBB1`/`OBR1` .NET runtime archive directly inside the native executable and extracts it once on first launch into a content-addressed local cache instead of staging an adjacent `runtime/` folder. |
| `polymorphicKeySchedule` | bool | `false` | When `true` alongside native packing, embeds a unique per-build 64-byte randomized 16-instruction ARX/odd-mul/affine-S-box key-schedule bytecode program authenticated in AES-256-GCM AAD (`OBFY_FLAG_POLY_KDF`). Enable via config or `--polymorphic-host`. |
| `runtimeRoot` | string \| null | `null` | Optional path to a self-contained runtime directory (flat publish output or `dotnet_root` layout with `host/fxr` and `shared`). When omitted, Obfy probes the input directory and its `runtime/` subdirectory. |

See [Packing (multi-RID native host & portable launcher)](#packing-multi-rid-native-host--portable-launcher) below.

### reproducible & seed

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `reproducible` | bool | `false` | Enable deterministic reproducible builds via `ObfyRandom` (SHA-256-CTR stream, deterministic MVIDs, zeroed COFF `TimeDateStamp`, ordinally sorted symbol maps). Auto-seeds from input SHA-256 fingerprints when `seed` is omitted. CLI: `--reproducible`. |
| `seed` | string \| null | `null` | Optional explicit deterministic seed string (e.g. commit SHA or version). Automatically enables `reproducible`. CLI: `--seed`. |

## Example Configurations

### Library with Public API

```json
{
  "level": "standard",
  "symbolRenaming": {
    "enabled": true,
    "preservePublicApi": true
  },
  "exclusions": {
    "namespaces": ["MyLibrary.PublicApi.*"]
  }
}
```

### Console Application

```json
{
  "level": "aggressive",
  "protection": {
    "antiDebug": true,
    "antiTamper": { "enabled": true }
  }
}
```

### Web API with Serialization

JSON/XML property attributes are excluded from renaming by default. A provided `attributes` array **replaces** the constructor defaults (it does not merge). Include the defaults plus extras:

```json
{
  "level": "standard",
  "exclusions": {
    "attributes": [
      "SerializableAttribute",
      "DataContractAttribute",
      "DataMemberAttribute",
      "JsonPropertyNameAttribute",
      "JsonPropertyAttribute",
      "XmlElementAttribute",
      "XmlAttributeAttribute",
      "ProtoMemberAttribute"
    ]
  }
}
```

### Maximum Obfuscation

```json
{
  "level": "aggressive",
  "stringEncryption": {
    "enabled": true,
    "algorithm": "Aes256",
    "minStringLength": 1
  },
  "constantEncryption": {
    "enabled": true,
    "algorithm": "Xor",
    "integerThreshold": 0,
    "longThreshold": 0,
    "skipCommonFloats": false,
    "skipCommonDoubles": false
  },
  "resourceEncryption": {
    "enabled": true,
    "algorithm": "Aes256",
    "excludePatterns": ["*.resources", "Obfy.Embedded.*"]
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
    "antiDebug": true,
    "antiTamper": { "enabled": true },
    "antiDecompiler": {
      "enabled": true,
      "junkTypeCount": 10,
      "junkMethodsPerType": 5
    },
    "antiDump": true,
    "referenceProxy": true,
    "methodEncryption": true
  },
  "metadata": {
    "removeDebugInfo": true,
    "removeAttributes": true,
    "stripDocumentation": true
  }
}
```

## Pre-JIT Native Offloading

`protection.nativeOffload` is an experimental opt-in pass (default `false`; **off** in every preset) available on `RuntimeProfile.Default` only. It compiles eligible pure static primitive integer/`bool`/`char`/`nint`/scalar `float`/`double` leaf methods (`>= 3` IL instructions, `<= 8` parameters or `<= 7` with `div`/`rem` fault propagation, `<= 4096`-byte stack frame, no EH) ahead of time into position-independent **Win64, SysV AMD64, and/or ARM64 (AAPCS64)** machine code using pure-C# compilers (`X64Assembler` + `IlToX64Compiler`, `Arm64Assembler` + `IlToArm64Compiler`, controlled by `protection.nativeOffloadAbi` and `protection.nativeOffloadTargetMode`). Blobs are stored encrypted in a `HasFieldRVA` buffer (key-bound to `AntiTamper` when active) with SHA-256 verification, mapped into strict `W^X` (`RW → RX`) memory at runtime, and invoked through blittable unmanaged `calli` stubs. Gated off `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm` with a warning. Deterrent, not confidentiality. See [Techniques](Techniques.md#pre-jit-native-offloading-nativeoffload).

## Virtualization (IL interpreter)

`virtualization.enabled` is **off** in every preset. Enable with `--virtualize`, `--native-vm`, the **Virtualization** switch on the desktop Protection screen, or the config flag. When true, Obfy replaces selected eligible **instance, static, generic, and reference-type constructor** methods with a bytecode interpreter stub using **reflection-free static IL dispatch across all four runtime profiles** (`Default`, `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm`), or—when `virtualization.nativeVm: true` alongside native packing—offloads the 125-opcode interpreter core and bytecode into `Obfy.NativeHost` (`vm_core.c`, AES-256-GCM `ONV1` overlay).

- **Supported:** instances/statics, reference-type `.ctor` (with base/this prologue splitting), `Nullable<T>`, `IntPtr`/`UIntPtr` (`nint`/`nuint`), `switch`, objects, calls, `callvirt`, `constrained.`, fields, `newobj`, `ldstr`, `i4`/`i8`/`r4`/`r8` arithmetic, locals/args, comparisons, branches, arrays, `catch`/`finally`/`fault`/`filter` EH (`catch ... when` + `endfilter`), closed & direct open generics (`!0`/`!!0`), custom structs (copy-on-write value semantics), and `byref` (`ref`/`out`) parameters/locals.
- **Hardening:** Encrypted constant/string/member pools, fused superoperators, `OBF-016` integrity-bridge binding, basic-block rolling bytecode keystream (`InitRoll`/`MixRoll`/`SyncRoll`), Tier-3+ polymorphic Approach-B `Switch` handler cloning/diversification with live-state decoy traps, scrambled static dispatch tables, and optional native-hosted C11 execution (`nativeVm`) stripping the managed loop and bytecode from the inner PE.
- **Skipped (original IL is kept):** static constructors (`.cctor`), `ref struct` / byreflike (`Span<T>` / `ReadOnlySpan<T>`), `byref` returns, compound open generics, inaccessible members, stack/index limits, methods offloaded by `NativeOffload`, and members not statically dispatchable on non-`Default` profiles.

Methods that cannot be encoded stay native and are reported as skipped. A warning is emitted when the feature is on but nothing was encoded, or when `maxMethods` truncates the set. `maxMethods` out of range (not 1–256) fails the run. Deterrent, not confidentiality.

## Packing (multi-RID native host & portable launcher)

`packing.enabled` is a delivery option, not a protection level. It is **off** in every preset. Config-only; there is no `--pack` flag (though `--polymorphic-host` and `--native-vm` enable their respective native-host options).

Supported `packing.rid` values: `win-x64` (default), `win-arm64`, `linux-x64`, `osx-arm64`, and `portable`.

When `enabled` is true and `rid` is a native RID (`win-x64`, `win-arm64`, `linux-x64`, or `osx-arm64`):

- The file at the output path is an unmanaged binary (PE32+, ELF64, or Mach-O 64-bit; no CLR directory). POSIX outputs are extensionless; macOS strips `LC_CODE_SIGNATURE`, extends `__LINKEDIT`, and applies ad-hoc codesign.
- The obfuscated assembly is **AES-256-GCM** ciphertext inside a **v3 148-byte overlay** (`OBP1`, version 3, AAD-authenticated header) with an encrypted embedded `BOOTSTRAP`, `.runtimeconfig.json` SHA-256 TOCTOU lock, optional per-build randomized 64-byte key-schedule bytecode (`polymorphicKeySchedule` / `--polymorphic-host`), and **host digest forwarding** to `AntiTamper`.
- There is no sibling `{name}.launcher.exe` and no second managed PE of the user assembly.
- A sibling `{name}.runtimeconfig.json` is written. Framework-dependent by default; set `selfContained: true` (with optional `runtimeRoot`) to stage an app-local `dotnet_root` layout that clears `DOTNET_ROOT*`, sets `DOTNET_MULTILEVEL_LOOKUP=0`, and **fails closed** rather than using a machine-wide runtime—or add `singleFileBundle: true` to embed the compressed, SHA-256-authenticated runtime archive (`OBB1`/`OBR1`) directly inside the native executable for single-file distribution with one-time extraction to a local cache.
- Set `hostPath` to supply a custom or pre-built native host binary (overrides `OBFY_NATIVE_HOST_PATH` and embedded resources).
- Combine with `protection.jitHookMethodEncryption: true` on **any of the 4 native RIDs** (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`) to keep method IL encrypted in memory and decrypt per method inside `Obfy.NativeHost`'s `ICorJitCompiler::compileMethod` hook (`OJT1` overlay), and/or `virtualization.nativeVm: true` to execute the 125-opcode VM interpreter inside `vm_core.c` (`ONV1` overlay).

When `rid` is `portable`:

- `{name}.launcher.exe` — 5-stage Deflate-compressed, AES-256-GCM-encrypted, self-obfuscated managed launcher (`ManagedLauncherPacker`, run with `dotnet`)
- `{name}.launcher.runtimeconfig.json`
- The original obfuscated file is not replaced.

Packing requires an entry point; class libraries fail the run with `Packing failed: ...`. Native hosts require a `.NET 8+` payload (`Microsoft.NETCore.App`). Source inputs skip packing with a warning. `NativeAot`, `UnityIl2Cpp`, and `BlazorWasm` turn packing off with a warning. Closed-set / solution / multi-assembly runs pack each entry-point output and leave libraries managed. Merge packs the merged entry-point assembly. Signing hashes the managed PE **before** pack, so native binaries are not strong-named. Runtimeconfig TFM prefers the assembly `TargetFrameworkAttribute` (then the input sibling JSON), otherwise the Obfy process version.

Packing hides the managed PE on disk; the decryption key shares live in the binary. Anyone who runs or inspects the output can recover IL. This is obfuscation, not confidentiality.

## Generating Configuration Files

```bash
# Generate standard configuration
obfy config generate -o obfy.json

# Generate aggressive configuration
obfy config generate -l aggressive -o obfy-aggressive.json

# Generate minimal configuration
obfy config generate -l minimal -o obfy-minimal.json
```

Generated files use PascalCase enum names (`"Standard"`, `"Aes256"`, `"Switch"`) and omit null `signing.keyFile` / `passwordEnvironmentVariable`. They include the fully resolved flags for the requested level.

Generated files include a `$schema` property pointing at `https://raw.githubusercontent.com/mortenbrudvik/Obfy/main/schemas/obfy.schema.json` for editor validation.

## See Also

- [CLI Reference](CLI.md) - Command-line options
- [Techniques](Techniques.md) - How each technique works
- [Advanced](Advanced.md) - Exclusion patterns and best practices
