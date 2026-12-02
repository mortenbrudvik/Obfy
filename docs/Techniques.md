# Obfuscation Techniques

Detailed documentation of each obfuscation technique in Obfy.

## Overview

Obfy applies techniques in a specific order (priority):

| Priority | Technique | Description |
|----------|-----------|-------------|
| 8 | Dependency Embedding | Pack sibling DLLs as `Obfy.Embedded.*` resources |
| 10 | String Encryption | Encrypt string literals |
| 11 | Constant Encryption | Encrypt numeric constants |
| 15 | Resource Encryption | Encrypt embedded resources |
| 18 | Anti-Debug | Inject debugger detection (kernel32 omitted on NativeAOT / IL2CPP / Blazor WASM) |
| 19 | Anti-Dump | Wipe PE headers; in-process MiniDumpWriteDump `0xC3` on x86/x64 |
| 20 | Anti-Decompiler | Junk types, SuppressIldasm, decoy ConfusedBy/Dotfuscator attributes |
| 21 | Watermark | Assembly-level pinned WatermarkAttribute |
| 22 | Anti-Tamper | Verify assembly integrity (gated off NativeAOT / IL2CPP / Blazor WASM) |
| 24 | Virtualization | Replace eligible methods with a bytecode interpreter (gated off NativeAOT / IL2CPP / Blazor WASM; no EH/generics/byref/custom structs/ctors) |
| 25 | Method Encryption | XOR method IL in the PE (Windows) |
| 30 | Control Flow | Flatten control flow |
| 40 | Reference Proxy | Hide call targets behind proxies |
| 50 | Symbol Renaming | Rename identifiers |
| 90 | Metadata Removal | Strip debug info |

**Encryption is obfuscation, not confidentiality.** String, constant, resource, method-IL, virtualization, and packing “encryption” embed the key or interpreter in the output. Packing hides the managed PE on disk; the decryption key is in the overlay. Anyone who runs or inspects the binary can recover IL. Do not ship real secrets (API keys, tokens, credentials) inside an assembly and rely on Obfy to keep them secret.

**Output is non-reproducible across runs.** Control flow flattening and opaque predicates, symbol name generation (including per-run salted hashing in `Hash` mode), encryption keys and IVs, and native packer keys use fresh randomness on every run. Two runs on the same input with the same configuration therefore emit different binaries, and no deterministic `--seed` option is offered. Use `--incremental` (`incremental.enabled`) when you want to skip rebuilding unchanged single-assembly or merged inputs.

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
- Stores encrypted strings in a static array
- Caches decrypted strings to avoid repeated decryption
- Key is embedded in the assembly
- Emits three `string Decrypt*(int)` entry points so a single `Decrypt(int)` is not a decompiler signature for every string
- When control flow is enabled, decryptor methods (not `.cctor`) are flattened or given opaque predicates at full intensity
- When reference proxy is enabled, user call sites invoke the decryptor through a `calli` trampoline. A trampoline in `<RefProxy>` cannot `ldftn` a `private` helper (`MethodAccessException` / unverifiable); user `private` methods are still proxied.

**Algorithms:**

| Algorithm | Description |
|-----------|-------------|
| **AES-256** | AES-256 obfuscation with random IV (not confidentiality; the key is in the assembly). Each encryption produces different ciphertext. |
| **XOR** | Fast XOR with key rotation. Lower security but faster startup. |

**Settings:**

```json
{
  "stringEncryption": {
    "enabled": true,
    "algorithm": "Aes256",
    "minStringLength": 3
  }
}
```

**Limitations:**
- Strings shorter than `minStringLength` are not encrypted
- Empty strings are skipped
- Adds slight runtime overhead for first access
- Methods with exception handlers and compiler-generated methods **and types** (async state machines, display classes, iterators) are encrypted
- Control-flow flattening still skips exception-handler methods (rebuilding EH is unsafe); those methods get opaque predicates instead
- String decrypt call sites pass `index XOR seed`, not the raw index, and do not all call the same method
- Resource strings shorter than `minStringLength` stay plaintext; encrypted resource strings are prefixed so `GetString` does not try to decrypt them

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
- Stores encrypted bytes for each constant
- Provides type-specific decrypt methods: `DecryptInt32`, `DecryptInt64`, `DecryptSingle`, `DecryptDouble`
- Key is embedded in the assembly

