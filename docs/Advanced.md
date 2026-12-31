# Advanced Usage

Exclusion rules, best practices, and troubleshooting for Obfy.

## `[Obfuscation]` attribute

Obfy honors `System.Reflection.ObfuscationAttribute` on types and members for **assembly** obfuscation (renaming, control flow, strings, constants, plus `Feature=all` for method encryption, reference proxy, anti-debug, native offload, and virtualization). In **source mode** (6 Roslyn passes), `ObfuscationAttribute` is honored across `SourceSymbolRenamer` (`renaming`), `SourceControlFlowObfuscator` (`controlflow`), `SourceStringEncryptor` (`strings`), `SourceConstantEncryptor` (`constants`), and `SourceAntiDebug` (`all`). `SourceMetadataRemoval` strips XML doc comments, code comments, and `#region` directives directly without per-member `[Obfuscation]` filtering.

```csharp
[Obfuscation(Exclude = true)]
public class License { }

[Obfuscation(Exclude = true, Feature = "renaming")]
public class Dto { }

[Obfuscation(Exclude = true, Feature = "strings")]
public string GetSecret() => "plain";
```

Supported `Feature` values: `all` (default), `renaming` (`rename`, `symbols`), `controlflow` (`cf`, `control-flow`), `strings` (`stringencryption`), `constants` (`constantencryption`). Unknown features are ignored and recorded as a report warning.

Type-level `ApplyToMembers` (default true) applies the directive to members. `[Obfuscation(Exclude = true, ApplyToMembers = false)]` keeps the type name and still obfuscates members. A member-level `Exclude` value wins over the declaring type.

Optional allow-list (`inclusions`) in `obfy.json`: when any pattern is set, only matching namespaces, types, **or** methods are candidates for renaming, control flow, strings, and constants (exclusions still apply). A method-only list still visits types that contain a matching method.

## Exclusion Rules

Exclusions prevent specific code from being obfuscated.

### Namespace Patterns

Exclude entire namespaces or namespace hierarchies.

```json
{
  "exclusions": {
    "namespaces": [
      "MyApp.PublicApi",
      "MyApp.Models.*",
      "System.*"
    ]
  }
}
```

**Pattern Syntax:**
- `MyApp.Api` - Exact namespace match
- `MyApp.Api.*` - Child namespaces (`MyApp.Api.Foo`); does **not** match `MyApp.Api` itself
- `*Models*` - Any namespace containing "Models"

### Type Patterns

Exclude specific types by name.

```json
{
  "exclusions": {
    "types": [
      "Program",
      "Startup",
      "*Controller",
      "*ViewModel"
    ]
  }
}
```

**Pattern Syntax:**
- `MyClass` - Exact type name
- `*Service` - Types ending with "Service"
- `*Base*` - Types containing "Base"

### Method Patterns

Exclude specific methods by name.

```json
{
  "exclusions": {
    "methods": [
      "Main",
      "Configure*",
      "On*"
    ]
  }
}
```

### Attribute-Based Exclusions

Type-level attributes such as `Serializable` skip the type for renaming, strings, constants, and control flow. Member-level attributes (`JsonPropertyName`, `JsonProperty`, `XmlElement`, `XmlAttribute`) currently skip **symbol renaming** of that member only.

> **Important:** Specifying `exclusions.attributes` **replaces** the 7-item default list below (it does not merge). Include the defaults alongside any custom attributes you add.

```json
{
  "exclusions": {
    "attributes": [
      "SerializableAttribute",
      "DataContractAttribute",
      "DataMemberAttribute",
      "JsonPropertyNameAttribute",
      "JsonPropertyAttribute",
      "XmlElementAttribute",
      "XmlAttributeAttribute"
    ]
  }
}
```

**Default Excluded Attributes (all 7):**
- `SerializableAttribute` - Binary serialization
- `DataContractAttribute` / `DataMemberAttribute` - WCF serialization
- `JsonPropertyNameAttribute` - System.Text.Json
- `JsonPropertyAttribute` - JSON.NET
- `XmlElementAttribute` / `XmlAttributeAttribute` - XML serialization

`ComVisible(true)` types, methods, fields, properties, and events are never renamed. Only an explicit `[ComVisible(true)]` is checked (assembly-level COM visibility is not inferred).

