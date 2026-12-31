# Unity Integration (`com.obfy.unity`)

Obfy ships a first-class Unity Package Manager (UPM) package at `Src/Obfy.Unity` (`com.obfy.unity`) supporting both **Mono** and **IL2CPP** player builds.

## Install via Unity Package Manager

1. Install the Obfy CLI global tool (`dotnet tool install --global Obfy`).
2. In Unity: **Window → Package Manager → + → Add package from git URL…** and enter:
   ```text
   https://github.com/mortenbrudvik/Obfy.git?path=Src/Obfy.Unity
   ```
3. Configure via **Project Settings → Obfy** or **Tools → Obfy**. `ObfyBuildProcessor` hooks `IPreprocessBuildWithReport` + `IPostBuildPlayerScriptDLLs` to obfuscate staged managed player assemblies *after* script compilation and *before* Mono packaging or IL2CPP C++ compilation, merges generated `link.xml` into `Assets/Obfy/link.xml`, and exports symbol maps for `obfy decode-trace`.

## IL2CPP-safe subset

Set `runtimeProfile` to `UnityIl2Cpp` (the wizard Game/Unity preset does this). That **disables**:

- Method IL encryption (`VirtualProtect` / `jitHookMethodEncryption`)
- Unmanaged pointer strings (`stringEncryption.unmanagedStrings`)
- Anti-dump PE wipe
- Anti-tamper (runtime integrity checking cannot hash an IL DLL on disk under IL2CPP)
- Anti-metadata PE hardening (`protection.antiMetadataAnalysis`)
- Pre-JIT native offloading (`protection.nativeOffload`)
- Dependency embedding (`AssemblyResolve`)
- Native packing (the native host stub is not used on IL2CPP)
- XAML/BAML rewriting (`symbolRenaming.rewriteXaml`)

**Virtualization stays enabled on `UnityIl2Cpp`:** instead of `MethodBase.Invoke` reflection, `Virtualization` emits reflection-free static IL dispatch adapters (`OBF-033`) with direct IL call edges so IL2CPP and UnityLinker can compile and trace virtualized calls without dynamic reflection. Targets are restricted to statically dispatchable members, and `virtualization` remains opt-in (off in every preset).

**Safe to keep:** symbol renaming (with `UnityEngine` / `UnityEngine.*` / `Unity` / `Unity.*` exclusions), string/constant encryption (including `inlineStrings`, Int32 binary arithmetic MBA, and Int32/Int64 constant-splitting MBA), control flow (including `outlineMethods`), reference proxy (in-module), and static-dispatch virtualization. `UnityIl2Cpp` omits `kernel32` P/Invoke from anti-debug; managed `Debugger` / TickCount / profiler checks can still run. Leave anti-debug off for IL2CPP unless you have confirmed the player still runs. Each protection the profile turns off is logged as a run warning, and your stored values are kept.

## Automatic exclusions and `link.xml`

- **Automatic Unity exclusions (`PlatformExclusions`):** Under `UnityIl2Cpp`, Obfy automatically preserves serialized fields (`[SerializeField]`) and Unity lifecycle callbacks (`Awake`, `Start`, `Update`, etc.) on `MonoBehaviour` / `ScriptableObject` subclasses from **symbol renaming** while still protecting their method bodies with other enabled passes.
- **Automatic `link.xml` generation (`UnityLinkXmlGenerator`):** When `runtimeProfile` is `UnityIl2Cpp` and Obfy injects one or more runtime helper types, it automatically writes or merges a deterministic `link.xml` file beside the obfuscated output assembly containing the final post-rename helper type names so Unity IL2CPP Managed Code Stripping does not remove decryptors, VM dispatchers, or helpers.

## Config

See `examples/unity/obfy.json`. `Library/ScriptAssemblies` is editor output, not the player/IL2CPP staging assemblies. Run Obfy on the managed player DLLs **before** IL2CPP, not on the native output:

```bash
obfy Assembly-CSharp.dll -c obfy.json -o Build/Obfuscated/
```

`UnityEngine.*` / `Unity.*` do **not** match the `UnityEngine` / `Unity` namespaces themselves (`WildcardMatcher` is a full-string glob). The example lists both the namespace and the `.*` child pattern.

## Limits

- Do not claim IL2CPP “protection” beyond renaming/strings/static-VM/MBA transforms that survive `global-metadata.dat` and C++ compilation.
- Test a Development Player after obfuscation; reflection-heavy plugins or third-party assets may still need extra exclusions (run `obfy analyze` or `obfy trace` to generate a lockfile).

**Tested:** `UnityPackageTests` compiles `Src/Obfy.Unity` (`Obfy.Unity.Runtime` + `Obfy.Unity.Editor`) via Roslyn and verifies build hooks, settings serialization, stripped attributes, and `link.xml` merging in CI; `UnitySampleTests` obfuscates a stub assembly with `UnityEngine` types, preserves `MonoBehaviour`, and runs an excluded entry type. Hosted Unity Editor Development Player cloud runners remain external.