**Algorithms:**

| Algorithm | Description |
|-----------|-------------|
| **XOR** | Fast XOR with key rotation. Recommended for constants due to frequent access. Default. |
| **AES-256** | AES-256 obfuscation with a random IV (not confidentiality; the key is in the assembly). Higher overhead per constant access. |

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
    "skipCommonDoubles": true
  }
}
```

**Limitations:**
- Only encrypts literal constants, not computed values
- Adds slight runtime overhead for each constant access
- Not enabled by default (only in Aggressive preset)

---

### Resource Encryption

Encrypts embedded resources (images, configs, data files) so they are not visible in plain form.

**How It Works:**

1. Scans all `EmbeddedResource` entries in the assembly
2. Filters resources based on include/exclude patterns
3. Encrypts each resource in place using the configured algorithm
4. Injects a runtime decryptor class (`Obfy.Runtime.<ResourceDecryptor>`)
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
| **XOR** | Fast XOR with key rotation. Lower security but faster startup. |

**Settings:**

```json
{
  "resourceEncryption": {
    "enabled": true,
    "algorithm": "Aes256",
    "includePatterns": ["*"],
    "excludePatterns": ["*.resources"]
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

### Method IL Encryption

XOR-encrypts method IL bytes in the PE image. A module initializer decrypts them in memory with `VirtualProtect` before JIT.

Enabled in the Aggressive preset (`protection.methodEncryption`).

**Limits (not a confidentiality guarantee):**

- Windows only (`kernel32!VirtualProtect`). Missing `kernel32` (`DllNotFoundException` / `EntryPointNotFoundException`) is swallowed: the module loads, encrypted bodies stay ciphertext, and invoking them fails. `VirtualProtect` present but returning false is `Environment.FailFast`. Non-Windows / NativeAOT / IL2CPP / Blazor WASM are unsupported (restricted `runtimeProfile`s disable the pass).
- Generic methods and methods on generic types are skipped (shared IL / instantiations). When a large share of candidates are generic, the run warns.
- Distinct nonzero XOR keys when there are 255 or fewer methods; further methods reuse a key. Zero keys are not applied. Keys still live in the PE; this only stops a single-byte dump from recovering every body.

```json
{
  "protection": {
    "methodEncryption": true
  }
}
```

---

### Virtualization

Replaces eligible **instance and static** methods with a stub that calls an imported bytecode interpreter (`Obfy.Runtime.Vm.Run`). Enable with `--virtualize`, the **Virtualization** switch on the desktop Protection screen, or `virtualization.enabled`. Off in every level preset (Minimal, Standard, Aggressive). Runs at priority 24, before method IL encryption.

This is a **deterrent, not confidentiality**. The interpreter, opcode map, and XOR key are embedded in the output. Anyone who runs or inspects the assembly can recover the original logic.

**Encoded IL** (typical methods; not a complete CIL list — see `VmOp`):

- Instance and static methods
- Objects, non-generic calls, `callvirt`, fields, `newobj`, `ldstr`
- Integer and floating arithmetic: i4 / i8 / r4 / r8
- Locals, arguments, signed and unsigned compares, branches
- Arrays, box/unbox/cast/`isinst`, `throw`, conversions, bitwise/shifts, `CallVm`

**Skipped** (original IL is kept):

- Exception handlers
- Generic methods, generic types, and generic **calls** (`MethodSpec`)
- Byref / byreflike (parameters, returns, locals, `Span` / `ReadOnlySpan`)
- Non-primitive valuetypes (custom structs, `Nullable<T>`, enums, `decimal`, …) as parameter, return, or local
- `switch`
- Constructors
- `typeof` (`ldtoken`)
- Interpolated strings that allocate `DefaultInterpolatedStringHandler` (`$"hi"` is just `ldstr` and can encode)
- `using`, and foreach that uses enumerator structs / `ldloca` / EH / generic calls. Array foreach (`ldlen` / `ldelem` / branches) can be encoded.
- Non-virtual `call` to a virtual instance method (`base.M()`)

Per-build opcode permutation and XOR of the bytecode blob (from the incremental-cache key). This is not a unique generated VM per run. NativeAOT / Unity IL2CPP / Blazor WASM (`runtimeProfile`) gate the feature off with a warning.

Virtualization runs together with symbol renaming: the copied interpreter is renamed like any other type in the module, and every reference inside it points at the copied definition, so it follows the rename.

When virtualization is enabled, string encryption (priority 10) and constant encryption (priority 11) skip the selected methods so `ldstr` / `ldc.*` still reach the encoder. Those literals then live in the XOR blob instead of going through the decryptor.

**Settings:**

```json
{
  "virtualization": {
    "enabled": false,
    "maxMethods": 32
  }
}
```

Off in every level preset. `maxMethods` must be 1–256 (default 32); out of range fails the run. Enable with `--virtualize`. Runs at priority 24, before method IL encryption. Not a native packer.

---

### Control Flow Obfuscation

Transforms the structure of methods to make them harder to analyze.

**Switch Mode:**

Converts linear code into a state-machine dispatcher. The conceptual C# below uses `switch`; emitted IL is `ldloc` / `ldc.i4` / `beq` with random state values, not sequential `switch` indices.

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

The `intensity` setting (0-100) controls how aggressively the technique is applied:
- **0-25**: Light obfuscation, minimal blocks affected
- **26-50**: Moderate obfuscation
- **51-75**: Heavy obfuscation
- **76-100**: Maximum obfuscation, all eligible blocks affected

**Dispatcher states:** Both CFG flattening and the linear-chunk fallback use random `beq` state values, not sequential `switch` indices `0, 1, 2…`.

**Skipped Methods:**
- Constructors and static constructors (including runtime helper `.cctor`)
- P/Invoke stubs and `calli` trampolines
- Switch-flattening of methods with exception handlers (opaque predicates still apply)
- Very short methods (<5 instructions)

**Runtime helpers:** Decryptors, anti-debug `Check`, anti-tamper `Verify`, anti-dump `Wipe`, and method-body decrypt are control-flowed whenever control flow is enabled, at intensity 100 (user intensity is ignored for those methods). Helpers prefer flattening at intensity 100; EH / short / unflattenable-with-branches fall back to opaque predicates. Flattening can still no-op.

**Settings:**

```json
{
  "controlFlow": {
    "enabled": true,
    "mode": "Combined",
    "intensity": 75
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
| Methods | Yes | Except constructors, entry points |
| Properties | Yes | Getters/setters renamed in lockstep |
| Events | Yes | add_/remove_ accessors renamed in lockstep |
| Fields | Yes | Except const/literal fields |
| Parameters | Yes | |
| Namespaces | Yes | Public namespaces kept when `preservePublicApi` |
| Local Variables | No | IL doesn't preserve local names |

**Automatically Preserved (renaming):**
- Constructors (`.ctor`, `.cctor`) — also skipped by control-flow flatten
- Module entry point (not every method named `Main`)
- Interface implementations
- Every `virtual` method: overrides, interface implementations, finalizers and delegate `Invoke`, in every type (structs and sealed classes too), because the name is matched against a base slot that may live in another assembly
- `SpecialName` / `RuntimeSpecialName` members (property accessors, ctors)

Compiler-generated types (async state machines, display classes, lambdas) are **not** automatically preserved.

**References follow a rename** in a single assembly, a merge and a closed set. That covers the member references C# writes for a member of a closed generic type the module defines (`Box<int>.Item`, a method, an accessor, a closure over `T`), a reference whose parent is a derived type (the member is found on that type or up its base chain, with the base type's generic arguments substituted; when that substitution makes two methods share a signature, a virtual method is preferred and otherwise the last method in metadata order, which is the method the runtime calls), and the type and member names stored in custom attributes: the named arguments of `[Info(Note = "x")]`, and the type names inside `typeof` and enum arguments, arrays of them included. A member that is excluded, or kept because the public API is preserved, keeps its name in all of these.

**Reflection lookups by string name.** String-based reflection (`Type.GetType("MyApp.Service")`, `typeof(Target).GetMethod("Secret")`, `GetField`, `GetProperty`, or `nameof(...)` compiled before obfuscation into a string literal) is **not** rewritten to track new symbol names. If your code looks up private, internal, or unpreserved public members by string name, exclude them with `[Obfuscation(Feature = "renaming", Exclude = true)]` or `exclusions`; token-based reflection (`typeof(...)`, `MethodBase.GetCurrentMethod()`) continues to work without exclusion.

**What stays readable in the output.** The assembly is written with new string, user-string and blob heaps, and without the original MemberRef and MethodSpec rows, so a name that was renamed or a literal that was encrypted is not carried along beside its replacement. Names the renamer keeps are still in the bytes: virtual methods, a preserved public API, framework members, and the parameter names of constructors and accessors. String and constant literals are plaintext unless that encryption is on. The row ids of TypeDef, Field, Method, Param, Event and Property are kept, so a metadata token of one of those that is written into code still resolves; a MemberRef or MethodSpec token is renumbered.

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
    "preservePublicApi": false
  }
}
```

---

### Anti-Debug Protection

Injects code that detects and responds to debugging attempts. This raises the cost of casual debugging; it is not debugger immunity.

**How It Works:**

1. Injects a runtime class (`Obfy.Runtime.<AntiDebug>`)
2. Calls `Check` from the module initializer (runs at load)
3. Scatters `Check` into most user methods with a real body (not P/Invoke/abstract/empty/prefix-first) so patching a single call site is not enough

**Detection:**

- `Debugger.IsAttached` and `Debugger.IsLogging()`
- `kernel32!IsDebuggerPresent` and `CheckRemoteDebuggerPresent` (Windows; `DllNotFoundException` and `EntryPointNotFoundException` are swallowed)
- ~1s delta between two `TickCount` reads inside `Check` (pauses/breakpoints in the probe), not a general single-step detector

Failure paths inside `Check` cycle through `Environment.Exit(1)`, `Environment.FailFast`, and `throw` so patching a single API is not enough.

**Settings:**

```json
{
  "protection": {
    "antiDebug": true,
    "antiTamper": false,
    "antiDump": false,
    "referenceProxy": false
  }
}
```

**Limitations:**
- Can be bypassed by experienced reverse engineers
- May cause issues with legitimate profilers
- Native checks are Windows-only; managed checks still run elsewhere
- NativeAOT, Unity IL2CPP, and Blazor WASM omit kernel32 P/Invoke and keep managed `Debugger` / TickCount checks only (a report warning is emitted)

---

### Anti-Dump Protection

Wipes in-memory PE header fields at module load so dumpers that reconstruct the image from the loaded module get a corrupted header. On Windows it also overwrites the first byte of **in-process** `dbghelp!MiniDumpWriteDump` with x86/x64 `ret` (`0xC3`) after an X86/X64 architecture check; ARM64 is skipped (there is no ARM64 encoding). `VirtualProtect` failure skips the write. Missing `kernel32`/`dbghelp` and non-Windows throws are swallowed so the app still starts. External dumpers (ProcDump, Task Manager, other processes' `MiniDumpWriteDump`), `dbgcore`, and raw `ReadProcessMemory` are unaffected.

PE32 vs PE32+ data-directory layouts are selected from the optional-header magic. Enabled in the Aggressive preset. Not used on NativeAOT / Unity IL2CPP / Blazor WASM.

---

### Reference Proxy

Replaces in-module `call`/`callvirt` targets with small static `calli` trampolines so call sites no longer name the original method. Out-of-module calls (BCL and third-party) are left alone unless `protection.proxyExternalCalls` is true (opt-in; requires `referenceProxy`). External calls skip compiler and interop types, including nested types such as `Task.Yield`'s `YieldAwaiter`, plus pointer, by-ref and function-pointer signatures, generic instantiations, varargs and constructors. An instance call is proxied only when the receiver is a known reference type or a known value type. A value-type receiver is passed by reference. An unknown receiver, and `callvirt` on a value type, stays a direct call, as do calls prefixed with `constrained.`, `tail.` or `readonly.`. Assembly-visible runtime helper entry points (string/constant decrypt, anti-debug `Check`, and similar) are proxied from user code. Private, protected, and private-protected methods, and methods on a nested type a sibling cannot see, are proxied from a nested type of the declaring type; methods on open generic types, and external methods this module cannot access, stay direct calls. External proxies are keyed by assembly so two methods that share a display name stay distinct. A method with more than 16 parameters stays a direct call. Leaving a call direct does not fail the run.

Enabled in the Aggressive preset (`proxyExternalCalls` stays off).

---

### Dependency Embedding

Packs `{AssemblyRef.Name}.dll` files that sit next to the input as `Obfy.Embedded.{name}.dll` resources and registers `AppDomain.AssemblyResolve` from the module `.cctor`. Resource encryption hard-skips that prefix so `Assembly.Load` sees plaintext PE bytes. Gated off NativeAOT / Unity IL2CPP / Blazor WASM. Does not probe NuGet or GAC, and does not embed `.exe` files.

---

### Anti-Decompiler Protection

Makes reverse engineering harder by cluttering decompiler output with junk types and methods.

**How It Works:**

1. **SuppressIldasm Attribute**: Adds `[SuppressIldasm]`. Current disassemblers (ILDasm, ILSpy, dnSpy) ignore it; the attribute is legacy metadata, not a block
2. **Junk Types**: Injects decoy types with confusing names in generated namespaces (not a recognizable `Obfy.*` prefix)
3. **Junk Methods**: Adds methods with complex-looking but dead code (loops, math, branches)
4. **Junk Fields**: Adds fake fields to junk types
5. **Confusing Names**: Uses zero-width and look-alike Unicode characters for names
6. **Decoy attributes** (default on): injects internal `ConfusedByAttribute` / `DotfuscatorAttribute` types and assembly attributes. Type names are pinned against renaming so name-based detectors can see them. This is detector bait, not a de4dot block.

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

Embeds a customer or build identifier as an assembly-level `Obfy.Runtime.WatermarkAttribute`. The type name is pinned against renaming. The id is stored as a constructor argument and a public `Id` field (plaintext metadata, not confidentiality).

Requires `watermark.enabled` and a non-whitespace `watermark.id`. Not part of level presets. CLI: `--watermark-id` (enables watermarking and sets the trimmed id; whitespace-only is an error). Recover the id from the custom-attribute blob or the `Id` field. Re-obfuscating with the same id is a no-op (warning); a different requested id replaces the constructor argument (warning).

---

### Anti-Tamper Protection

Verifies assembly integrity at runtime by computing and comparing cryptographic hashes.

**How It Works:**

1. During obfuscation:
   - Injects a runtime class (`Obfy.Runtime.<AntiTamper>`)
   - Creates a placeholder hash field (32 zero bytes)
   - Adds verification calls at entry point and/or module initializer
   - After writing the assembly, computes SHA-256 of the whole file with the hash slot zeroed
   - Patches the placeholder with the actual hash

2. At runtime:
   - Reads the assembly file from disk (`Assembly.Location`). `Environment.ProcessPath` is used only when `GetEntryAssembly() == GetExecutingAssembly()` (single-file). Packed ALC / `LoadFromStream` loads skip hashing the launcher.
   - Recomputes the whole-file hash with the hash slot zeroed
   - Compares with the stored expected hash
   - Calls `Environment.FailFast` if the hash is missing or mismatches (IO/crypto failures in `Verify` also FailFast). Memory-only / empty-path loads still skip the check.

**Two-Pass Process:**

The hash must be computed after all obfuscation is complete, but the verification code must be injected before saving. This is solved with a two-pass approach:

```
1. Inject <AntiTamper> type with placeholder (32 zero bytes)
2. Write module to temp file
3. Compute SHA-256 of the file with the hash slot zeroed
4. Patch placeholder with actual hash
5. Write final file
```

**Verification Logic (conceptual):**

The injected helper does **not** use dnlib at runtime. It reads the assembly file and hashes the PE bytes:

```csharp
static void Verify()
{
    var path = Assembly.GetExecutingAssembly().Location;
    if (string.IsNullOrEmpty(path)
        && Assembly.GetEntryAssembly() == Assembly.GetExecutingAssembly())
        path = Environment.ProcessPath;  // single-file only
    if (string.IsNullOrEmpty(path))
        return;  // in-memory / packed ALC loads skip the check

    var bytes = File.ReadAllBytes(path);
    var offset = FindHashOffset(bytes);  // magic marker in the PE
    if (offset < 0)
        Environment.FailFast("Obfy anti-tamper: assembly integrity check failed");

    // Zero the hash slot (and the strong-name signature if present), then SHA-256
    var actual = SHA256.HashData(ZeroedCopy(bytes, offset));
    if (!HashesEqual(actual, storedHash))
        Environment.FailFast("Obfy anti-tamper: assembly integrity check failed");
}
```

**Settings:**

```json
{
  "protection": {
    "antiTamper": {
      "enabled": true,
      "checkEntryPoint": true,
      "checkModuleInitializer": true
    }
  }
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `enabled` | false | Enable anti-tamper protection |
| `checkEntryPoint` | true | Inject verification at entry point |
| `checkModuleInitializer` | true | Inject verification in module initializer |

**Limitations:**
- Automatically disabled (with a report warning) when `runtimeProfile` is `NativeAot`, `UnityIl2Cpp`, or `BlazorWasm`, because runtime integrity checking cannot hash an IL DLL on disk on those runtimes
- Requires file system access at runtime (cannot verify in-memory loaded assemblies)
- Single-file published apps: Uses `Environment.ProcessPath` fallback (.NET 6+)
- Assemblies loaded from byte arrays skip verification gracefully
- Adds slight startup overhead for hash computation
- Can be bypassed by patching the verification code (combine with Anti-Debug for better protection)

---

### Metadata Removal

Removes debugging information and unnecessary attributes from the assembly.

**What Gets Removed:**

**Debug Information:**
- PDB file references
- Sequence points
- Local variable names
- Document references
- `DebuggableAttribute` (this pass, not `removeAttributes`)

**Attributes (when `removeAttributes: true`):**
- `CompilerGeneratedAttribute`
- `NullableAttribute`, `NullableContextAttribute`
- `DebuggerNonUserCodeAttribute`
- `DebuggerStepThroughAttribute`
- `DebuggerHiddenAttribute`
- `DebuggerDisplayAttribute`
- `DebuggerBrowsableAttribute`
- `SuppressMessageAttribute`

**Documentation:**
- Embedded XML documentation resources

**Settings:**

```json
{
  "metadata": {
    "removeDebugInfo": true,
    "removeAttributes": true,
    "stripDocumentation": true
  }
}
```

---

## Source Code Obfuscation (Roslyn)

Obfy can also obfuscate C# source code files using Roslyn.

### Source String Encryption

Encrypts string literals (including the text parts of interpolated strings; interpolation holes keep their format and alignment clauses as written) with the same XOR or AES-256 setting as assembly mode. Emits a helper `Obfy.Runtime.__ObfyStringDecryptor.Decrypt(string)` (key is a Base64 field in that type — not confidentiality). Attribute arguments are left alone, and so are interpolated strings that convert to `FormattableString` or an interpolated-string handler and raw interpolated strings. A single `.cs` input stays one output file (the helper is appended to it); a multi-file input gets a separate `__ObfyStringDecryptor.cs`. `[Obfuscation(Exclude = true, Feature = "strings")]` is honored.

**Before:**
```csharp
var message = "Hello World";
```

**After (conceptual):**
```csharp
var message = Obfy.Runtime.__ObfyStringDecryptor.Decrypt("<base64 ciphertext>");
```

### Source Symbol Renaming

Renames identifiers using Roslyn semantic symbols (`ISymbol`), including attributes and record positional properties.

- Preserves compilation correctness
- Handles overloads and generics
- Maintains references across files
- Rewrites `nameof(...)` operands alongside the declarations they reference, so `nameof(MySymbol)` evaluates to the obfuscated name at runtime (unless the target symbol is excluded or preserved)
- Honors `[Obfuscation]` for `renaming`, plus the `inclusions`, `exclusions` (including the default exclusion attributes such as `[Serializable]`) and `preserveXaml` settings

### Source Control Flow

Transforms control flow structures in source code.

- Adds opaque predicates
- Switch-flattens eligible methods (skips methods with locals/`break`/`continue` that would emit CS0161)
- Honors `[Obfuscation]` for `controlflow`
- Maintains compilability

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

`incremental.enabled` (off in every preset; CLI `--incremental`) skips re-obfuscation when the Obfy build, input bytes, and serialized settings have not changed and the output is still the file the last run wrote. The cache file is `{outputPath}.obfycache`, a small JSON file with the SHA-256 key of those inputs, the statistics of the run that wrote the output, three counts (symbol-map entries, skipped items, warnings), and the length and SHA-256 of the output file and, when packing is on, of `{name}.runtimeconfig.json` (win-x64) or the managed `{name}.launcher.exe` plus its `.runtimeconfig.json` (portable). It holds numbers and hashes only, never a name or the symbol map.

A hit needs the key and every one of those fingerprints to match. An output that was replaced, edited or removed since (for example the unprotected original copied over it) is a miss and is rebuilt, and so is a locked, corrupt or older-layout cache. Changing the protected output after the run, such as Authenticode-signing it or a post-build step that touches it, is the common legitimate case: the next incremental run builds it again. A hit returns the cached statistics and says it reused the output, and how many items were skipped and warnings raised that it cannot list. `--map` rebuilds instead of taking a hit when the cached run renamed symbols. `--report` also rebuilds when it skipped items or raised warnings, and so does the desktop app, which lists the symbols on its Results screen and builds a report from every run.

Applies to a single assembly or a merge. Closed-set, solution, source and directory runs do not use it, and it is not used when the output replaces the input. The cache is written only after a successful write (including a successful pack when packing is on).

## Post-processing: native packer (win-x64)

`packing.enabled` (off in every preset; config-only, no `--pack` flag) replaces the obfuscated PE with a **framework-dependent native Windows host**. Default `packing.rid` is `win-x64`.

On the win-x64 success path:

- The file at the output path is an unmanaged PE (no CLR data directory). dnlib / ILSpy cannot load it as a managed module.
- User IL is AES-256-CBC (PKCS7) ciphertext in an overlay. The host decrypts in memory and runs via `hostfxr`.
- There is no sibling `{name}.launcher.exe` and no second managed PE of the user assembly.
- A sibling `{name}.runtimeconfig.json` is written. The machine needs `Microsoft.NETCore.App` (framework-dependent).

Set `packing.rid` to `portable` for the previous managed `{name}.launcher.exe` + `.runtimeconfig.json` (run with `dotnet`). The managed PE is left in place.

This is **not** Pre-JIT, **not** self-contained, and **not** ARM64. Packing hides the managed PE on disk; the decryption key is in the overlay and is chosen at random for that pack. The `.obfycache` sidecar is not that key. Anyone who runs or inspects the EXE can recover IL. This is obfuscation, not confidentiality.

The payload stays in memory (`AssemblyLoadContext.LoadFromStream`); anti-tamper skips ALC loads instead of hashing the host. Sibling assemblies next to the packed EXE are resolved from the load context. Packing requires an entry point; class libraries fail the run. The native host also needs a payload that targets .NET 8 or later (`Microsoft.NETCore.App`): a .NET Framework, .NET Standard or older .NET Core assembly fails the run before any file is changed, and the message suggests `packing.rid: portable` or retargeting. Source inputs skip packing with a warning. NativeAOT / Unity IL2CPP / Blazor WASM turn packing off with a warning. Closed-set / solution / multi-assembly runs pack each entry-point output and leave libraries managed. Merge packs the merged entry-point assembly. When `methodEncryption` is also on, the host XOR-decrypts the method bodies of the payload before it loads the assembly (`MethodImageDecryptor`, in the native host's bootstrap and in the portable launcher): a stream load has no mapped module for the in-assembly decryptor to patch. Signing hashes the managed PE **before** pack, so the native EXE is not strong-named. GUI vs console is a PE Subsystem patch on the same stub. Runtimeconfig TFM prefers the assembly `TargetFrameworkAttribute` (then the input sibling JSON), otherwise the Obfy process version.

## See Also

- [Configuration](Configuration.md) - Full settings reference
- [Advanced](Advanced.md) - Exclusions and best practices