Set `symbolRenaming.preserveXaml` (the Protection screen of the desktop app, or the config file) to keep public instance properties on types that look XAML-bindable: name ends with `ViewModel` or `View`, implements `INotifyPropertyChanged`, declares `DependencyProperty` fields, or has a resolvable base whose name contains `DependencyObject`. Framework WPF bases often fail to resolve, so prefer the `*ViewModel` suffix. Because `preserveXaml` protects those public properties only and does **not** scan compiled XAML/BAML, types referenced by XAML `x:Class` (for example `MainWindow` or `App`) still need manual `exclusions.types` entries.

Alternatively, opt into **`symbolRenaming.rewriteXaml`** (default `false`; WPF and MAUI `.xaml`): rewrites compiled WPF BAML (`*.g.resources`) binary records, embedded `.xaml` resources, `[XmlnsDefinition]` multi-namespace mappings, and matching `DependencyProperty` / routed-event / `INotifyPropertyChanged` / `[CallerMemberName]` IL string literals to follow renamed symbols. WinUI `.xbf` binary resources are not rewritten and should stay on `preserveXaml` / explicit exclusions.

**Common Additions:**
- `ProtoMemberAttribute` - protobuf-net

### Automatic Exclusions

These apply to **symbol renaming** (constructors are also skipped by control-flow flatten). String and constant encryption still visit constructors and `Main`.

- **Pinned attribute types**: `Obfy.Runtime.WatermarkAttribute` and the global `ConfusedByAttribute` and `DotfuscatorAttribute` decoys keep their name, members and namespace
- **Constructors**: `.ctor`, `.cctor`
- **Module entry point**: preserved by default; opt into **`symbolRenaming.renameEntryPoint`** to rename the entry point method and its declaring type when not excluded or kept by `preservePublicApi` (the CLR binds entry points by metadata token rather than name)
- **Virtual methods**: overrides, interface implementations, finalizers and delegate `Invoke` are preserved by default; opt into **`symbolRenaming.renameInternalVirtuals`** to cohesively rename internal virtual, override, and interface method families with no external or unresolved base/interface links
- **Interface implementations** (external or unresolved; closed internal families follow `renameInternalVirtuals`)
- **Literal fields**: `const` fields
- **Platform rename-only exclusions (`PlatformExclusions`)**: on `UnityIl2Cpp`, serialized fields (`[SerializeField]`) and Unity lifecycle callbacks (`Awake`, `Start`, `Update`, etc.) on `MonoBehaviour`/`ScriptableObject` subclasses are kept by name while method bodies stay protected; on `BlazorWasm`, `[Inject]`, `[Parameter]`, `[CascadingParameter]`, and `[JSInvokable]` members are kept by name while method bodies stay protected

Generic type/method parameters (`GenericParam`) are renamed with the rest of the assembly when eligible. The helper types Obfy injects (`Obfy.Runtime.*`: the decryptors, the anti-debug and anti-tamper checks, the virtualization interpreter) are renamed with the rest of the module, apart from the pinned attributes above. The other techniques leave them alone (string, constant and resource encryption, reference proxy, virtualization), and control flow handles them on its own terms (see [Techniques.md](Techniques.md)).

## Preserving Public API

For libraries, preserve public-facing members:

```json
{
  "symbolRenaming": {
    "enabled": true,
    "preservePublicApi": true
  }
}
```

This preserves:
- Public types
- Public methods
- Public properties
- Public fields
- Public events

Internal and private members are still renamed.

## Symbol Mapping

Generate a mapping file to debug obfuscated assemblies:

```bash
obfy MyApp.dll -o output/ --map symbols.json
```

**Map File Format:**

```json
{
  "Type:MyNamespace.MyClass": "_a",
  "Method:MyNamespace.MyClass.MyMethod(System.Void ())": "_b",
  "Field:MyNamespace.MyClass._privateField": "_c"
}
```

Keys are prefixed `Type:`, `Method:`, `Field:`, `Property:`, `Event:`, or `Namespace:`. A method key includes the signature, as in `Method:Ns.MyType.Foo(System.Void ())`. Source maps use the Roslyn symbol kind (`NamedType:`, `Parameter:`, and the others). The desktop Results tree nests members under the longest matching `Type:` name.

**Uses:**
- Decode stack traces from production
- Understand obfuscated crash reports
- Verify specific symbols were renamed

## Best Practices

### 1. Test Thoroughly

