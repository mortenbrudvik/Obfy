# Platform notes

## Target frameworks

Obfy is built and tested for .NET Core 3.1 (`netcoreapp3.1`), .NET 5 through **.NET 11** (`net11.0`), and .NET Framework 4.6.1 and 4.8 (`net461`, `net48`). The other .NET Framework 4.x versions get the same `mscorlib` scoping (and the 4.7.1 architecture rule below) but have no test of their own. A `netstandard2.0` library gets `netstandard` scoping; its protected output is checked against the `netcoreapp3.1`, `net6.0`, `net10.0`, `net11.0`, and `net48` runtimes by reference, and no netstandard library is run. The target framework turns no technique off, except that native packing needs a payload that targets .NET 8 or later (`packing.rid: portable` is the alternative the error suggests). The injected helper code names framework types (`File`, `Environment`, `Marshal`, the hashing and AES types, and others) through the assemblies the input's own core library reference points at, and the version of that reference decides where each type lives (the `System.Runtime` facade of net6 has no `RuntimeInformation`, the `System.Security.Cryptography` assembly does not exist before .NET 7, and `File` is not in the net5 facade), so the output loads on the framework it was built for.

Three members depend on the target, and each is left out or replaced where the target lacks it:

- Anti-tamper's single-file fallback through `Environment.ProcessPath` is emitted for .NET 6 and later only. On other targets an assembly with an empty `Location` is skipped, as [Techniques.md](Techniques.md) describes.
- Control-flow opaque predicates draw on `Environment.TickCount64` only where the core library has it (.NET Core 3.0 and later), not on .NET Framework or netstandard 2.0 modules. The other runtime values they use are on every target.
- Anti-dump reads the process architecture through `RuntimeInformation`, which .NET Framework has from 4.7.1; on a .NET Framework target before 4.7.1 (net461, for one) it reads the pointer size instead.

