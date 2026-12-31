# CLI Reference

Complete command-line interface reference for Obfy.

Install the CLI as a .NET tool (`dotnet tool install --global Obfy`) or via the Windows installer. The command is `obfy` in both cases. The tool is framework-dependent and needs .NET 10 on the machine.

## Synopsis

```
obfy <input>... [options]
obfy analyze <input>... [options]
obfy trace <input>... [options]
obfy decode-trace --map <path>... [options]
obfy license <keygen|sign|verify|hwid> [options]
obfy config generate [options]
obfy config wizard [options]
```

## Commands

### Root Command

Obfuscate one or more .NET assemblies, C# source files, solutions, or projects.

```bash
obfy <input>... [options]
```

**Arguments:**

| Argument | Description |
|----------|-------------|
| `<input>` | One or more input files to obfuscate (DLL, EXE, .cs, .sln, .slnx, or project files) |

**Options:**

| Option | Alias | Description | Default |
|--------|-------|-------------|---------|
| `--output <dir>` | `-o` | Output directory for obfuscated files. Targeting an input's own folder with `-o` overwrites in-place atomically by design (required for MSBuild post-build) and preserves the original file intact if obfuscation fails | With no `-o`: one file is written next to the input as `{name}.obfuscated{ext}`; `--merge` writes `{name}.merged{ext}` next to the first input; a solution or project writes `obfy-out/` next to the `.sln`/`.slnx`/project file; two or more loose assemblies write `obfy-out/` next to the first assembly. With `-o`, each file (including a merge) keeps its input name in that folder. The desktop app uses the same empty-folder defaults (`{name}.merged{ext}` for merges and `obfy-out/` next to the `.sln`/`.slnx`/project file for a solution or project), except that a merge with an explicit output folder still writes `{name}.merged{ext}` to avoid overwriting an input if the input's own folder is chosen |
| `--config <file>` | `-c` | Path to JSON configuration file. Technique flags in the file are used as-is; `--level` is ignored when `-c` is set (a warning is printed), and `level` inside the file is not re-applied as a preset (`obfy config generate -l …` writes fully resolved flags). Key names are read case-insensitively (`StringEncryption` works as `stringEncryption`). A key that is not a setting (a typo such as `stringEncrption`, or `controlFlow.intensty`) is ignored with a warning, and the run continues | None |
| `--level <level>` | `-l` | Obfuscation level: `minimal`, `standard`, `aggressive`, `custom`. Applied only when `-c` is omitted. A number that is not a level (for example `9`) is an error | `standard` |
| `--string-encrypt` | | Enable string encryption | Off |
| `--control-flow` | | Enable control flow obfuscation | Off |
| `--rename` | | Enable symbol renaming | Off |
| `--anti-debug` | | Enable cross-platform anti-debugging protection (`kernel32`/`ntdll` on Windows, `/proc/self/status` `TracerPid` on Linux, guarded 64-bit `sysctl` `P_TRACED` on macOS, managed `Debugger`, profiler/`DOTNET_STARTUP_HOOKS`, optional `antiDebugStealth` via config) | Off |
| `--anti-tamper` | | Enable anti-tamper protection | Off |
| `--anti-decompiler` | | Enable anti-decompiler protection | Off |
| `--anti-dump` | | Enable anti-dump (expanded PE wipe + atomic in-process `dbghelp`/`dbgcore` `MiniDumpWriteDump` patch + Windows process DACL hardening & `SetErrorMode`, Windows x86/x64/ARM64) | Off |
| `--watermark-id <id>` | | Enable watermarking and set `watermark.id` (trimmed; whitespace-only is an error) | Off |
| `--virtualize` | | Enable Tier-3+ polymorphic IL virtualization across all 4 runtime profiles via reflection-free static IL dispatch (125 opcodes: `catch`/`finally`/`fault`/`filter` EH, reference-type `.ctor`, `Nullable<T>`, `IntPtr`/`UIntPtr`, closed & direct open generics, custom structs, `byref`, `switch`, encrypted pools, rolling keystream; skips `.cctor`, `ref struct`, `byref` returns, and compound open generics) | Off |
| `--native-vm` | | Host the 125-opcode C11 VM interpreter core inside `Obfy.NativeHost` (`vm_core.c`) and strip managed interpreter code/bytecode from the PE into an AES-256-GCM `ONV1` overlay (enables `virtualization.enabled`, `virtualization.nativeVm`, and `packing.polymorphicKeySchedule`; requires native packing) | Off |
| `--polymorphic-host` | | Enable per-build randomized 64-byte ARX/S-box key-schedule bytecode in `Obfy.NativeHost` (`packing.polymorphicKeySchedule`; requires native packing) | Off |
| `--incremental` | | Skip re-obfuscation when input and settings are unchanged and the output is still the file the last run wrote. The cache file next to the output holds counts and hashes, never names. Single assembly or merge only: a closed set (several assemblies, a solution or project) or C# source is built in full and the run says so once in a warning; also not used when the output replaces the input. `--map` rebuilds when the earlier run renamed symbols, `--report` also when it skipped items or raised warnings. Changing the output after the run (Authenticode-signing it, or a post-build step that touches it) makes the next run build it again (`docs/Configuration.md`) | Off |
| `--reference-proxy` | | Enable reference proxy. A method with more than 16 parameters stays a direct call, and a call the proxy cannot forward stays direct instead of failing the run | Off |
| `--proxy-external` | | Also proxy selected out-of-module calls (enables `--reference-proxy`). Skips compiler and interop types, including nested types, plus pointers, by-refs, generics, varargs and constructors. A known value-type instance call is proxied by reference; an unknown receiver or `callvirt` on a value type stays direct | Off |
| `--encrypt-methods` | | Encrypt method IL in the PE image (including generic types and generic methods) using a per-method CSPRNG/ARX stream cipher with an encrypted RVA table (Windows `VirtualProtect`; config adds `lazyMethodEncryption` and 4-RID `jitHookMethodEncryption`) | Off |
| `--no-string-encryption` | | Disable string encryption | Off |
| `--no-symbol-renaming` | | Disable symbol renaming | Off |
| `--no-control-flow` | | Disable control flow obfuscation | Off |
| `--strip-metadata` | | Remove debug metadata | Off |
| `--encrypt-resources` | | Enable resource encryption | Off |
| `--encrypt-constants` | | Enable constant encryption | Off |
| `--preserve-public` | | Preserve public API names (also forces library-mode on a closed set) | Off |
| `--merge` | | Merge all input assemblies into one before obfuscating. A config with `assemblyMerge.enabled: true` does the same without the flag (with a single loose input it is ignored with a warning; `--merge` with a single input is an error) | Off |
| `--internalize` | | When merging: make merged types internal. `--internalize false` keeps them public. Only applied when typed: without it, `assemblyMerge.internalize` from the `-c` file is used, and `true` when there is no file | On (when merging) |
| `--map <file>` | | Output symbol mapping to file. The path must not be a file the run reads or writes (see [Map and report paths](#map-and-report-paths)) | None |
| `--private-pdb <dir>` | | Emit remapped private Portable PDBs (`<AssemblyName>.pdb`) into `<dir>` when a sibling input `.pdb` is present, keeping only a filename-only CodeView record in the public PE | None |
| `--report <file>` | | Generate an obfuscation report: HTML (`.html`), JSON (`.json`), **SARIF 2.1.0** (`.sarif`, GitHub Code Scanning compatible), or **CycloneDX 1.5 JSON SBOM** (`.cdx.json`) based on extension. A multi-file run includes every successful file. The same rule as `--map` applies to the path | None |
| `--analyze` | | Run pre-flight framework auto-detection and reflection compatibility risk analysis without modifying outputs (writes JSON when `--report <file>.json` is passed, otherwise text) | Off |
| `--rasp-debug-callback <method>` | | Static RASP callback method (`Namespace.Type.Method` or `Type.Method`) invoked on anti-debug detection (also enables `protection.antiDebug`) | None |
| `--rasp-tamper-callback <method>` | | Static RASP callback method invoked on anti-tamper detection (also enables `protection.antiTamper.enabled`) | None |
| `--rasp-expiration-callback <method>` | | Static RASP callback method invoked on shelf-life expiration or clock rollback (`protection.rasp.expirationCallback`) | None |
| `--rasp-suppress-default` | | Suppress default termination/exception after a `void` RASP callback returns (`protection.rasp.suppressDefaultAction`) | Off |
| `--expires <date>` | | Opt-in ISO-8601 UTC shelf-life expiration date or timestamp (e.g. `2027-01-31` or `2027-01-31T23:59:59Z`; sets `protection.rasp.expirationDateUtc`) | None |
| `--reproducible` | | Enable deterministic reproducible builds (identical input + settings/seed produce byte-identical outputs, zeroed COFF timestamps, deterministic MVIDs, and ordinally sorted symbol maps) | Off |
| `--seed <string>` | | Explicit deterministic seed string for reproducible builds (e.g. commit SHA or release tag; implies `--reproducible`) | None |
| `--dry-run` | | Analyze only, don't write output | Off |
| `--verbose` | `-v` | Enable verbose output | Off |
| `--no-logo` | | Suppress the banner | Off |
| `--version` | | Show version information | |
| `--help` | `-h`, `-?` | Show help | |

**Config-only (no CLI flags):**
- **Strings & constants:** `stringEncryption.inlineStrings`, `stringEncryption.cacheStrings`, `stringEncryption.unmanagedStrings`, `constantEncryption.enableMbaExpressions`, encryption algorithms, `minStringLength`, thresholds.
- **Control flow:** `controlFlow.outlineMethods`, mode, intensity.
- **Symbol renaming:** `symbolRenaming.preserveXaml`, `symbolRenaming.rewriteXaml`, `symbolRenaming.overloadInduction`, `symbolRenaming.renameEntryPoint`, `symbolRenaming.renameInternalVirtuals`, `symbolRenaming.autoDetectFrameworks`, `symbolRenaming.preserveInternalsVisibleTo`, naming mode.
- **Protection, RASP & Licensing:** `protection.antiDebugStealth`, `protection.antiMetadataAnalysis`, `protection.antiDecompiler.polymorphicConfusion`, `protection.antiTamper.verifyInMemoryIl`, `protection.lazyMethodEncryption`, `protection.jitHookMethodEncryption`, `protection.nativeOffload`, `protection.nativeOffloadAbi` (`All` | `Win64` | `SysVAmd64` | `Arm64`), `protection.nativeOffloadTargetMode`, `protection.methodEncryptionTargetMode`, `protection.rasp.enableMobileRasp`, `protection.rasp.expirationWarningCallback`, `protection.rasp.expirationWarningDays`, `protection.rasp.checkExpirationAtEntryPoint`, `protection.rasp.checkExpirationAtModuleInitializer`, `protection.rasp.checkClockRollback`, `licensing.*` (`enabled`, `publicKeyPem`, `publicKeyFile`, `expectedProduct`, `licenseFile`, `enforceHardwareId`, `hardwareSalt`, `failCallback`), nested anti-decompiler junk counts.
- **Metadata & watermark:** `metadata.removeAttributes`, `metadata.stripDocumentation`, `metadata.stripAssemblyMetadata`, `metadata.stripParameterNames`, `metadata.pruneUnusedMetadata`, `metadata.stripNullabilityAttributes`, `metadata.stripObfyAttributes`, `watermark.steganographic` (CLI only exposes `--watermark-id`, `--strip-metadata`, and `--private-pdb`).
- **Packing, virtualization & rules:** `packing.enabled`, `packing.rid` (`win-x64` | `win-arm64` | `linux-x64` | `osx-arm64` | `portable`), `packing.hostPath`, `packing.selfContained`, `packing.singleFileBundle`, `packing.runtimeRoot`, `signing`, `runtimeProfile`, `dependencyEmbedding`, `inclusions` (incl. `inclusions.rules`), `exclusions` (incl. `exclusions.rules`), `virtualization.vmInstances` (`1–4` Multi-VM), `virtualization.maxMethods`, `virtualization.targetMode`, and cache behavior (`--virtualize` and `--incremental` only toggle enabled on). There is no `--pack` or `--single-file-bundle` CLI flag.

**Packing output & sidecars:** `packing.enabled` defaults to `win-x64`, replacing the obfuscated PE with a native CLR-host stub and `{name}.runtimeconfig.json`. Other native RIDs (`win-arm64`, `linux-x64`, `osx-arm64`) emit native hosts for that target; POSIX targets (`linux-x64`, `osx-arm64`) produce **extensionless** binaries (cross-packing from Windows logs a `chmod +x` reminder). Setting `packing.selfContained: true` configures the native host to resolve a bundled .NET runtime strictly from app-local locations (app directory or `runtime/` subfolder) and fail closed rather than using a machine-wide runtime; adding `packing.singleFileBundle: true` embeds the compressed, SHA-256-authenticated runtime archive (`OBB1`/`OBR1`) directly inside the native executable and extracts it once on first launch to a content-addressed local cache. Set `packing.polymorphicKeySchedule: true` (or `--polymorphic-host`) to embed a unique per-build 64-byte ARX/S-box key-schedule program authenticated in AES-256-GCM AAD. Set `packing.rid` to `portable` for the compressed, AES-256-GCM encrypted, 5-stage self-obfuscated managed `{name}.launcher.exe` sidecar. Closed-set / solution / `obfy A.dll B.dll` packs each entry-point output.

### analyze

Run pre-flight framework auto-detection (`FrameworkAutoExclusionAnalyzer`) and reflection compatibility risk analysis (`IReflectionRiskAnalyzer`) on assemblies, projects, or solutions without writing modified outputs.

```bash
obfy analyze <input>... [options]
```

**Arguments:**

| Argument | Description |
|----------|-------------|
| `<input>` | One or more assemblies (`.dll`, `.exe`, `.wasm`), projects (`.csproj`), or solutions (`.sln`/`.slnx`) to analyze |

**Options:**

| Option | Alias | Description | Default |
|--------|-------|-------------|---------|
| `--config <file>` | `-c` | Path to JSON configuration file | None |
| `--level <level>` | `-l` | Obfuscation level: `minimal`, `standard`, `aggressive`, `custom` | `standard` |
| `--preserve-public` | | Simulate `preservePublicApi: true` during risk analysis | Off |
| `--format <fmt>` | `-f` | Output format: `text` or `json` | `text` |
| `--output <file>` | `-o` | Write analysis report to file instead of stdout | Stdout |

Reports auto-detected frameworks (EF Core, ASP.NET Core MVC/Web API, SignalR, MessagePack/MemoryPack/ProtoBuf/gRPC/DataContract/XmlSerializer, MediatR, AutoMapper, Orleans, Dapper, Godot C#, Refit, MassTransit, FluentValidation, LINQ expression trees, Avalonia UI) alongside `High`/`Medium`/`Info` reflection risks and suggested exclusion patterns. You can also invoke the same scan from the root command via `obfy <input>... --analyze`.

### trace

Generate a deterministic zero-breakage exclusion lockfile (`obfy.exclusions.lock.json`) by combining static framework auto-detection, reflection risk analysis, and optional live command execution (`--exec`).

```bash
obfy trace <input>... [options]
```

**Options:**

| Option | Description | Default |
|--------|-------------|---------|
| `--out <file>` | Write the deterministic exclusion lockfile JSON | `obfy.exclusions.lock.json` |
| `--merge-config <file>` | Merge discovered exclusions directly into an existing `obfy.json` | None |
| `--exec <command>` | Optional test/smoke command to run while tracing runtime reflection targets | None |
| `--json` | Emit summary output as JSON | Off |

### license

100% offline, MIT-licensed asymmetric RSA-3072 software licensing (`Obfy.Licensing`) — generate keypairs, sign `.obfylic` tokens, verify tokens offline, and compute salted machine hardware IDs.

```bash
obfy license keygen [--bits 2048|3072|4096] [--out-private <file>] [--out-public <file>]
obfy license sign --private-key <file> --product <name> --customer <name> [--email <addr>] [--expires <iso-utc>] [--max-major <n>] [--feature <name>...] [--hwid <id>] [--out <file>]
obfy license verify --token <token-or-file> --public-key <file> [--product <name>] [--feature <name>] [--enforce-hwid] [--salt <salt>]
obfy license hwid [--salt <salt>]
```

Pair signed `.obfylic` tokens with `[ObfyRequireLicense]` (from `Obfy.Attributes`) and `licensing.*` in `obfy.json` to inject self-contained XOR-masked-public-key enforcement gates with zero runtime dependency on `Obfy.Licensing.dll`. The Windows Desktop app also includes a visual **Licensing Studio** for all four operations.

### decode-trace

De-obfuscate a .NET stack trace using one or more Obfy symbol maps (flat JSON maps, JSON obfuscation reports containing `symbolMap`, or a directory of map files) and optional remapped private Portable PDBs.

```bash
obfy decode-trace --map <path>... [options]
```

**Options:**

| Option | Alias | Description | Default |
|--------|-------|-------------|---------|
| `--map <path>` | `-m` | One or more symbol map JSON files, JSON reports, or directories of `.json` maps (required) | None |
| `--input <file>` | `-i` | Stack trace file to decode (reads from stdin when omitted) | Stdin |
| `--pdb <file>` | | Optional private Portable PDB file(s) for IL-offset (`token 0x06xxxxxx IL_xxxx`) source file/line enrichment | None |
| `--format <fmt>` | `-f` | Output format: `text` or `json` | `text` |
| `--output <file>` | `-o` | Write decoded output to file instead of stdout | Stdout |

Resolves renamed namespaces, types (including nested `+` and generic types), exception headers, `overloadInduction` method signatures (by parameter type and arity, flagging unresolved ties as `[ambiguous: ...]`), merged multi-module `[ModuleLabel] ` collision keys, property/event accessors, and compiler-generated `async`/iterator state-machine frames.

### config generate

Generate a default configuration file.

```bash
obfy config generate [options]
```

**Options:**

| Option | Alias | Description | Default |
|--------|-------|-------------|---------|
| `--output <file>` | `-o` | Output file path | `obfy.json` |
| `--level <level>` | `-l` | Preset level for the configuration | `standard` |
| `--force` | `-f` | Overwrite the output file if it already exists. Without it an existing file is left untouched and the command fails with exit code 1 | Off |

The output folder is created when it does not exist. Enums are written as names (`"level": "Standard"`), as the wizard does, so the file validates against the schema.

### config wizard

Interactive wizard to create a configuration file. Guides you through questions about your application type, protection level, and individual settings.

```bash
obfy config wizard [options]
```

**Options:**

| Option | Alias | Description | Default |
|--------|-------|-------------|---------|
| `--output <file>` | `-o` | Output file path | `obfy.json` |
| `--quick` | `-q` | Quick mode - just select a preset level | Off |

**Modes:**

Without `--quick`, the wizard asks Quick vs Advanced (Quick is listed first as recommended). `--quick` skips that prompt.

- **Quick Mode** (`--quick`): Application type and protection level
- **Advanced Mode**: Steps through all configuration options interactively

**Use Case Presets:**

The wizard applies sensible defaults based on your application type:

| Use Case | Recommendation |
|----------|----------------|
| Desktop Application | Standard protection; `preserveXaml` |
| Console Application | Standard protection |
| Class Library / NuGet Package | Minimal protection; preserves public API |
| Web Application (ASP.NET) | Standard protection; excludes Route, ApiController, HttpGet/Post/Put/Delete |
| Blazor WebAssembly | Standard protection; `runtimeProfile: BlazorWasm` |
| MAUI / Mobile | Standard protection; `preserveXaml` |
| Game (Unity) | Standard protection; `runtimeProfile: UnityIl2Cpp`; excludes `UnityEngine`, `UnityEngine.*`, `Unity`, `Unity.*` |

## Examples

### Basic Usage

```bash
# Obfuscate a solution as a closed set
obfy MyApp.sln -o out/
obfy MyApp.sln --dry-run
obfy MyApp.sln Extra.dll -o out/

# Obfuscate a single DLL with standard protection
obfy MyApp.dll -o output/

# Obfuscate with aggressive protection
obfy MyApp.dll -l aggressive -o output/

# Obfuscate with minimal protection (symbol renaming and debug information removal)
obfy MyApp.dll -l minimal -o output/
```

### Multiple Files

```bash
# Two or more existing assemblies (no .sln/.csproj) are a closed set so cross-assembly
# references stay consistent after rename. --merge still merges instead.
# --preserve-public, or a library-only set with no exe, keeps public names.
# Without -o, output goes to {first-assembly-dir}/obfy-out/.
obfy MyApp.dll MyLibrary.dll -o output/

# Two or more .cs files are renamed as one compilation, so a type shared
# between files keeps one name. Without -o, output goes to {first-file-dir}/obfy-src/.
obfy A.cs B.cs -o output/

# Shell glob (cmd.exe expands *.dll; PowerShell does not unless you use Get-ChildItem)
obfy *.dll -o output/
```

**Note:** Separate single-assembly runs (`obfy App.dll` then `obfy Lib.dll`) restart sequential short names (`a`, `b`, `aa`, …) independently per invocation and do not rewrite cross-assembly references. When assemblies reference each other, protect them together as a closed set (`obfy App.dll Lib.dll`), pass a `.sln`/`.csproj`, or use `--merge` (or `--preserve-public` on the library).

### Assembly Merging

```bash
# Merge two assemblies into one and obfuscate
obfy App.dll Lib.dll --merge -o output/

# Merge with internalization disabled (keep public types)
obfy App.dll Lib.dll --merge --internalize false -o output/

# Merge multiple libraries with aggressive protection
obfy App.dll Lib1.dll Lib2.dll --merge -l aggressive -o output/
```

### Using Configuration Files

```bash
# Generate a configuration file
obfy config generate -o obfy.json

# Generate with aggressive preset
obfy config generate -l aggressive -o obfy-aggressive.json

# Use a configuration file
obfy MyApp.dll -c obfy.json -o output/
```

### Configuration Wizard

```bash
# Run the interactive wizard
obfy config wizard

# Quick mode - just select a level
obfy config wizard --quick

# Specify output path
obfy config wizard -o myproject.json
```

### Custom Protection Flags

```bash
# Enable specific protections
obfy MyApp.dll --string-encrypt --rename -o output/

# Aggressive CLI set (omits opt-in --proxy-external, --watermark-id, --virtualize, --incremental)
obfy MyApp.dll --string-encrypt --control-flow --rename --anti-debug --anti-tamper --anti-decompiler --anti-dump --reference-proxy --encrypt-methods --strip-metadata --encrypt-resources --encrypt-constants -o output/

# Enable renaming but preserve public API
obfy MyApp.dll --rename --preserve-public -o output/

# Encrypt embedded resources (configs, data files)
obfy MyApp.dll --encrypt-resources -o output/

# Deterministic reproducible build (byte-identical output for a given commit/seed)
obfy MyApp.sln --reproducible --seed "release-2.1.0" -o output/ --map symbols.json

# Pre-flight framework auto-detection & reflection risk scan (JSON report)
obfy analyze MyApp.sln --format json -o risks.json

# Decode a production stack trace using symbol map(s) and private PDBs
obfy decode-trace --map symbols.json --pdb private-pdbs/MyApp.pdb --input crash.txt

# Native-hosted C11 VM + polymorphic host key schedule (with packing.enabled in obfy.json)
obfy MyApp.dll -c obfy-packed.json --native-vm -o output/

# RASP callbacks and opt-in UTC shelf-life expiration
obfy MyApp.dll --expires 2027-06-30 --rasp-debug-callback MyApp.Security.OnDebug --rasp-tamper-callback MyApp.Security.OnTamper -o output/
```

### Symbol Mapping

```bash
# Generate a symbol map for debugging
obfy MyApp.dll -o output/ --map symbols.json

# The map file contains original -> obfuscated name mappings
```

#### Map and report paths

The map and the report are written after the run, so a path that names a file the run needs would replace it. The CLI refuses such a command line before it obfuscates or writes any output: it prints which option and which file, adds one problem-matcher line (an error against that file), and exits with code 1. The checks that need only the command line (the listed inputs, the `-c` file, `--map` against `--report`) run first; for a solution or project the CLI has to read the solution and project files to know what it lists, so that check comes after this analysis, still before anything is written. As a last check, before the map and the report are written, the paths of the outputs the run really wrote are compared once more, which can refuse after the outputs exist (the map and the report are then not written). The `--map` or `--report` path may not be:

- one of the inputs: every listed file (`.dll`, `.exe`, `.cs`, the solution or project file), and for a solution or project the project files and built outputs it lists, including the ones it skips;
- a file the run may write or remove: each output, with `-o` or without (`{name}.obfuscated{ext}`, `{name}.merged{ext}`, `obfy-out/`, `obfy-src/`), the files packing may write beside an output (`{name}.runtimeconfig.json`, or `{name}.launcher.exe` and `{name}.launcher.runtimeconfig.json` with `packing.rid: portable`; an assembly without an entry point gets none), and, for a single assembly or a merge, the incremental cache file `{output}.obfycache` (written with `--incremental`, removed when it exists without it);
- the file given with `-c`, and the signing key file named in it (`signing.keyFile`, whether or not signing is on);
- with `packing.enabled`, the `{name}.runtimeconfig.json` beside an input assembly, which packing reads;
- for `--report`, the same file as `--map`;
- a path with an alternate data stream (a colon after the drive on Windows, such as `App.dll::$DATA`, the default stream of `App.dll` itself): such a path is never a sensible place for a map or a report, so it is refused whatever file it names.

Paths are compared as files: a different letter case on Windows, a `..` segment, and a symbolic link or junction in the file's name or in a folder above it do not hide a match. `--dry-run` refuses the same way. A `--map` or `--report` path inside the output folder under another name (`-o out --map out/map.json`) is fine. An output folder that targets an input's own folder (`obfy $(TargetPath) -o $(TargetDir)`) overwrites in-place atomically by design (required for MSBuild post-build) and is not refused; if obfuscation fails, the original file is preserved intact. Not covered: hard links; a drive letter that aliases another path (`subst`, a mapped drive); and the sibling DLLs a run reads without being told, such as the dependencies that `dependencyEmbedding` packs or that renaming resolves next to an input: their names are only known after the input is loaded, so a `--map` or `--report` path naming one of them is not refused (a closed set or a solution's own assemblies are covered, because they are listed).

### Generate Reports

```bash
# Generate HTML report with visual styling
obfy MyApp.dll -o output/ --report obfuscation-report.html

# Generate JSON report for CI/CD integration
obfy MyApp.dll -o output/ --report report.json
```

**Report Contents:**
- Summary (level, duration, total transformations)
- File information (input/output sizes, size change %)
- Transformation statistics per obfuscator
- Processing times breakdown
- Warnings (unused settings, public API changes, skipped items)

### Dry Run

```bash
# Analyze without writing output
obfy MyApp.dll --dry-run -v
```

### Verbose Output

```bash
# See detailed obfuscation progress
obfy MyApp.dll -v -o output/
```

## Solution / project input

`obfy MyApp.sln` (or `.slnx` / `.csproj` / `.vbproj` / `.fsproj`) analyzes the ship set on disk and obfuscates included assemblies as one closed application.

- Extra `.dll` / `.exe` arguments join the closed set. Their library-mode is decided after load (`AssemblyRef`); `--dry-run` prints `After load` for extras unless `--preserve-public`.
- Source `.cs` files in a session are skipped with a warning.
- Two `.sln` / `.slnx` arguments in one invocation is an error (exit 1).
- A named extra that does not exist fails the run (exit 1), including `--dry-run`.
- `--merge` on a session with fewer than two included assemblies warns and continues as a closed set.
- A load failure stops the whole set: the CLI prints the path and cause of each assembly that failed, writes no modules (`No modules were written`), and exits 1.
- A closed-set failure that names no file (an assembly that is already protected, an output path collision, a signing key that cannot be loaded, invalid settings), "No built outputs found", two solution files, and `--merge` with fewer than two assemblies each print one problem-matcher line (`path(1,1): error: message`) besides the red text, filed against the solution or project file, or against the first input when there is none. A failure that has a line of its own per file (a load failure, a missing file) does not get a second one.

`obfy App.dll Lib.dll` without a solution/project is still a closed set (same rename consistency as a solution drop). `--merge` still merges. Without an output folder, both the CLI and the desktop app write `obfy-out/` next to the `.sln`/`.slnx`/project file for a solution or project (or next to the first assembly for loose assemblies), and write `{name}.merged{ext}` next to the first input for a merge. With an explicit output folder, the CLI keeps the first input's name for a merge, whereas the desktop app still writes `{name}.merged{ext}` to avoid overwriting an input if the input's own folder is chosen.

### Source Mode (`.cs` / `.csproj`)

When given C# source inputs, Obfy runs **6 Roslyn source passes** (`SourceStringEncryptor`, `SourceConstantEncryptor`, `SourceControlFlowObfuscator`, `SourceAntiDebug`, `SourceSymbolRenamer`, `SourceMetadataRemoval`). When a `.csproj` is present, `SourceProjectContext` reads `TargetFramework`/`TargetFrameworks`, `DefineConstants`, `LangVersion`, `Nullable`, `AllowUnsafeBlocks`, `HintPath`, recursive `ProjectReference`s, and `obj/project.assets.json` NuGet packages (filtering `obj/` and `bin/` sources) without loading MSBuild into process.

## Exit Codes

| Code | Description |
|------|-------------|
| 0 | Success (including dry-run when there is at least one included assembly and no missing extras) |
| 1 | Error (file not found, obfuscation failed, two solution files, load failures, invalid XML, a `--map` or `--report` path that would replace an input or an output, etc.) |
| 2 | Solution/project session had no included assemblies (all skipped) |
| 130 | Cancelled by user (Ctrl+C); prints "Cancelled" |

Ctrl+C cancels the run in every input mode (a single assembly, `--merge`, a closed set, C# source): the CLI stops instead of finishing the run and writing its output, prints `Cancelled`, and exits with code `130`.

## Determinism

By default, obfuscation output is intentionally non-reproducible across runs: two runs on the same input with the same settings produce different bytes because control flow flattening, opaque predicates, symbol name generation (including per-run salted hashing in `Hash` mode), encryption keys/IVs, and native packer keys draw fresh cryptographic randomness on every run.

To emit **byte-for-byte deterministic reproducible builds** (for CI build attestation, diffing, or reproducible releases), pass `--reproducible` (or `--seed <value>`, which implies `--reproducible`), or set `reproducible: true` / `seed` in `obfy.json`. In reproducible mode, `ObfyRandom` routes all assembly, Roslyn source, native-packing (`PolymorphicKeySchedule`), AES IV, MVID, and zeroed COFF `TimeDateStamp` randomness through an isolated `AsyncLocal` SHA-256-CTR stream and writes ordinally sorted symbol maps. When `--reproducible` is set without `--seed`, the seed is automatically derived from the SHA-256 fingerprint of the input bytes. Wall-clock rollback checks in `ShelfLife` (`checkClockRollback`) are skipped with a warning in reproducible mode so build timestamps do not break determinism.

To skip rebuilding unchanged single-assembly or merged outputs on subsequent runs without changing randomness semantics, use `--incremental` (see [Configuration — incremental](Configuration.md#incremental)).

## Environment

Obfy stores configuration and logs in the following locations:

| Type | Path |
|------|------|
| Obfuscation settings | The `-c` / `obfy config generate` file you choose (`obfy.json` in the current directory by default). Not auto-loaded from AppData |
| UI preferences | `%APPDATA%\Obfy\ui-preferences.json` (last output folder and the symbol-map toggle). The desktop app clears a saved folder that no longer exists. A desktop `-o` path is used for that session and is not saved. `OBFY_UI_PREFERENCES` overrides the file path |
| Logs | `LocalApplicationData/Obfy/Logs/` (`%LOCALAPPDATA%\Obfy\Logs\` on Windows) |

The desktop app (WPF shell with WebView2), managed `VirtualProtect`-based method IL encryption, and anti-dump `MiniDumpWriteDump` / process-DACL hardening (Windows x86/x64/ARM64) are Windows-only. The CLI can obfuscate assemblies and C# sources on any OS; **`AntiDebug` runs cross-platform** (Linux `/proc/self/status` `TracerPid`, guarded 64-bit macOS `libc!sysctl` `P_TRACED`, Windows `kernel32`/`ntdll`, plus managed `Debugger` and profiler/`DOTNET_STARTUP_HOOKS` checks), **`NativePacker` supports multi-RID `win-x64`, `win-arm64`, `linux-x64`, and `osx-arm64` native hosts** (including 4-RID `jitHookMethodEncryption`, 4-RID native-hosted C11 VM `vm_core.c`, and single-file self-contained runtime bundling), and **`ShelfLife` runs across all 4 runtime profiles**. Windows-only PE protections warn or no-op off-Windows.

## See Also

- [Configuration](Configuration.md) - Full configuration file reference
- [Techniques](Techniques.md) - Obfuscation technique details
- [Advanced](Advanced.md) - Advanced usage and best practices