Always test obfuscated assemblies before deployment:

```bash
# Obfuscate
obfy MyApp.dll -o output/

# Run tests against obfuscated output
dotnet test output/MyApp.Tests.dll
```

### 2. Start with Standard Level

Begin with `standard` and increase protection gradually:

```bash
# Start here
obfy MyApp.dll -l standard -o output/

# If needed, increase
obfy MyApp.dll -l aggressive -o output/
```

### 3. Exclude Serialized Types

Any type that gets serialized/deserialized needs member names preserved (`JsonPropertyNameAttribute`, `JsonPropertyAttribute`, `DataContractAttribute`, `DataMemberAttribute`, `SerializableAttribute`, `XmlElementAttribute`, and `XmlAttributeAttribute` are excluded by default; if you set `exclusions.attributes`, include those defaults plus any extras because the array replaces them):

```json
{
  "exclusions": {
    "types": ["*Dto", "*Model", "*Request", "*Response"],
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

### 4. Preserve Reflection Targets

Code accessed via reflection needs exclusions:

```json
{
  "exclusions": {
    "types": ["*Plugin", "*Handler"],
    "methods": ["Invoke", "Execute", "Handle"]
  }
}
```

### 5. Handle Dependency Injection

DI frameworks often use reflection. Preserve (keeping the 7 default serialization attributes if your app also serializes models):

```json
{
  "exclusions": {
    "types": ["*Service", "*Repository", "*Factory"],
    "attributes": [
      "SerializableAttribute",
      "DataContractAttribute",
      "DataMemberAttribute",
      "JsonPropertyNameAttribute",
      "JsonPropertyAttribute",
      "XmlElementAttribute",
      "XmlAttributeAttribute",
      "InjectAttribute",
      "ServiceAttribute"
    ]
  }
}
```

### 6. Use Configuration Files

Use config files for repeatable protection *settings* across local and CI/CD runs:

```bash
# Generate base config
obfy config generate -o obfy.json

# Customize and commit to source control
# Use in CI/CD
obfy MyApp.dll -c obfy.json -o output/
```

Note that repeatable configuration does not produce byte-for-byte reproducible binaries: control flow, symbol name generation (including per-run salted hashing), encryption keys and IVs, and native packer keys use fresh randomness on every run, and no `--seed` flag is offered. To skip rebuilding unchanged single-assembly or merged outputs, pass `--incremental` (or enable `incremental.enabled`).

### 7. Obfuscate Release Builds Only

```bash
# Development
dotnet build -c Debug