The test suite builds and starts a protected SDK app on `net11.0` down to `net5.0`, `netcoreapp3.1`, `net48`, and `net461`, each where its runtime and reference assemblies are installed, and skips the others with a reason in the test output (`ProtectedConsoleStartupTests`; see [Testing.md](Testing.md)). Method encryption uses Windows `VirtualProtect` or **4-RID `jitHookMethodEncryption`** (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`) inside `Obfy.NativeHost`. **Anti-dump** wipes PE headers in memory, applies an atomic in-process `MiniDumpWriteDump` patch to `dbghelp.dll` (`GetModuleHandleW` + `LoadLibraryExW` fallback) and `dbgcore.dll` (`GetModuleHandleW` only) on Windows **x86, x64, and ARM64** (`mov w0, #0; ret`) followed by `FlushInstructionCache`, and hardens the Windows process DACL via `advapi32!SetSecurityInfo` (blocking non-elevated external `OpenProcess(PROCESS_VM_READ)` dumpers) plus `SetErrorMode`. Elevated `SeDebugPrivilege` and kernel dumpers remain outside user-mode boundaries. ReadyToRun (`RTR\0`) PE `ManagedNativeHeader`s are automatically detected and stripped (`ReadyToRunInspector`) so stale precompiled images cannot bypass obfuscated IL. The platform profiles below add their own restrictions.

### Trimming (`PublishTrimmed`)

Injected runtime helpers may synthesize framework assembly references that the input assembly did not reference directly — for example `System.Runtime.InteropServices` (`Marshal`, `DllNotFoundException`), `System.Security.Cryptography` / `System.Security.Cryptography.Algorithms` / `System.Security.Cryptography.Primitives` (`SHA256`, `Aes`, `ICryptoTransform`), or `System.IO.FileSystem` and `System.Runtime.Extensions` on older targets. Obfuscating **after** `PublishTrimmed=true` can fail at run time if the IL trimmer already stripped framework types or assemblies that Obfy's injected helpers reference. Obfuscate **before** trimming when possible (so the trimmer sees the added references) and test trimmed output carefully.

## Unity

See [Unity.md](Unity.md). Use `runtimeProfile: UnityIl2Cpp` for IL2CPP players. `Virtualization` stays available via reflection-free static IL dispatch (`OBF-033`), `PlatformExclusions` automatically applies rename-only exclusions for serialized fields and Unity lifecycle methods, and `UnityLinkXmlGenerator` automatically writes or merges `link.xml` with final post-rename helper type names alongside the output.

## Blazor WebAssembly

Use `runtimeProfile: BlazorWasm` (wizard preset). Method encryption, anti-dump, anti-tamper, anti-metadata PE hardening, unmanaged pointer strings, native offloading, AssemblyResolve embedding, native packing, and XAML/BAML rewriting (`symbolRenaming.rewriteXaml`) are disabled. **`Virtualization` remains available** via reflection-free static IL dispatch (`OBF-033`). Anti-debug still runs; kernel32 P/Invoke is omitted and a report warning is emitted.

Obfy supports native **Webcil v0/v1 `.wasm`** container unwrap/rewrap (`WebcilContainer`, active and passive data segments, with `BlazorWasm` profile gating applied automatically to `.wasm` inputs), so modern .NET 8/9/10 Blazor WebAssembly `_framework/*.wasm` outputs can be obfuscated directly without requiring `WasmEnableWebcil=false`. Arbitrary non-Webcil `.wasm` files and `.wasm` merging are rejected. `PlatformExclusions` also applies rename-only exclusions for `[Inject]`, `[Parameter]`, `[CascadingParameter]`, and `[JSInvokable]` members while keeping method bodies protected. Trimming and linker XML may still need extra rename exclusions.

Example: `examples/blazor/obfy.json`. **Tested:** `BlazorWasmTests` publishes a fixture, obfuscates `_framework/BlazorWasmApp*.wasm` (Webcil v0/v1, auto-downgrading `Aes256` to `Xor` and emitting compacted `#~` tables), and verifies real headless browser rendering via Playwright (`Category=Platform`), alongside `Wave5WebcilAndPlatformExclusionsTests`.

## WPF

Obfy offers two options for WPF XAML:

- **`symbolRenaming.preserveXaml`** (safe default): keeps public instance properties on ViewModels, Views, `INotifyPropertyChanged`, and `DependencyObject` types intact. Because `preserveXaml` does not rewrite compiled BAML, types referenced by XAML `x:Class` (such as `MainWindow` or `App`) still need manual `exclusions.types` entries.
- **`symbolRenaming.rewriteXaml`** (opt-in, `OBF-039`): rewrites compiled WPF **BAML (`*.g.resources`)** binary records, embedded `.xaml` resources, `[XmlnsDefinition]` multi-namespace mappings, and matching `DependencyProperty` / routed-event / `INotifyPropertyChanged` / `[CallerMemberName]` IL string literals so XAML-referenced types and bound members can be renamed together. Keep `preserveXaml` or explicit exclusions when dynamic reflection-only bindings are present.

Example: `Tests/Obfy.ScenarioTests/Fixtures/WpfApp/obfy.json`. **Tested:** `WpfAppTests` and `WpfSolutionTests` obfuscate with `preserveXaml: true` and `MainWindow` excluded, and `WpfRewriteTests` validates `rewriteXaml: true` end-to-end against a WPF `--smoke` window.

## MAUI

Turn on `symbolRenaming.preserveXaml` so bindings keep working, or opt into `symbolRenaming.rewriteXaml` (`OBF-039`) to rewrite embedded `.xaml` / WinUI `.xbf` v2 resources and matching INPC/DP string literals. For Android and iOS builds, enable **`protection.rasp.enableMobileRasp`** to inject zero-P/Invoke, inline-encrypted root/jailbreak path checks and `/proc/self/maps` scans for Frida, Magisk, Xposed, and Substrate (wired to `[ObfyRaspCallback]`). **`Virtualization` uses reflection-free static IL dispatch when running under AOT/IL2CPP/WASM profiles**, though note there is still no dedicated MAUI runtime profile — `methodEncryption`, `antiDump`, `antiTamper`, and `nativeOffload` are **not** auto-disabled. Exclude `Microsoft.Maui` and `Microsoft.Maui.*` (`*` does not match the namespace itself). On iOS/Android, leave method encryption and anti-dump off, as the example does.

Example: `examples/maui/obfy.json`. **Tested (Windows subset + Mobile RASP unit tests):** `MauiWindowsTests` runs `dotnet new maui` and obfuscates the Windows TFM output when the MAUI workload is installed (`Category=Platform`; skipped otherwise), and `Wave21EnterprisePlatformTests` verifies `enableMobileRasp` IL emission. Physical iOS/Android device cloud CI is not yet configured.

## NativeAOT

`runtimeProfile: NativeAot` disables `VirtualProtect`-based method encryption, anti-dump, anti-tamper (runtime integrity checking cannot hash an IL DLL on disk under NativeAOT), anti-metadata PE hardening, unmanaged pointer strings, native offloading, AssemblyResolve embedding, and native packing. **`Virtualization` stays enabled** via reflection-free static IL dispatch (`OBF-033`, restricting targets to statically dispatchable members so `ILC`/`ILLink` sees direct call edges). Anti-debug still runs; kernel32 P/Invoke is omitted and a report warning is emitted. Remaining AOT-safe techniques — symbol renaming, `stringEncryption.inlineStrings` (no central table or `Aes`), `constantEncryption.enableMbaExpressions` (Int32 binary arithmetic MBA and Int32/Int64 constant-splitting MBA), `controlFlow` (including `controlFlow.outlineMethods`), and in-module proxies — apply to the IL that `ILC` sees **if you obfuscate before `dotnet publish`**. WinUI/UWP `.xbf` v2 binary resources are also supported by `symbolRenaming.rewriteXaml` (`XbfDocument`) when `Default` or `NativeAot` WinUI apps rename XAML-bound symbols.

**Tested:** `NativeAotTests` obfuscates the managed IL, then `dotnet publish -p:PublishAot=true`, and runs the native exe (`Category=Platform`).