# Production with obfuscation
dotnet build -c Release
obfy bin/Release/net10.0/MyApp.dll -o dist/
```

## Performance Considerations

Obfuscation passes trade runtime CPU/memory or output size for reverse-engineering cost in very different ways. The table below summarizes relative runtime and size impact across all techniques, followed by technique-specific tuning notes.

| Technique | Startup / Load Cost | Per-Call / Steady-State Cost | Output Size Impact | Main Tuning Levers |
|-----------|---------------------|------------------------------|--------------------|--------------------|
| **Symbol Renaming** | None | None | Neutral to tiny (`Sequential` / `overloadInduction` shrink `#Strings`; `Unreadable`/`Hash`/`Random` grow it slightly) | `mode`, `overloadInduction`, `renameEntryPoint`, `renameInternalVirtuals`, `rewriteXaml` |
| **Metadata Removal** | None | None | Shrinks output (drops PDB info, compiler/debugger attributes, XML docs; optional `ParamDef` names & unreachable internal types/methods) | `removeDebugInfo`, `removeAttributes`, `stripDocumentation`, `stripAssemblyMetadata`, `stripParameterNames`, `pruneUnusedMetadata`, `stripNullabilityAttributes` |
| **Watermark** | None | None | Negligible (one attribute type, or encrypted `HasFieldRVA` blob when `steganographic: true`) | `steganographic` |
| **String Encryption** | Low–moderate (`.cctor` populates encrypted `byte[][]` table; none for `inlineStrings`) | Low (cached `string[]` when `cacheStrings: true`; re-decodes per call when `cacheStrings: false`; zero central table/`Aes` for `inlineStrings`; `localloc` `sbyte*`/`char*` for `unmanagedStrings`) | Small–moderate (`<StringDecryptor>` + encrypted payloads; `inlineStrings` grows per unique literal) | `algorithm` (`Xor` salted ARX vs `Aes256`), `minStringLength`, `cacheStrings`, `inlineStrings`, `unmanagedStrings` |
| **Constant Encryption** | None in default `Xor` mode; low one-time in `Aes256` mode (`.cctor` pre-computes `_ci`/`_cl`/`_cf`/`_cd` caches) | **Zero allocations** in both modes (`Xor` is a stateless 4-round ARX register cipher with no table/cache; `Aes256` reads pre-computed `.cctor` arrays); optional Int32 binary arithmetic MBA & Int32/Int64 constant-splitting MBA adds bitwise instructions | Tiny in `Xor` (no `_d` table); moderate in `Aes256` (`<ConstantDecryptor>` + encrypted table) | `algorithm` (`Xor` default vs `Aes256`), `integerThreshold`, `longThreshold`, `skipCommonFloats`, `skipCommonDoubles`, `enableMbaExpressions` |
| **Resource Encryption** | None at module load | Low–high per load (buffers into `MemoryStream` and decrypts full resource with per-resource SHA-256 key; uncached; hashed `_h` name lookup) | Small (salted ARX or AES-256 IV/padding + `<ResourceDecryptor>`) | `algorithm`, `includePatterns` / `excludePatterns` |
| **Method IL Encryption** | Low–moderate one-time (`.cctor` calls `VirtualProtect` + decrypts v2 CSPRNG ARX stream cipher and scrubs `_blob`); deferred per type with `lazyMethodEncryption`; on-demand in `clrjit.dll` `compileMethod` hook with `jitHookMethodEncryption` | None once decrypted and JIT-compiled (per-JIT-compile decrypt/wipe in `jitHookMethodEncryption`) | Small (`<MethodCrypt>` + encrypted RVA/nonce table; `OJT1` table when JIT-hooked) | `lazyMethodEncryption`, `jitHookMethodEncryption` (`win-x64` native packing only); Windows / `Default` profile |
| **Control Flow** | None (longer JIT time on large/flattened methods) | Low–high (`OpCodes.Switch` dispatcher with shuffled blocks, XOR-delta/branchless transitions, EH-internal flattening, non-convergent live-var predicates) | Moderate–high IL growth (runtime helpers transformed when enabled; `outlineMethods` adds `[NoInlining]` helpers) | `mode` (`OpaquePredicate` < `Switch` < `Combined`), `intensity` (`0–100`), `outlineMethods` |
| **Reference Proxy** | Low (`.cctor` populates shuffled `_ftn`/`_fm` pointer tables for in-module non-virtual targets) | Low (one static `call` through permuted/dummy args + indirect pointer table or `newobj` factory; can inhibit JIT inlining) | Low–moderate (4 `<RefProxy*>` buckets + internal-type dispersal + factories) | `proxyExternalCalls` (`false` leaves BCL/third-party calls direct) |
| **Native Offload** *(opt-in experimental)* | Low one-time (`HasFieldRVA` dual-ABI blob decrypted and mapped strict `W^X` `RW -> RX`) | Near-native (unmanaged `calli` leaf call; no IL overhead; catchable `DivideByZeroException`/`OverflowException` fault propagation) | Small (Win64 + SysV AMD64 machine-code blobs) | `protection.nativeOffload` (pure static primitive integer leaf methods; `Default` x64 only) |
| **Virtualization** | Low (interpreter init + encrypted pool setup) | **Highest** (Tier-3 polymorphic Approach-B bytecode loop with 12 decoy traps, 8 superoperators, exact-size frames, cached `Ldstr`/`ReadPoolString`, and **reflection-free static IL dispatch** across all 4 profiles) | Moderate fixed VM runtime + rolling-keystream encrypted bytecode & pools | Keep `maxMethods` small (default `32`, max `256`) and target cold, sensitive methods only |
| **Anti-Debug** | Low (`.cctor` check) | Low–moderate (targeted threshold-based injection sparing property/event accessors + min-2 fallback; **500ms throttle** on deep OS/env/profiler probes; `Debugger.IsAttached` checked inline) | Small (`<AntiDebug>` + targeted `call` sites) | `antiDebugStealth` (delayed tainting + `CorruptBridge`); exclude tight hot methods via `[Obfuscation]` or `exclusions` |
| **Anti-Dump** | Very low one-time (`.cctor` wipes `MZ`, `PE\0\0`, COFF timestamps, DebugDir RVA+Size, and atomically patches `dbghelp`/`dbgcore` `MiniDumpWriteDump` on Windows x86/x64/**ARM64** + `FlushInstructionCache`) | None | Negligible (`<AntiDump>`) | Disabled on non-`Default` `runtimeProfile` |
| **Anti-Tamper** | Low–moderate one-time (SHA-256 over PE excluding `CheckSum`/`DataDirectory[4]` Authenticode; feeds `<AntiTamper>.UnmaskKey()` integrity-bound key bridge across 6 engines (`StringEncryption`, `ConstantEncryption`, `ResourceEncryption`, `NativeOffload`, `Virtualization`, and unpacked `MethodEncryption`); optional `verifyInMemoryIl` hashes up to 16 IL bodies) | None after verification (host digest forwarding closes `LoadFromStream` gap on native-packed builds) | Negligible (`<AntiTamper>` + metadata-located blob) | `checkEntryPoint`, `checkModuleInitializer`, `verifyInMemoryIl`; disabled on non-`Default` `runtimeProfile` |
| **Anti-Decompiler** | None | Negligible (live-method verifiable `filter`/dead `switch`/irreducible 2-entry loops + optional dead junk types/passive attributes) | Small–moderate (scales with `junkTypeCount * junkMethodsPerType`) | `injectJunkTypes`, `junkTypeCount` (`1–50`), `junkMethodsPerType` (`1–20`) |
| **Anti-Metadata Analysis** *(opt-in)* | None | None | Negligible (adds decoy CLI metadata heap, scrubs DOS/COFF/linker stamps, randomizes PE section names excluding `.rsrc`) | `protection.antiMetadataAnalysis` (`Default` profile only) |
| **Dependency Embedding** | None at module load | Low one-time per embedded DLL on first load (inflates `DeflateStream` payload with 512 MiB cap, salted-XOR decrypts, loads into caller `AssemblyLoadContext`) | Adds compressed size of embedded direct + transitive `Obfy.Embedded.*` resources | `includePatterns` / `excludePatterns` |
| **Packing** | Moderate one-time (**AES-256-GCM** v3 148-byte `OBP1` header, encrypted `BOOTSTRAP`, host-bound key derivation, `.runtimeconfig.json` SHA-256 check; `portable` adds Deflate + AES-256-GCM + 5-stage self-obfuscated launcher) | None after load | Native RIDs (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`) replace managed PE with host stub + encrypted overlay; `selfContained` adds/references local `runtime/` (`dotnet_root`); `portable` emits `{name}.launcher.exe` | `rid`, `selfContained`, `runtimeRoot`, `hostPath` |

### String Encryption

| Setting | Impact |
|---------|--------|
| `Aes256` | Slower first-access decryption and larger encrypted payloads, higher resistance |
| `Xor` | Salted ARX stream cipher: fast first-access decryption, lower resistance than AES-256 |
| `inlineStrings` | Zero central string table or `Aes` dependency; AOT-friendly; grows IL size per unique literal |
| `cacheStrings: false` | Avoids retaining a global plaintext `string[]` cache in memory at the cost of re-decoding on each call |
| `unmanagedStrings` | `HasFieldRVA` blob decoded via `localloc` `sbyte*`/`char*` (zero `#US` entries); `Default` profile only |
| Higher `minStringLength` | Skips short literals, smaller table and faster startup |

### Constant Encryption

| Setting | Impact |
|---------|--------|
| `Xor` (default) | **Stateless zero-allocation 4-round ARX register cipher** — no `_d` table, no cache arrays, no heap allocations; safe on hot paths |
| `Aes256` | Pre-computes `.cctor`-cached `_d` + `_ci`/`_cl`/`_cf`/`_cd` arrays so steady-state reads incur no per-call `Aes.Create()` or heap allocation (small one-time `.cctor` cost) |
| `enableMbaExpressions` | Rewrites eligible expressions with verifiable Int32 binary arithmetic MBA and Int32/Int64 constant-splitting MBA (slight IL growth; AOT-safe) |
| Thresholds (`integerThreshold`, `longThreshold`, `skipCommonFloats`, `skipCommonDoubles`) | Skipping `-1`, `0`, `1` keeps IL compact on loop counters and conditionals |

### Control Flow

| Setting | Impact |
|---------|--------|
| `OpaquePredicate` | Lowest runtime overhead (non-convergent live-variable predicates without a dispatcher loop) |
| `Switch` | Moderate–high overhead; `OpCodes.Switch` state machine with shuffled blocks, XOR-delta/branchless transitions, and EH-internal flattening hinders JIT optimizations and increases IL size |
| `Combined` | Highest runtime and size cost |
| `outlineMethods` | Extracts eligible basic-block slices into `[NoInlining]` helpers with XOR-encoded `Int32` args (prevents JIT inlining; adds call overhead) |
| Higher `intensity` (`0–100`) | More blocks transformed, larger IL and slower execution; runtime helpers always use `100` when enabled |

### Virtualization, Native Offload, and Anti-Debug Hot-Path Guidance

- **Virtualization:** Reserve virtualization for a small number of sensitive methods (`maxMethods` defaults to `32`) that are not inside performance-critical loops. Each virtualized invocation runs inside the per-build Tier-3 polymorphic Approach-B interpreter with exact-sized frames, encrypted pools, 8 superoperators, and **reflection-free static IL dispatch** (no `MethodBase.Invoke` on restricted profiles), which still carries interpreter overhead compared with native JIT code.
- **Native Offload:** For eligible pure static primitive integer leaf methods on `Default` x64, `protection.nativeOffload` compiles Win64 + SysV AMD64 machine code ahead of time and maps it into strict `W^X` (`RW -> RX`) memory once at startup, avoiding VM interpreter overhead.
- **Anti-Debug:** Targeted threshold-based injection (`QualifiesForDebuggerCheck`, sparing property/event accessors with a minimum-2-method fallback) and a **500ms deep-check throttle** eliminate per-call P/Invoke/env-var/file-I/O storms in hot loops (with inline `Debugger.IsAttached` checks). Still exclude ultra-tight inner-loop methods via `[Obfuscation(Exclude = true)]` or `exclusions` if profiling shows overhead.

### Symbol Renaming

| Setting | Impact |
|---------|--------|
| Any mode | No runtime impact (metadata-only at obfuscation time) |
| `Unreadable` | Slightly larger `#Strings` metadata heap (multi-byte UTF-8 characters) |
| `Sequential` | Smallest metadata (`a`, `b`, `aa`, ...) |

## Troubleshooting

### Application Crashes After Obfuscation

**Cause:** Serialization or reflection breaking.

**Solution:**
1. Enable verbose mode: `obfy -v`
2. Check what was renamed
3. Add exclusions for affected types

```json
{
  "exclusions": {
    "types": ["*Dto", "*Model"]
  }
}
```

### Missing Method Exception

**Cause:** External code calling renamed methods.

**Solution:**
1. Preserve public API: `--preserve-public`
2. Or exclude specific types

### Serialization Fails

**Cause:** JSON/XML properties renamed.

**Solution:** `JsonPropertyName`, `JsonProperty`, `XmlElement`, and `XmlAttribute` are excluded from renaming by default. For other serializers, add the attribute (for example `ProtoMemberAttribute`) or turn on `symbolRenaming.preserveXaml` for view-models.

### DI Container Fails

**Cause:** Types renamed that DI looks up by name.

**Solution:**
```json
{
  "exclusions": {
    "types": ["*Service", "*Repository"]
  }
}
```

### Anti-Debug Triggers in Development

**Cause:** Debugging obfuscated build.

**Solution:**
- Disable anti-debug for debug builds
- Use separate config files for dev/prod

### Performance Degradation

**Cause:** High control flow intensity.

**Solution:**
```json
{
  "controlFlow": {
    "enabled": true,
    "intensity": 25
  }
}
```

### Assembly Won't Load

**Cause:** Strong name or signing issues.

**Solution:** Set `signing.enabled` and `signing.keyFile` (`.snk` or `.pfx`). For PFX, set `signing.passwordEnvironmentVariable` to the name of an environment variable that holds the password. Signing runs after PE patches and fails the run if the key cannot be applied.

### Single-File Executable Error

**Error:** `Failed to load input: .NET data directory RVA is 0`

**Cause:** Single-file .NET apps (`PublishSingleFile=true`) bundle all assemblies into a native host that dnlib cannot read.

**Solution:** Obfuscate before publishing to single-file:

```bash
# 1. Build release (not single-file)
dotnet build -c Release

# 2. Obfuscate the DLLs
obfy bin/Release/net10.0/MyApp.dll -o bin/Release/net10.0/ -l aggressive

# 3. Publish single-file (uses obfuscated assemblies)
dotnet publish -c Release -p:PublishSingleFile=true
```

The obfuscated code gets bundled into the single-file output.

**MSBuild Integration:**

```xml
<Target Name="Obfuscate" AfterTargets="Build" BeforeTargets="Publish"
        Condition="'$(Configuration)' == 'Release'">
  <Exec Command="obfy $(TargetPath) -c obfy.json -o $(TargetDir)" />
</Target>
```

## Production Diagnostics, Telemetry Bridges & Compliance (`v2.3.0`)

### Exclusion Lockfiles (`obfy trace`)

Generate a deterministic, zero-breakage exclusion lockfile combining framework auto-detection (EF Core, ASP.NET Core, SignalR, gRPC/Protobuf, MessagePack, MediatR, AutoMapper, Orleans, Dapper, Godot C#, Refit, MassTransit, FluentValidation, LINQ, Avalonia) and reflection risk analysis:

```bash
obfy trace MyApp.sln --out obfy.exclusions.lock.json
# Or merge discovered exclusions directly into obfy.json:
obfy trace MyApp.sln --merge-config obfy.json
```

### Zero-Touch Crash Telemetry Bridges (`Obfy.Diagnostics`)

Install `Obfy.Diagnostics` (`netstandard2.0` + `net10.0`, zero external dependencies) to protect symbol maps at rest in AES-256-GCM + PBKDF2-SHA256 `OBFYMAP1` vaults (`ObfySymbolMapVault`) and decode obfuscated production stack traces automatically inside your telemetry pipeline:

- `ObfySentryBridge` (Sentry `BeforeSend`)
- `ObfyAppInsightsBridge` (Azure Application Insights `ITelemetryProcessor`)
- `ObfyDatadogBridge` (Datadog APM error events)
- `ObfyOpenTelemetryBridge` (OpenTelemetry `Activity` / exception attributes)

### Compliance Audit Reports (SARIF 2.1.0 & CycloneDX 1.5 SBOM)

```bash
# GitHub Code Scanning / Security tab (SARIF 2.1.0)
obfy MyApp.dll -o dist/ --report audit.sarif

# CycloneDX 1.5 JSON SBOM with SHA-256 digests and protection posture
obfy MyApp.dll -o dist/ --report sbom.cdx.json
```

Both formats are also available directly from **Results → Export report…** in the Windows desktop app.

### Free Offline RSA-3072 Software Licensing (`Obfy.Licensing`)

Use `obfy license` (`keygen`, `sign`, `verify`, `hwid`), the Desktop **Licensing Studio**, and `[ObfyRequireLicense(Feature = "pro")]` to enforce offline RSA-3072 `.obfylic` licenses with optional UTC expiry, `maxMajorVersion`, feature flags, and salted machine HWID binding — with zero SaaS dependency and zero runtime dependency on `Obfy.Licensing.dll`.

## Integration with Build Systems

### MSBuild

Use the **`Obfy.MSBuild`** `PackageReference` (`Src/Obfy.MSBuild`), or add an explicit target:

```xml
<Target Name="Obfuscate" AfterTargets="Build" Condition="'$(Configuration)' == 'Release'">
  <Exec Command="obfy $(TargetPath) -c obfy.json -o $(OutputPath)obfuscated/" />
</Target>
```

### GitHub Actions

Use the built-in cross-platform composite GitHub Action ([`action.yml`](../action.yml), see [GitHub-Action.md](GitHub-Action.md)):

```yaml
- uses: actions/setup-dotnet@v4
  with:
    dotnet-version: '10.x'
- uses: mortenbrudvik/Obfy@v2
  with:
    input: bin/Release/net10.0/MyApp.dll
    output: dist/
    level: standard
    reproducible: 'true'
    report: artifacts/audit.sarif
```

## See Also

- [CLI Reference](CLI.md) - Command-line options
- [Configuration](Configuration.md) - Full settings reference
- [Techniques](Techniques.md) - How each technique works
- [Benchmark Report](Benchmark-Report.html) - Reproducible ILSpy 11.2 decompiler-resistance & performance suite
