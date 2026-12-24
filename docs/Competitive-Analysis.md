# Competitive Analysis: Obfy vs Professional .NET Obfuscators

Reviewed **16 December 2026** (Dev updated through `main` @ `e462c1a`). Obfy scores use the latest local release tag, **v2.0.0**. **Dev** marks changes through commit `e462c1a` (all 45/45 `OBF-001`..`OBF-045` backlog items complete) that are absent from that tag. Prices and repository statistics retain their original sampling dates.

## How to read this document

Obfuscation can slow analysis. A running application must still recover the data and instructions it uses. Keep credentials and other secrets outside distributed assemblies.

**Legend**

| Cell | Meaning |
|------|---------|
| **Yes** | Documented as a first-class product feature |
| **Partial** | Exists, but with a material limit (called out under the table) |
| **Recipe** | Example config / runtime gating, not a vendor plugin or SKU |
| **—** | Not documented, not offered, or not applicable |

Feature cells for commercial tools are **vendor-documented claims**, not independent lab results. NDepend’s May 2026 evaluation is still the only recent third-party write-up that tested several tools on a real commercial codebase. Vendor roundups (PreEmptive, Softanics/ArmDot) are useful for prices and positioning; treat their “best of” conclusions as marketing — Softanics’ page was re-touched on 12 November 2026 and is authored by ArmDot’s own vendor.

GitHub stars and last-push dates were rechecked on 4 December 2026 via the GitHub REST API. Shop prices were sampled on 4 December 2026; several vendor prices are quote-only or behind JS/sign-in gates and are retained from the September sample (flagged inline).

---

## Executive Summary

Obfy v2.0.0 combines a dnlib assembly pipeline and Roslyn source transformations under the MIT license. It includes a CLI, a WebView2 desktop app, closed-set renaming across assemblies, a managed interpreter for eligible methods and a framework-dependent Windows x64 packer.

**Obfy ranks first among six open-source entries for protection breadth and ties for fourth among seven tools in the commercial comparison.** The second comparison includes build integration and platform support. See the [scoring tables](#rankings) for the breakdown.

- **Open source.** Obfy covers the most techniques in this comparison. BitMono has stronger Unity distribution options, and Obfuscar has a larger community.
- **Commercial.** .NET Reactor leads on combined coverage. Obfy lacks built-in licensing, configurable runtime responses and integrated crash analytics.
- **Dev (`main` @ `e462c1a`).** All 45/45 `OBF-001`..`OBF-045` backlog items landed beyond v2.0.0: multi-RID `Obfy.NativeHost` (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`) + `SelfContained` (`dotnet_root`), `JitHookMethodEncryption` (`win-x64`), opt-in Pre-JIT `NativeOffload` (x64 leaf emitter), Tier-3 polymorphic Approach-B VM across all 4 profiles, full `RewriteXaml` (BAML + `.xaml`), Webcil v0/v1 `.wasm` + `UnityLinkXmlGenerator`, `UnmanagedStrings`, `AntiMetadataAnalysis`, cross-platform `AntiDebug` + `antiDebugStealth`, `AntiDump` ARM64 + `dbgcore.dll`, stateless ARX constants, and `.csproj`-aware 6-pass source mode. `.NET 11` startup tests, real player CI, and IDE/MSBuild packaging remain priorities.

**December 4 baseline**

- **Obfy reached v2.0.0** (2 Dec 2026). The Microsoft Store listing is now live at 2.0.0. `packing.enabled` now defaults to the native win-x64 host (breaking change; `portable` keeps the managed launcher); the native packer’s overlay is AES-GCM. The CLI is now CI-tested on **both Ubuntu and macOS** (`linux-cli`, `macos-cli`). GitHub: 9 stars / 2 forks, last push 4 Dec 2026 (it now has a published release history — v2.0.0).
- **.NET 11 went GA on 10 November 2026** (STS, EOL Nov 2028). .NET 10 is the current LTS. **.NET 8 and .NET 9 both reached End of Support on 10 Nov 2026.** “Latest .NET” now means 11, not 10 — the platform table is reframed below.
- **Commercial version wave (Oct–Nov 2026), almost all for .NET 11:** SmartAssembly 8.4.11 → **8.5.2** (full .NET 11), .NET Reactor 7.5.0.0 → **7.7.2.0** (full .NET 11 + a new AOT-capable Code Virtualization Engine, RSA-3072 master keys), Babel 11.7.0 → **12.3.0** (native `net11.0` CLI/MSBuild, integrity encryption), Eazfuscator 2026.2 → **2026.3** (.NET 11 full), ArmDot 2026.6 → **2026.8** (.NET 11 in 2026.7), DNGuard 4.9.6 → **4.9.8** (.NET 11 RC3). Dotfuscator stayed at **7.8.0** (Blazor + Avalonia + RASP; no public .NET 11 statement yet).
- **Virtualization stays Partial, native packing stays Yes.** Licensing/RASP remain commercial gaps. Do not write that Obfy covers Reactor.
- New niche entrant noted: **Opaquer .NET Obfuscator** (Rustemsoft, launched 18 Jun 2026, .NET 5–10) — the Skater successor. The PreEmptive “8 .NET Obfuscators Compared for 2026” article is no longer locatable (flagged in Sources).

## Rankings

These rankings measure documented coverage. They do not measure resistance to reverse engineering, correctness, speed or value for money. Each row has equal weight within its comparison. Ties share a rank. Only tools with complete columns in the relevant tables are included. Scores across the two tables use different criteria.

### Open-source protection breadth

The [open-source matrix](#open-source-deep-dive) supplies 14 rows from symbol renaming through method IL encryption. Each supported feature earns one point, including optional watermarking and ConfuserEx method encryption. Obfuscar earns half a point each for XOR hiding and `SuppressIldasm`. Embedding earns no merge credit. A dash earns zero.

| Rank | Tool | Points out of 14 |
|---:|---|---:|
| **1** | **Obfy v2.0.0** | **14** |
| 2 | ConfuserEx (historical) | 10 |
| 3 | BitMono | 6 |
| 4 | JIEJIE.NET | 4 |
| 4 | LoGiC.NET (archived) | 4 |
| 6 | Obfuscar | 2 |

Obfy already covers every scored row in v2.0.0. Dev adds options within those categories. The historical entries illustrate feature breadth only. For a new Unity project, BitMono’s UPM package may matter more than the total.

### Obfy alongside commercial products

The [commercial matrices](#feature-comparison-matrix) supply six core rows, three advanced features (virtualization, anti-debug and anti-tamper), three platforms (.NET 11, Blazor and Unity) and three integrations (MSBuild, Visual Studio and Rider). The comparison counts the highest listed edition, including Pro and Ultimate features.

A documented Yes earns one point. Partial, experimental, implicit, indirect (“via VM”) and “Improved” entries earn half a point. Recipes and dashes earn zero. A zero can reflect missing evidence. For example, Obfy lacks a .NET 11 startup test.

| Rank | Tool | Core / 6 | Advanced / 3 | Platforms / 3 | Integration / 3 | Total / 15 |
|---:|---|---:|---:|---:|---:|---:|
| 1 | .NET Reactor | 6 | 3 | 3 | 3 | 15 |
| 2 | Babel Ultimate | 6 | 3 | 2 | 2 | 13 |
| 3 | Eazfuscator.NET | 5.5 | 1 | 2.5 | 3 | 12 |
| **4** | **Obfy v2.0.0** | **6** | **2.5** | **0** | **0.5** | **9** |
| 4 | Dotfuscator Professional | 4 | 2 | 1 | 2 | 9 |
| 4 | SmartAssembly Pro | 5 | 1 | 1 | 2 | 9 |
| 4 | ArmDot | 4 | 2 | 2 | 1 | 9 |

**Dev would take fourth place outright with 10/15.** Blazor and Unity each gain half a point. Virtualization remains partial. Obfy’s source pipeline and packing, Dotfuscator’s RASP, SmartAssembly’s crash analytics and ArmDot’s licensing fall outside this score. Teams that require one of these features should filter for it first.

---

## Tools Compared

### Commercial (actively sold)

| Tool | Vendor | License model | Public price (single seat) | First released | Latest noted release |
|------|--------|---------------|----------------------------|----------------|----------------------|
| **Dotfuscator Professional** | PreEmptive (Idera) | Subscription, quote | Not public. Historical reports $2,000+/yr; one 2026 roundup cited ~$4,250+/yr. Community Edition is free for personal use inside Visual Studio. | 2003 | 7.8.0 (28 Jul 2026) |
| **SmartAssembly** | Redgate | Annual subscription | List price is JS-loaded on red-gate.com (no static USD on the pricing HTML). ComponentSource lists Standard ~CAD $1,116/user/year (~USD $800). Third-party roundups cite ~$710/user/year; one Redgate product-page scrape showed **$777 / $1,188** per license-year for Standard/Pro. Budget **~$700–$1,200/user/year** until you get a quote. | 2004 | 8.5.2 (20 Nov 2026) |
| **.NET Reactor** | Eziriz | Perpetual + 1 yr updates | **$249** single (no build server). **$549** company (CI included). Renewal $99 / $179. | 2004 | 7.7.2.0 (18 Nov 2026) |
| **Babel Obfuscator** | babelfor.net | Perpetual + 1 yr maintenance | **€350** Enterprise (Windows CLI + UI). **€1,250** Ultimate (NuGet / Linux / macOS). Maintenance €150 / €550 (renewal pricing now behind sign-in; retained). | 2006 | 12.3.0 (8 Nov 2026) |
| **Eazfuscator.NET** | Gapotchenko | Perpetual + 1 yr updates | **$399** single (16-core cap). **$1,699** site. Renewal $99 / $419. | 2007 | 2026.3 (12 Nov 2026) |
| **ArmDot** | Softanics | Perpetual + 1 yr updates | **$499** single. **$1,799** site. Renewal 50% of list (~$250 / ~$900). | ~2018 | 2026.8 (13 Nov 2026) |
| **Agile.NET** | SecureTeam | Perpetual + maintenance, or subscription | **$795** + $195/yr developer. Enterprise **$150/month** billed annually (unconfirmed this pass). | ~2000s (CodeVeil lineage) | 6.6.x (no 2026 release found; last datable build 6.6.0.42, Nov 2022) |
| **DNGuard HVM** | V.I.P. Protection / dnguard.net | Perpetual + 1 yr maintenance | **$899** Professional (no HVM) / $1,999 5-dev. **$1,299** Enterprise (HVM) / $3,499 5-dev. All ex-VAT. | 2000s | 4.9.8 (11 Nov 2026) |
| **Spices.Net Obfuscator** | 9Rays.Net | Commercial | Quote / SKU-based (not used as a primary comparator below) | 2000s | 5.26.6.18 (suite banner; date not shown on site) |

**Not primary comparators (stale, niche, or Framework-only)**

| Tool | Why it is sidelined |
|------|---------------------|
| **Opaquer .NET Obfuscator** (Rustemsoft) | **New, launched 18 Jun 2026.** Advertises .NET Core and .NET 5–10. Rustemsoft’s successor to Skater; price not published, little independent track record. Watch, do not yet treat as a primary comparator. |
| **Crypto Obfuscator** (ssware.com) | Last public build 2020. Site still sells v2020 (prices retained ~$149–$399, not shown on product page). Do not treat as a modern-.NET option. |
| **ILProtector** (vgrsoft.net) | Latest **2.0.22.17 (11 Oct 2021)**. Documents .NET Framework 2.0–4.8 Windows desktop only. Prices ~$149 / $499 (retained). Unpackers exist. Not a .NET 5+ tool. |
| **Skater .NET** (Rustemsoft) | Still listed ($80–$300, retained). Rustemsoft has moved development to **Opaquer** (above); no explicit Skater retirement announced. |
| **Dotfuscator Community** | Bundled with Visual Studio. Personal/non-commercial. Rename + limited control flow. No string encryption, no MSBuild, library mode on by default. |

### Open source

| Tool | GitHub | Stars (4 Dec 2026) | License | Last push | Status |
|------|--------|---------------------|---------|-----------|--------|
| **Obfy** | [mortenbrudvik/Obfy](https://github.com/mortenbrudvik/Obfy) | 9 | MIT | 4 Dec 2026 | Active. Created 31 Dec 2025. v2.0.0 (2 Dec 2026). |
| **Obfuscar** | [obfuscar/obfuscar](https://github.com/obfuscar/obfuscar) | 3,238 | MIT | 18 Sep 2026 | Active. v3.0 beta (SRM, no Mono.Cecil); latest `3.0.0-beta.22`. |
| **BitMono** | [bitmono-project/BitMono](https://github.com/bitmono-project/BitMono) | 583 | MIT | 9 Nov 2026 | Active. Latest tag **0.45.0** (13 Sep 2026). Unity UPM, GitHub Action, MSBuild, bitmono.dev. |
| **JIEJIE.NET** | [dcsoft-yyf/JIEJIE.NET](https://github.com/dcsoft-yyf/JIEJIE.NET) | 888 | **GPL-2.0** | 9 Apr 2026 | Chinese-first docs. Last GitHub *tag* is 2022-11-07; no newer release. |
| **ConfuserEx** | [yck1509/ConfuserEx](https://github.com/yck1509/ConfuserEx) | 3,760 | MIT (GitHub detects NOASSERTION) | May 2019 | **Archived** (Jan 2019). Framework 2.0–4.5. |
| **mkaring/ConfuserEx** | [mkaring/ConfuserEx](https://github.com/mkaring/ConfuserEx) | 2,918 | MIT | API `pushed_at` 7 Jun 2024 | Largest fork by stars. Latest tag v1.6.0 (17 Jan 2022). Still Framework-era. |
| **neo-ConfuserEx** | [XenocodeRCE/neo-ConfuserEx](https://github.com/XenocodeRCE/neo-ConfuserEx) | 883 | MIT (GitHub detects NOASSERTION) | 28 Jul 2026 | Revived in 2026 (`v1.0.0-rc2`: signed integrity + selective KoiVM). README still lists Framework 2.0–4.7.2 only. |
| **LoGiC.NET** | [AnErrupTion/LoGiC.NET](https://github.com/AnErrupTion/LoGiC.NET) | 515 | MIT | 23 Aug 2023 | **Archived.** Latest tag 1.5. Do not recommend. |

---

## Feature Comparison Matrix

### Core obfuscation

| Feature | Obfy | Dotfuscator Pro | SmartAssembly | .NET Reactor | Babel | Eazfuscator | ArmDot |
|---------|:----:|:---------------:|:-------------:|:------------:|:-----:|:-----------:|:------:|
| **Symbol renaming** | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **String encryption** | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **Control flow** | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **Metadata removal / pruning** | Yes | Yes | Yes | Yes | Yes | Yes | — |
| **Resource encryption** | Yes | — | Yes | Yes | Yes | Yes | Yes |
| **Constant / value encryption** | Yes | — | — | Yes | Yes | via VM / data virt. | — |

Obfuscar’s “string hiding” is reversible XOR; its own docs warn against using it for sensitive strings. BitMono encrypts strings (including UnmanagedString) but does not flatten control flow.

### Advanced protection

| Feature | Obfy | Dotfuscator Pro | SmartAssembly | .NET Reactor | Babel | Eazfuscator | ArmDot |
|---------|:----:|:---------------:|:-------------:|:------------:|:-----:|:-----------:|:------:|
| **Code virtualization** | Partial | — | — | Yes (AOT-capable, 7.7.0) | Ultimate | Yes | Yes |
| **Native packing / native EXE** | Yes | — | — | Yes | — | — | App virt. (Windows, BoxedApp) |
| **MSIL / method encryption** | Yes | — | — | NecroBit | Ultimate | via VM | via VM |
| **Anti-debug** | Yes | Yes (RASP) | — | Yes | Yes | — | Implicit via VM |
| **Anti-tamper** | Yes | Yes (RASP) | Pro | Yes | Yes | — | Experimental |
| **Anti-dump** | Yes | — | — | — | — | — | — |
| **Watermark** | Yes | Yes | — | Yes | — | — | — |
| **Built-in licensing / DRM** | — | Shelf Life expiry | — | Yes | Separate product | — | Yes |
| **RASP / runtime response** | — | Yes | Tamper (Pro) | — | — | — | — |
| **Crash / error reporting** | — | — | Yes | — | — | — | — |

**Obfy limits (do not collapse these to “Yes” in marketing copy)**

- **Virtualization.** v2.0.0 skips exception handlers and disables the VM for NativeAOT, Unity IL2CPP and Blazor WASM. **Dev (`e462c1a`)** ships the **Tier-3 polymorphic Approach-B VM**: reflection-free static IL dispatch across all 4 profiles, seeded switch handler permutation with 12 decoy trap blocks, rolling keystream, encrypted pools, 8 superoperators, EH (`catch`/`finally`/`fault`/`using`/`rethrow`), `OpCodes.Switch`, closed generics, custom structs, and `byref` (`ref`/`out`). Open generic definitions and dynamic reflection-only targets remain outside scope.
- **Native packing.** v2.0.0 defaults to a framework-dependent `win-x64` host (`portable` keeps the managed launcher). **Dev (`e462c1a`)** upgrades to v3 `OBP1` (148-byte header, encrypted `BOOTSTRAP`, host-bound key derivation, `.runtimeconfig.json` SHA-256 verification, `Obfy.PackedHostDigest` forwarding to `AntiTamper`), adds **multi-RID `Obfy.NativeHost` (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`)** and **`SelfContained` (`dotnet_root` / `runtime/`)**, adds opt-in experimental **Pre-JIT `Protection.NativeOffload`** (Win64 + SysV AMD64 `W^X` integer leaf emitter), and upgrades `portable` (`ManagedLauncherPacker`) to Deflate + AES-256-GCM + 5-stage self-obfuscation. Single-file self-contained bundles and floating-point/ARM64 `NativeOffload` remain open.
- **Method IL encryption.** The Windows pass uses per-method XOR in v2.0.0. **Dev (`e462c1a`)** uses a v2 CSPRNG 32-byte master key + per-method 64-bit nonce ARX stream cipher with encrypted RVA table and `_blob` scrubbing (plus legacy v1 read support), opt-in **`LazyMethodEncryption`** (per-type `.cctor` decryption), and opt-in **`JitHookMethodEncryption`** (`ICorJitCompiler::compileMethod` hook in `Obfy.NativeHost` on `win-x64` packed apps). Generics are still skipped, and POSIX/ARM64 JIT hooks are not yet implemented.
- **Anti-dump:** v2.0.0 patches `dbghelp!MiniDumpWriteDump` on Windows x86/x64 (ARM64 skipped). **Dev (`e462c1a`)** expands PE header wiping (`MZ`, `PE\0\0`, COFF timestamps, DebugDir RVA+Size), patches both `dbghelp.dll` and **`dbgcore.dll`**, and adds atomic **Windows ARM64** (`mov w0, #0; ret`) + `FlushInstructionCache`. Gated off NativeAOT / IL2CPP / Blazor WASM. External dumpers (ProcDump, Task Manager, `ReadProcessMemory`) remain unaffected.
- **Anti-de4dot:** decoy ConfusedBy/Dotfuscator attributes (name-based detector bait), not a de4dot block. (Dev supplements dead junk types with verifiable live-method `filter`/dead `switch`/irreducible 2-entry loops in `AntiDecompiler`.)

Reactor’s NecroBit is IL replacement/encryption with a cross-platform claim (Windows/Linux/macOS); 7.7.0 added a rebuilt Code Virtualization Engine with AOT support and Integrity Virtualization. Babel’s code encryption is a managed VM and is **not supported on MAUI or Blazor** (not re-verified this pass; retained). Eazfuscator generates a new VM per run and markets “homomorphic encryption” on suitable circuits — treat that as a vendor claim. ArmDot generates a unique VM per build.

### Naming modes

| Mode | Obfy | Dotfuscator | SmartAssembly | .NET Reactor | Babel |
|------|:----:|:-----------:|:-------------:|:------------:|:-----:|
| **Unreadable / Unicode** | Yes | Yes | Yes | Yes | Yes |
| **Sequential (a, b, c)** | Yes | Yes | Yes | Yes | Yes |
| **Hash-based** | Yes | — | — | — | — |
| **Random** | Yes | Yes | Yes | Yes | Yes |
| **Overload induction** | — (Dev Yes) | Yes (patented) | — | — | overloaded renaming |

Eazfuscator does **not** emit a mapping file. It encrypts symbols with a private key. NDepend rejected it for that reason: encrypted names still encode original length, and a 2019 write-up (Silent Signal) showed the scheme can be attacked. Mapping files remain the production-debug standard (Obfy, Reactor, Dotfuscator, SmartAssembly, Babel, Obfuscar).

### String algorithms (where documented)

| Algorithm | Obfy | Dotfuscator | .NET Reactor | Babel | Obfuscar |
|-----------|:----:|:-----------:|:------------:|:-----:|:--------:|
| **Named AES-256** | Yes | — | — | Code encryption (not strings) | — |
| **XOR** | Yes | — | undocumented | Documented (random integer key) + HASH table | Yes (hide only) |
| **Vendor-named / unspecified** | — | Yes (7.8 “AI-resistant”) | Yes (algorithm not named) | Plugins | — |

Most commercial pages say “string encryption” without naming a cipher. Do not treat the old AES-256 checkmarks for Dotfuscator / Reactor / Babel *strings* as vendor-documented. Babel *does* cite AES for **code** encryption (the managed VM), and documents XOR + HASH for strings; Babel 12.3.0 added opt-in integrity encryption that binds string/MSIL keys to the final image. Dotfuscator 7.8.0 (Jul 2026) added “AI-Resistant String Encryption” — a vendor name, not an evaluated property.

### Control flow

| Mode | Obfy | Dotfuscator | SmartAssembly | .NET Reactor | Babel |
|------|:----:|:-----------:|:-------------:|:------------:|:-----:|
| **Switch flattening / state machine** | Yes | Yes | Yes | Yes | Yes |
| **Opaque predicates** | Yes | Yes | Yes | Yes | Yes |
| **Combined** | Yes | Yes | Yes | Yes | Yes |
| **Intensity / iterations** | Yes | Yes | — | Yes | Yes (per-algorithm iterations) |

Babel documents extra algorithms (`goto`, `if`, `switch`, `case`, `call`, `value`, `token`, `underflow`). `token` / `underflow` are not verifiable and are auto-disabled on modern .NET.

---

## Platform and framework support

As of December 2026, **.NET 11 is GA (10 Nov 2026, STS)**, **.NET 10 is the current LTS**, and **.NET 8 and .NET 9 reached End of Support on 10 Nov 2026** (they still run; they no longer get patches). “Latest .NET” means 11.

| Platform | Obfy | Dotfuscator | SmartAssembly | .NET Reactor | Babel | Eazfuscator | ArmDot |
|----------|:----:|:-----------:|:-------------:|:------------:|:-----:|:-----------:|:------:|
| **.NET 11 (GA)** | — (untested) | — (no public statement) | Yes (8.5.2) | Yes (7.7.0) | Yes (12.3.0, native net11.0) | Yes (2026.3, full) | Yes (2026.7) |
| **.NET 10 (LTS)** | Yes | Yes (7.5.0) | Yes | Yes | Yes | Yes | Yes (2025.9) |
| **.NET 8 / 9 (EOL 10 Nov 2026)** | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **.NET Core 3.x** | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **.NET Framework 4.x** | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **.NET Standard** | Yes | Yes | Yes | Yes | Yes | Yes | — |
| **MAUI** | Recipe | Yes (Android, iOS, WinUI 3, Mac, Tizen) | — | Timing note only | Yes (no code encryption) | Yes | — |
| **Blazor** | Recipe (Dev Partial) | Yes (7.8.0) | — | Yes | Yes (no code encryption) | Improved | — |
| **Unity** | Recipe (Dev Partial) | — | — | Yes | — | Yes | Yes (name preservation 2026.6) |
| **Xamarin** | — | Yes | — | Yes | Yes | Yes | Yes |
| **NativeAOT** | Recipe (Dev Partial) | Preview notes (7.6.0) | — | Yes (VM AOT-safe, 7.7.1) | — | — | debug-info fix for AOT/trim |
| **Tool runs on Linux / macOS** | Partial (CLI) | CLI yes, GUI Windows | Windows only | Windows only | Ultimate yes | Yes (Linux 2026.1, macOS 2026.2) | Yes |

Obfy’s scenario matrix (`ProtectedConsoleStartupTests`) builds and runs protected apps from **net10.0 down to net461** and does **not yet list net11.0** — so Obfy’s `.NET 11 (GA)` cell is “untested,” not “unsupported.” Obfuscation operates on IL and dnlib reads net11.0 assemblies, but there is no scenario test proving a protected net11.0 app runs. Do not advertise .NET 11 support until that job exists.

In v2.0.0, Unity, Blazor, MAUI and NativeAOT rely on example configurations and runtime profiles. **Dev (`e462c1a`)** processes Blazor **Webcil v0/v1** assemblies in `.wasm` containers, preserves component names and rejects arbitrary WASM and WASM merge inputs. The Unity IL2CPP profile preserves serialized fields and lifecycle methods and writes `link.xml` using final names (`UnityLinkXmlGenerator`). NativeAOT gains reflection-free static VM dispatch, `InlineStrings`, Int32 binary arithmetic MBA and Int32/Int64 constant-splitting MBA, and `OutlineMethods`. WPF and MAUI gain opt-in `RewriteXaml` (BAML + embedded `.xaml` + `[XmlnsDefinition]` + DP/INPC/`[CallerMemberName]`; WinUI `.xbf` stays on `preserveXaml`/exclusions). Profile and stub tests alone cannot establish full compatibility with a published browser app, a Unity Development Player, or iOS/Android MAUI builds.

Obfy Linux/macOS is **Partial**: the CLI is a `net10.0` global tool and `Obfy.Console.Tests` runs on both Ubuntu (`linux-cli`) and macOS (`macos-cli`) every PR, alongside the non-platform Core and App tests. In **Dev (`e462c1a`)**, `AntiDebug` runs cross-platform (Linux `TracerPid`, guarded 64-bit macOS `sysctl` `P_TRACED`, `DOTNET_STARTUP_HOOKS`), and `Obfy.NativeHost` adds **`linux-x64` and `osx-arm64`** native packer targets alongside `win-x64` and `win-arm64` (built on Ubuntu/macOS CI). GUI and `VirtualProtect`/JIT-hook method-IL encryption remain Windows-centric. Do not advertise a Linux/macOS GUI.

SmartAssembly does not support UWP. Its .NET 8 support arrived a full year after .NET 8 shipped (Nov 2024); .NET 9, 10, and 11 followed much faster — 8.5.2 (Nov 2026) lists full .NET 11 support.

---

## Integration and tooling

| Feature | Obfy | Dotfuscator | SmartAssembly | .NET Reactor | Babel | Eazfuscator | ArmDot | Obfuscar | BitMono |
|---------|:----:|:-----------:|:-------------:|:------------:|:-----:|:-----------:|:------:|:--------:|:-------:|
| **CLI** | Yes | Yes | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **GUI** | Yes (WebView2 + React) | Yes | Yes | Yes | Windows | Yes | Yes | — | Web (bitmono.dev) |
| **MSBuild** | Partial | Yes | Yes | Yes | Yes | Yes | Yes | Yes | Yes |
| **Visual Studio** | — | Yes | Yes | Yes | Yes | Yes (2005–2026) | — | — | — |
| **Rider** | — | — | — | Yes | — | Yes (2026.2) | — | — | — |
| **VS Code** | Stub (schema + matcher) | — | — | — | — | — | — | — | — |
| **NuGet / `dotnet tool`** | Yes (`Obfy`) | Private pkg | Yes | Some pkgs | Ultimate | Yes (smoothest) | Yes | Yes | Yes |
| **GitHub Actions** | Yes (dotnet) | Yes | — | Official action | Yes | Yes | Yes | Yes | Official action |
| **Azure DevOps** | Partial | Yes | Yes | Official task | Yes | Yes | Yes | Yes | Yes |
| **Solution / closed-set** | Yes | — | — | — | — | — | — | — | — |
| **Mapping file** | Yes | Yes | Yes | Yes | Yes | Encrypted symbols | — | Partial | — |
| **Source-level (Roslyn)** | Yes | — | — | — | — | — | — | — | — |
| **Config wizard** | Yes | — | — | — | — | Attribute-first | Attributes | XML | JSON |

Obfy ships as `dotnet tool install --global Obfy` (framework-dependent, .NET 10). **MSBuild** and **Azure DevOps** are **Partial**: documented `Exec` / script snippets, not an in-graph PackageReference or an official pipeline task. Teams that want “add a package, Release builds are protected” still pick Eazfuscator, ArmDot, or BitMono.Integration.

**Solution / closed-set:** drop or pass a `.sln` / `.csproj`, or two or more assemblies, and Obfy renames in-set public APIs together (library-mode apps stay skip/keep via settings). Commercial tools usually get a similar effect via merge/link or a vendor project file; this row is Obfy’s first-class CLI/UI path, not a claim that others cannot take more than one assembly. Closed-set / solution runs pack each entry-point output.

Reactor’s **$249 single-developer license excludes build servers**. CI needs the $549 company license.

---

## Enterprise and ISV extras

| Feature | Obfy | Dotfuscator | SmartAssembly | .NET Reactor | Babel | ArmDot | DNGuard |
|---------|:----:|:-----------:|:-------------:|:------------:|:-----:|:------:|:-------:|
| **Error reporting / crash analytics** | — | — | Yes (differentiator) | — | — | — | — |
| **License / trial / HWID** | — | Shelf Life | — | Yes | Separate SKU | Yes | Yes (Enterprise) |
| **DLL merging** | Yes | Linking | Yes | Yes | Enterprise+ | — | — |
| **Solution / closed-set rename** | Yes | — | — | — | — | — | — |
| **Assembly embedding** | Yes | — | Yes | Yes | Yes | Yes (managed + unmanaged) | — |
| **RASP** | — | Yes | Tamper (Pro) | — | — | — | HVM runtime |
| **Incremental obfuscation** | Yes (`{output}.obfycache`) | Yes | — | Yes | — | — | — |
| **Strong-name re-sign** | Yes | Yes | Yes | Yes | Yes | — | — |

---

## Detailed tool analysis

### Obfy

**GitHub:** [mortenbrudvik/Obfy](https://github.com/mortenbrudvik/Obfy) (9 stars, 2 forks, MIT, created 31 Dec 2025, v2.0.0 on 2 Dec 2026)

**Strengths**

- Free, MIT, actively developed
- Dual pipeline: assembly (dnlib) and source (Roslyn) — unique in this set
- Full conventional stack: rename, AES-256/XOR strings, constants, resources, control flow, reference proxies, metadata removal
- Anti-debug (scattered, kernel32 gated off NativeAOT/IL2CPP/Blazor WASM), anti-dump (Windows x86/x64), anti-tamper (SHA-256), anti-decompiler (junk + `SuppressIldasm` + decoy attributes)
- Windows method IL encryption, managed virtualization for eligible methods, dependency embedding and assembly merging
- Native win-x64 FDD packing stub, now the default for `packing.enabled` (`portable` keeps the managed launcher; AES-GCM overlay). Closed-set / solution runs pack each entry-point output
- `runtimeProfile` gating so NativeAOT / Unity IL2CPP / Blazor WASM do not get `VirtualProtect` / AssemblyResolve helpers they cannot run
- Incremental cache (SHA-256 of Obfy build + input bytes + settings, plus the cached run's statistics and a fingerprint of the output)
- WebView2 + React hybrid desktop UI, CLI wizard, live Microsoft Store listing (2.0.0), MSIX, and Setup.exe
- CLI CI-tested on Windows, Ubuntu, and macOS
- Honest docs: encryption is obfuscation, not confidentiality

**Dev additions beyond v2.0.0 (`e462c1a`, all 45/45 `OBF-001`..`OBF-045` Done)**

- **Native & packing:** Multi-RID `Obfy.NativeHost` (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`), `SelfContained` (`dotnet_root` / `runtime/`), encrypted `BOOTSTRAP` + v3 `OBP1` host-bound key derivation + `Obfy.PackedHostDigest` forwarding, compressed 5-stage self-obfuscated `ManagedLauncherPacker`, opt-in **`JitHookMethodEncryption`** (`ICorJitCompiler::compileMethod` on `win-x64`), and opt-in experimental **Pre-JIT `Protection.NativeOffload`** (pure-C# IL-to-x64 `W^X` leaf emitter for Win64 + SysV AMD64).
- **VM:** Tier-3 polymorphic Approach-B VM (seeded switch handler permutation + 12 decoy traps), rolling keystream, encrypted string/constant pools, 8 superoperators, EH (`catch`/`finally`/`fault`/`using`/`rethrow`), `OpCodes.Switch`, closed generics, custom structs, `byref` (`ref`/`out`), and reflection-free static IL dispatch across all 4 profiles.
- **Renaming & XAML:** Overload induction across distinct method signatures, `GenericParam`, `renameEntryPoint`, `renameInternalVirtuals`, and opt-in **`RewriteXaml`** (full WPF BAML + embedded `.xaml` + `[XmlnsDefinition]` + DP/INPC/`[CallerMemberName]` rewriting).
- **IL, data & Anti-RE:** `UnmanagedStrings` (`HasFieldRVA` + `localloc` `sbyte*`/`char*`), `InlineStrings`, `cacheStrings`, stateless zero-allocation 4-round ARX constants (`Xor`) + Int32 binary arithmetic MBA and Int32/Int64 constant-splitting MBA, `OutlineMethods`, `ReferenceProxy` `_ftn`/`_fm` pointer tables + arg permutation + dummy `int` args + internal-type dispersal, EH-internal & branchless `ControlFlow`, `AntiMetadataAnalysis`, `AntiDebugStealth` + macOS `sysctl` + Linux `TracerPid` + `DOTNET_STARTUP_HOOKS`, `AntiDump` ARM64 + `dbgcore.dll`, `AntiTamper` Authenticode + `verifyInMemoryIl`, `ParamDef` stripping, `pruneUnusedMetadata`, and steganographic HMAC-SHA256 watermarking.
- **Source & platforms:** `.csproj`-aware 6-pass Roslyn source mode (`SourceProjectContext` + constants, metadata removal, anti-debug, variable-hoisted shuffled CFG, masked strings), Webcil v0/v1 `.wasm` unwrap/rewrap, automatic Unity/Blazor exclusions, and `UnityLinkXmlGenerator` (`link.xml`).
- The [advanced protection](#advanced-protection) and [platform](#platform-and-framework-support) notes describe remaining limits.

**Weaknesses**

- Even with Dev's Tier-3 VM, multi-RID native host, `SelfContained`, and experimental x64 leaf `NativeOffload`, open generic VM definitions, WinUI `.xbf` v2, POSIX/ARM64 JIT hooks, floating-point/ARM64 `NativeOffload`, and single-file self-contained bundles remain gaps. Licensing and full crash analytics remain out of scope.
- No .NET 11 scenario test yet (matrix stops at net10.0); competitors shipped full .NET 11 in Oct–Nov 2026
- Unity Editor integration and end-to-end deployment coverage for Unity Development Player, published Blazor browser apps, and MAUI iOS/Android remain gaps.
- No MSBuild PackageReference — CI uses `dotnet tool install` / `Exec`, not a build task that cannot be skipped
- GUI and `VirtualProtect`/JIT-hook method-IL encryption remain Windows-centric (CLI and multi-RID native host build on Ubuntu and macOS)
- Small public community (9 stars, 2 forks). Unproven on third-party commercial codebases
- Source mode covers three passes in v2.0.0 and six (`.csproj`-aware) in Dev. Assembly-only features such as virtualization, method encryption, and native offloading still require compiled input.

**Best for:** Modern .NET teams that want a free, documented obfuscator with more than renaming, and that accept “raise the cost of casual ILSpy/dnSpy” rather than “defeat a motivated reverse engineer.”

---

### Dotfuscator (PreEmptive)

**Strengths**

- Longest commercial history; Community Edition ships with Visual Studio
- Overload Induction renaming
- RASP: configurable anti-debug, anti-tamper, Shelf Life, Android root check, custom/probabilistic responses (strengthened in 7.8.0)
- CLI runs on Windows / Mac / Linux; .NET 10 (7.5.0); 7.8.0 (Jul 2026) added Blazor (WASM + Web App) and Avalonia support, plus improved AI-resistant string encryption
- Mapping files, incremental obfuscation, watermarking, XAML renaming (WPF/UWP/Xamarin)

**Weaknesses**

- Quote-only Professional pricing; NDepend left after repeated ~80% yearly hikes
- **No code virtualization** despite being the expensive enterprise option
- No public .NET 11 support statement as of December 2026 (while Reactor/SmartAssembly/Babel/Eazfuscator/ArmDot shipped it)
- Community Edition is personal-use, rename-centric, no string encryption, no MSBuild
- No built-in licensing beyond Shelf Life expiry

**Best for:** Regulated enterprise, existing PreEmptive contracts, teams that need runtime detection/response more than a VM.

---

### SmartAssembly (Redgate)

**Strengths**

- Automated error reporting and feature-usage reporting (the real differentiator)
- Rename, control flow, strings, reference proxies, prune, merge, embed, resource compression/encryption, tamper (Pro)
- Mapping files; MSBuild / Azure DevOps
- 8.5.2 (20 Nov 2026) adds **full .NET 11 support**; 8.5.0 realigned the UI with the “.NET Bundle” product experience and fixed a .NET 10 pruning issue

**Weaknesses**

- No virtualization, no anti-debug, no licensing API
- Windows-only tool
- Subscription TCO over 5 years dwarfs Reactor / Eazfuscator / ArmDot
- MAUI/Blazor/Unity are not a documented strength
- No UWP

**Best for:** Desktop/.NET teams that already live in Redgate tooling and want crash reporting plus solid (not extreme) obfuscation.

---

### .NET Reactor (Eziriz)

Still NDepend’s May 2026 pick after testing Dotfuscator, Eazfuscator, Babel, and Obfuscar.

**Strengths**

- Broadest protection-per-dollar: NecroBit, a rebuilt **AOT-capable Code Virtualization Engine** + Integrity Virtualization (7.7.0), native EXE stub, Pre-JIT of small methods to x86, anti-debug/tamper/decompiler, hide calls, merge/embed, compression, licensing SDK
- 7.7.x (Nov 2026) adds full **.NET 11** protection + licensing, ReadyToRun cross-assembly obfuscation, ~40% faster string encryption, RSA-3072 master keys, and an AI Assistant “Optimize Renaming”
- Documents .NET 5–11, Xamarin, Unity, Blazor
- VS + Rider add-ins, Azure DevOps task, GitHub Action
- Mapping files, declarative `[Obfuscation]`, strong-name + Authenticode
- $249 perpetual (single) / $549 company; 20+ years of releases

**Weaknesses**

- Tool itself is **Windows-only** (CLI and GUI)
- Single-developer license **cannot** run on build servers
- No source-level obfuscation
- “No tool can decompile protected code” is marketing; de4dot-class tools and dedicated unpackers exist for many Reactor versions

**Best for:** Windows-centric ISVs who want virtualization + licensing without enterprise quotes. The default commercial recommendation in independent write-ups.

---

### Babel Obfuscator

**Strengths**

- Managed virtualization and AES code encryption without a native stub (Ultimate)
- Cross-platform **tool** on Ultimate (Windows/macOS/Linux NuGet); Babel 12.3.0 ships **native `net11.0` builds** of the CLI and MSBuild task
- Broad target list: MAUI, Blazor, Xamarin, UWP, nanoFramework, Mono (Unity is **not** on Babel’s own general-features page)
- Mapping files, merge, anti-tamper, dynamic proxy, value encryption, plugin encryptors
- 12.3.0 (Nov 2026): opt-in **integrity encryption** (binds string/MSIL keys to the final image and, if strong-named, its signature); honors `DOTNET_ROOT` and standard Linux paths
- One-time €350 Enterprise is cheap if you do not need the VM/NuGet tier

**Weaknesses**

- Code encryption **unsupported on MAUI and Blazor** (not re-verified this pass; retained)
- NDepend never got a bug-free run on their assemblies
- Enterprise vs Ultimate split: the cheap SKU is Windows-only and weaker
- Smaller Western mindshare than Reactor / Eazfuscator

**Best for:** Cross-platform CI that must run obfuscation on Linux runners, and teams that want a managed VM without native dependencies.

---

### Eazfuscator.NET (Gapotchenko)

**Strengths**

- NuGet-first: add the package, Release builds are protected
- Code/data virtualization with a new VM per run; resource encryption; merge/embed; XAML renaming
- .NET 5–11 (**full .NET 11 in 2026.3**), Unity / MonoGame / XNA, MAUI, Blazor, Linux (2026.1) and macOS (2026.2) hosts, Rider 2026.2, VS 2026. Assembly *embedding* is documented as incompatible with Native AOT
- Deterministic obfuscation (Site License)
- $399 perpetual is the “install and forget” commercial default

**Weaknesses**

- **No mapping files** — encrypted symbols instead. NDepend ruled it out. Symbol size leaks original name length; a 2019 break of the scheme exists (Silent Signal)
- No dedicated anti-debug / anti-tamper / licensing
- Single-developer license caps at 16 CPU cores
- “Homomorphic encryption” is a vendor claim, not an independently reviewed primitive

**Best for:** Small teams that want virtualization with almost no build-graph work, and that can live without mapping files (or that use Eazfuscator’s own stack-trace decoder).

---

### ArmDot (Softanics)

**Strengths**

- Tool runs on Windows, Linux, and macOS; NuGet + MSBuild attributes
- Per-build unique VM; string/resource encryption; control flow
- Built-in licensing (HWID, RSA serials, trials) virtualized with the same VM
- Windows application virtualization (BoxedApp) can embed unmanaged DLLs
- Public $499 price; **.NET 11 added in 2026.7** (Nov 2026); 2026.8 fixed a HideStrings bug that made `Assembly.GetTypes()` throw on protected assemblies
- Ships source-code license as a third SKU

**Weaknesses**

- Vendor also writes the most-cited 2026 “honest comparison” (refreshed 12 Nov 2026) — discount that roundup’s ranking
- Anti-tamper experimental; no dedicated anti-debug
- Smaller public track record than Reactor / Dotfuscator
- VM cost is real (Softanics cites ~10–20% on virtualized methods — typical for the category)

**Best for:** ISVs who need Linux CI + virtualization + licensing in one purchase, and who do not want Eziriz’s Windows-only tool constraint.

---

### Agile.NET (SecureTeam)

**Strengths**

- Method virtualization (custom VM opcodes) and per-method IL encryption
- Rename, CF, strings, resources, call obfuscation
- Historical niche: NinjaTrader / algo-trading shops

**Weaknesses**

- No datable 2026 release found (newest datable build 6.6.0.42, Nov 2022); maintenance cadence unclear
- Windows-focused; $795 + $195/yr or $150/month enterprise is poor value next to Reactor $249
- A 2026 generic **devirtualizer** exists ([dawwinci/agile-net-devirtualizer](https://github.com/dawwinci/agile-net-devirtualizer), ~50 stars) that reconstructs CIL from the shipped `AgileDotNet.VMRuntime.dll`
- Thin independent review footprint (PreEmptive notes no G2/Capterra presence)

**Best for:** Existing SecureTeam customers. Not a first pick for new projects.

---

### DNGuard HVM

**Strengths**

- HVM: IL → encrypted pseudocode handed to the JIT one method at a time; claims dump resistance
- 4.9.8 (11 Nov 2026) adds **.NET 11 RC3** support and a new encryption algorithm; licensing SDK on Enterprise
- Positions itself as “not an obfuscator” so reflection-heavy apps break less

**Weaknesses**

- $1,299 Enterprise is 5× Reactor for a narrower ecosystem
- Windows-centric; little public .NET 5+ war stories compared with Reactor/Eazfuscator
- Professional SKU ($899) omits HVM — the feature you would be paying for
- A security stopgap (4.9.7.1, 31 Oct 2026) shipped between the Sep and Nov builds

**Best for:** Teams that specifically want JIT-hook IL hiding and can pay enterprise prices.

---

### ConfuserEx and forks (open source, Framework-era)

**Upstream** [yck1509/ConfuserEx](https://github.com/yck1509/ConfuserEx): archived January 2019, 3,760 stars. Last meaningful code 2018. Supports Framework 2.0–4.5. Dedicated unpackers (NoFuserEx, de4dot-cex, KoiVM lifters) exist; de4dot-cex is itself archived (last push 2020).

**mkaring/ConfuserEx**: 2,918 stars. Latest tag v1.6.0 (17 January 2022); GitHub `pushed_at` is 7 June 2024. Best-known “still builds” fork. Still not a .NET 8/10/11 obfuscator.

**neo-ConfuserEx**: 883 stars, `v1.0.0-rc2` on 28 July 2026 (signed integrity + selective KoiVM). README still Framework 2.0–4.7.2. A 2026 revival of the ConfuserEx/KoiVM line, not a modern-.NET successor. There is **no official ConfuserEx commercial successor**.

**Do not use any ConfuserEx lineage on new .NET 8/10/11 projects.** Fine as a historical reference or for locked Framework 4.x binaries with a modest threat model.

---

## Open-source deep dive

### Open-source feature comparison

| Feature | Obfy | Obfuscar | BitMono | JIEJIE.NET | ConfuserEx (hist.) | LoGiC.NET |
|---------|:----:|:--------:|:-------:|:----------:|:------------------:|:---------:|
| **Symbol renaming** | Yes | Yes | Yes | Yes | Yes | Yes |
| **String encryption** | Yes | XOR hide | Yes | Yes | Yes | Yes |
| **Control flow** | Yes | — | — | Yes | Yes | Yes |
| **Anti-debug** | Yes | — | Yes | — | Yes | — |
| **Anti-decompiler** | Yes | SuppressIldasm | Yes (PE tricks) | — | Yes | — |
| **Anti-tamper** | Yes | — | — | — | Yes | — |
| **Anti-dump** | Yes | — | — | — | Yes | — |
| **Constant encryption** | Yes | — | — | — | Yes | Yes |
| **Resource encryption** | Yes | — | — | Yes | Yes | — |
| **Assembly merging** | Yes | — | — | — | Embed | — |
| **Solution / closed-set** | Yes | — | — | — | — | — |
| **Metadata removal** | Yes | — | Yes | — | — | — |
| **Watermark** | Yes | — | Optional | — | — | — |
| **Method IL encryption** | Yes | — | — | — | Tamper/encrypt | — |
| **Unity plugin** | — (Dev generates link.xml) | Community configs | UPM / unitypackage | — | — | — |
| **Source (Roslyn) mode** | Yes | — | — | — | — | — |
| **dotnet tool / NuGet** | Yes | Yes | Yes | — | — | — |

### .NET version support (open source)

| Platform | Obfy | Obfuscar | BitMono | JIEJIE.NET | ConfuserEx / forks | LoGiC.NET |
|----------|:----:|:--------:|:-------:|:----------:|:------------------:|:---------:|
| **.NET 11** | — (untested) | — (not yet noted) | — (not yet noted) | — | — | — |
| **.NET 10** | Yes | Yes (2.2.49+) | Yes | — | — | — |
| **.NET 8 / 9** | Yes | Yes | Yes | Yes | — | Claimed historically |
| **.NET 6 / 7** | Yes | Yes | Yes | Yes | — | Claimed historically |
| **.NET Framework** | Yes | Yes | Yes (some protections) | Yes | Yes (this is the target) | Yes |

---

### Obfuscar

**GitHub:** [obfuscar/obfuscar](https://github.com/obfuscar/obfuscar) — 3,238 stars, 475 forks, last push 18 Sep 2026

The default open-source *name*. Maintained by Lex Li / LeXtudio. NuGet total downloads are ~2.4M on the main package; stable channel is 2.2.50.

**What it actually does:** massive overload renaming, optional XOR string hiding, `SuppressIldasm`, skip/keep rules, mapping log, strong-name re-sign, global tool + NuGet. v3.0 beta (latest `3.0.0-beta.22`, 18 Sep 2026) replaces Mono.Cecil with `System.Reflection.Metadata`.

**What it does not do:** control flow, virtualization, anti-debug, anti-tamper, useful string cryptography.

NDepend could not get bug-free output (TypeLoadException, enum-value holes). Lex Li has publicly called out design flaws. v3 is the attempt to fix the pipeline; it does not add protection techniques.

```bash
dotnet tool install --global Obfuscar.GlobalTool
# v3:
dotnet tool install --global Obfuscar.GlobalTool --prerelease
```

**Best for:** Open-source projects and libraries that only need public-API-preserving renaming, and that want a `dotnet tool` on Linux CI.

---

### BitMono

**GitHub:** [bitmono-project/BitMono](https://github.com/bitmono-project/BitMono) — 583 stars, 68 forks, last push 9 Nov 2026 (latest tag 0.45.0, 13 Sep 2026)

The most *aggressive* maintained OSS protector. AsmResolver (not dnlib). Started for Mono; now documents .NET 6–10 plus Framework, with per-protection platform caveats.

**Protections:** StringsEncryption, UnmanagedString, BitDotNet / BitDecompiler / BitMethodDotnet (break dnSpy/ILSpy/dnlib/AsmResolver loaders), CallToCalli, FullRenamer, NoNamespaces, AntiDebugBreakpoints, AntiDecompiler, AntiDe4dot, AntiILdasm, BillionNops, DotNetHook, ObjectReturnType, LocalVariableEncoding, BitTimeDateStamp, plus a plugins folder.

**Distribution that Obfy lacks:** `BitMono.Integration` MSBuild package, official GitHub Action, Unity `.unitypackage` (2018–19) and UPM `.tgz` (2020+), in-browser obfuscator at [bitmono.dev](https://bitmono.dev). Obfy already ships `dotnet tool install --global Obfy`.

**Gaps vs Obfy:** no control-flow flattening, no constant/resource encryption as first-class peers, no Roslyn source mode, no desktop product UX. Some protections are Mono/Unity-specific and will no-op or warn elsewhere.

**Best for:** Unity/Mono, people who want decompilers to *crash*, and teams that want a plugin engine. Pair with Obfy’s CF/constants only if you are willing to run two tools — they are not designed as a pipeline.

---

### JIEJIE.NET

**GitHub:** [dcsoft-yyf/JIEJIE.NET](https://github.com/dcsoft-yyf/JIEJIE.NET) — 888 stars, 170 forks, **GPL-2.0**, last push 9 Apr 2026 (last tag 2022-11-07)

IL-analysing obfuscator (rename, strings, control flow, `StringsSelector`). Fast, small. Docs and community are Chinese-first. GPL-2.0 is a problem if you want to vendor the engine; MIT Obfy/Obfuscar/BitMono are not.

**Best for:** Users who read Chinese docs and can accept GPL. Not a default Western OSS pick.

---

### LoGiC.NET — archived

Last push 23 August 2023, repository archived, 515 stars. Rename, strings, CF, integer confusion. **Do not recommend for new work.** Historical “more than Obfuscar, less than ConfuserEx” option only.

---

### Open-source comparison summary

| Criteria | Winner | Notes |
|----------|--------|-------|
| **Most conventional techniques** | Obfy | Rename + strings + constants + resources + CF + anti-* + merge + closed-set + method-IL |
| **Most decompiler-breaking tricks** | BitMono | PE/loader attacks, UnmanagedString, Unity packs |
| **Most used / most stable rename** | Obfuscar | 3.2k stars, ~2.4M NuGet installs, v3 rewrite |
| **Best Unity story (OSS)** | BitMono | UPM and unitypackage distribution. Obfy Dev adds preservation rules and linker output. |
| **Best desktop UX (OSS)** | Obfy | WebView2 + React desktop UI + Store. BitMono is CLI/web. |
| **Best `dotnet tool` / NuGet** | Obfuscar / BitMono / Obfy | Obfy is `dotnet tool install -g Obfy`; Obfuscar has more installs |
| **Best docs for beginners** | Obfuscar (community) and Obfy (product docs) | ConfuserEx wiki is stale |
| **Do not use on new .NET 10/11** | ConfuserEx lineage, LoGiC.NET | Framework-era or archived |

### When to choose which open-source tool

| Scenario | Recommended | Why |
|----------|-------------|-----|
| **Modern .NET, more than renaming, free** | Obfy | Broadest conventional stack + closed-set + UI |
| **Rename only, Linux CI, maximum installs** | Obfuscar | Global tool, v3, huge community |
| **Unity / break dnSpy** | BitMono | UPM + anti-decompiler protections |
| **Source files, not assemblies** | Obfy | Only Roslyn source mode in this set |
| **Vendor the engine in a proprietary product** | Obfy or Obfuscar (MIT) | JIEJIE is GPL-2.0 |
| **Legacy Framework 4.x, already ConfuserEx** | mkaring/ConfuserEx | Still builds; not for new .NET |

---

## Pricing comparison (5-year TCO, single developer)

| Tool | Model | Year 1 | Years 2–5 (stay current) | 5-year TCO |
|------|-------|--------|--------------------------|------------|
| **Obfy** | MIT | $0 | $0 | **$0** |
| **Obfuscar / BitMono** | MIT | $0 | $0 | **$0** |
| **.NET Reactor** | Perpetual | $249 | $99/yr optional | **~$249–$645** |
| **Eazfuscator.NET** | Perpetual | $399 | $99/yr optional | **~$399–$795** |
| **Babel Enterprise** | Perpetual | €350 (~$380) | €150/yr optional | **~$380–$1,000** |
| **ArmDot** | Perpetual | $499 | ~$250/yr optional | **~$499–$1,500** |
| **Agile.NET** | Perpetual + maint. | $795 | $195/yr | **~$1,575** |
| **Babel Ultimate** | Perpetual | €1,250 (~$1,350) | €550/yr optional | **~$1,350–$3,500** |
| **DNGuard Enterprise** | Perpetual | $1,299 | maintenance extra | **~$1,299+** |
| **SmartAssembly** | Subscription | ~$700–$1,200 | same each year | **~$3,500–$6,000** |
| **Dotfuscator Pro** | Subscription, quote | unknown | unknown | **historically $10k+**; get a quote |
| **ConfuserEx** | MIT | $0 | $0 | $0 — **do not use on modern .NET** |

Reactor company license is $549 (needed for CI). Eazfuscator site license is $1,699. ArmDot site is $1,799. Perpetual tools keep working forever on the last version you downloaded; you pay renewals only for new .NET years and support. Prices for Reactor ($249/$549, $99/$179) and Babel (€350/€1,250) were re-confirmed in December 2026; others are quote-only or gated and retained from the September sample.

---

## Gap analysis: what Obfy is missing

### High value, high cost

| Feature | Difficulty | Value | Who has it | Notes |
|---------|------------|-------|------------|-------|
| **Broader VM coverage** | Very high | High | Reactor, Babel Ultimate, Eazfuscator, ArmDot | **Dev (`e462c1a`)** ships Tier-3 polymorphic Approach-B VM (12 decoy traps, EH, `switch`, closed generics, structs, `byref`, static dispatch on all 4 profiles). Open generic definitions and dynamic reflection remain outside scope. |
| **MSBuild PackageReference** | Medium | High | Eazfuscator, ArmDot, Babel Ultimate, BitMono.Integration | Tool install is restored; an in-build task is still a separate product. |

### Medium value

| Feature | Difficulty | Value | Who has it | Notes |
|---------|------------|-------|------------|-------|
| **.NET 11 scenario coverage** | Low | Medium | SmartAssembly, Reactor, Babel, Eazfuscator, ArmDot, DNGuard | .NET 11 is GA (Nov 2026). Obfy’s matrix stops at net10.0; add a net11.0 protected-startup job before claiming support. |
| **Pre-JIT / other RIDs / self-contained packing** | Very high | Medium | Reactor (native EXE + Pre-JIT), ArmDot (BoxedApp), DNGuard | **Dev (`e462c1a`)** adds multi-RID `Obfy.NativeHost` (`win-x64`, `win-arm64`, `linux-x64`, `osx-arm64`), `SelfContained` (`dotnet_root`), `JitHookMethodEncryption` (`win-x64`), and opt-in Pre-JIT x64 leaf `NativeOffload`. Remaining stretch: POSIX/ARM64 JIT hooks, FP/ARM64 `NativeOffload`, single-file self-contained bundle. |
| **First-class Unity Editor / UPM** | Medium | Medium | BitMono (UPM), Eazfuscator, Reactor, ArmDot | Dev adds lifecycle and serialization exclusions and `link.xml` output (`UnityLinkXmlGenerator`). Editor integration remains open. |
| **Linux/macOS as a supported host** | Medium | Medium | Obfuscar, BitMono, ArmDot, Babel Ultimate, Eazfuscator 2026, Dotfuscator CLI | CLI and `linux-x64`/`osx-arm64` native hosts build/test on Ubuntu and macOS; `AntiDebug` runs cross-platform. GUI and `VirtualProtect`/JIT-hook method-IL encryption remain Windows-only. |
| **XAML-aware renaming (WPF/MAUI)** | Medium | Medium | Dotfuscator, Eazfuscator | **Dev (`e462c1a`)** adds opt-in **`RewriteXaml`** (full BAML + embedded `.xaml` + `[XmlnsDefinition]` + DP/INPC/`[CallerMemberName]` rewriting). WinUI `.xbf` v2 stays on `preserveXaml`/exclusions. |

### Low priority / out of scope

| Feature | Difficulty | Value | Notes |
|---------|------------|-------|-------|
| **License management / HWID** | High | Low for an OSS obfuscator | Reactor, ArmDot, Babel Licensing, DNGuard. Separate product. |
| **Error reporting** | High | Low | SmartAssembly’s reason to exist. Use Sentry/AppCenter. |
| **RASP** | High | Medium for mobile/games | Dotfuscator’s enterprise wedge. |

---

## Recommendations for Obfy development

Aligned with [Roadmap.md](Roadmap.md). Competitive pressure, not a commitment.

### Near term (adoption, not protection ceiling)

1. **.NET 11 scenario job** — add a net11.0 `ProtectedConsoleStartupTests` target so the platform table can state .NET 11 honestly; competitors all shipped it in Oct–Nov 2026.
2. **MSBuild PackageReference** — `dotnet tool install` covers CI; an in-graph obfuscate task (Eazfuscator-style) is still missing.
3. **Keep Linux/macOS CLI honest** — `linux-cli` and `macos-cli` already run `Obfy.Console.Tests`. Do not claim GUI or Windows-only method-IL/JIT-hook decryption on Linux/macOS (native packing now supports `linux-x64` and `osx-arm64` hosts via `build.sh` / `hostPath`).
4. **VS Code beyond the stub** (TaskProvider + marketplace), already on the roadmap as DX-03.

### Medium term (platform)

5. Run protected Unity players and published Blazor Webcil apps in CI. Verify serialization, component binding and linker behavior before expanding platform claims.
6. MAUI iOS/Android tests before claiming MAUI.
7. WinUI `.xbf` v2 resource rewriting if WinUI 3 users need parity with WPF/MAUI `RewriteXaml`.

### Long term (protection ceiling)

8. **VM & native hardening verification** — keep validating Tier-3 VM (EH, generics, `byref`, structs), `win-x64` JIT hooks, and experimental x64 `NativeOffload` across published builds and major .NET upgrades before expanding to POSIX/ARM64 JIT hooks or FP/ARM64 offloading.
9. **Single-file self-contained native bundle** — `SelfContained` (`dotnet_root` / `runtime/`), multi-RID `Obfy.NativeHost`, and x64 leaf `NativeOffload` are done on `main`; only pursue single-file bundling if deployment demand justifies it.

Do not chase licensing, crash reporting, or RASP. Those are adjacent products (Reactor/ArmDot, SmartAssembly, Dotfuscator).

---

## When to choose each tool

| Scenario | Recommended |
|----------|-------------|
| **Free, modern .NET, more than renaming** | Obfy |
| **Free rename-only, Linux CI, huge community** | Obfuscar |
| **Free, Unity, break decompilers** | BitMono |
| **Free, merge / closed-set + UI** | Obfy |
| **Maximum protection per dollar** | .NET Reactor ($249 / $549 company) |
| **Linux CI + VM + licensing, public price** | ArmDot ($499) |
| **NuGet-first + VM, no mapping-file need** | Eazfuscator.NET ($399) |
| **Linux CI + managed VM, no native stub** | Babel Ultimate (€1,250) |
| **Crash reporting + obfuscation** | SmartAssembly |
| **Enterprise RASP / compliance / VS-blessed** | Dotfuscator Professional (quote) |
| **Unity commercially supported** | Eazfuscator, Reactor, ArmDot; BitMono (OSS) |
| **Do not use** | ConfuserEx on .NET 5+; LoGiC.NET; Crypto Obfuscator v2020; ILProtector for new work |

---

## Conclusion

The December 2026 .NET obfuscator market has three honest tiers:

1. **Rename-grade (free):** Obfuscar. Fine for libraries and OSS. Not protection against a person with ILSpy and an afternoon.
2. **Conventional protection (free or cheap):** Obfy (free), BitMono (free, decompiler-hostile), Eazfuscator ($399), Babel Enterprise (€350). Rename + strings + CF + some anti-*. This is what most applications actually need.
3. **Commercial specializations.** Consider Reactor for licensing and virtualization, ArmDot for Linux builds with licensing, Babel Ultimate for a managed VM on Linux CI, Dotfuscator for RASP and SmartAssembly for crash reporting.

The Oct–Nov 2026 cycle was a **.NET 11 wave**: SmartAssembly, .NET Reactor, Babel, Eazfuscator, ArmDot, and DNGuard all shipped full .NET 11 support (Dotfuscator had not stated it yet). Obfy reached v2.0.0 (Store live, native packing now default), but its scenario matrix still stops at net10.0 — adding a net11.0 job is the clearest near-term parity gap.

Obfy leads the open-source feature count. Its commercial comparison score is most constrained by platform evidence and build integration. Dev improves Blazor and Unity coverage while retaining a partial VM rating.

**Use Obfy** when you want MIT-licensed, documented, modern-.NET obfuscation with a desktop UI, and your threat model is casual reverse engineering.

**Evaluate alternatives** if you require built-in licensing, crash analytics, enterprise RASP, single-file self-contained native bundling, WinUI `.xbf` v2 rewriting, POSIX/ARM64 JIT hooks, or a Unity Editor workflow.

---

## Sources

GitHub statistics rechecked 4 December 2026 via the GitHub REST API. Vendor pages were sampled 4 December 2026; several prices are quote-only or behind JS/sign-in gates and are retained from the September sample (flagged inline).

On 16 December 2026, the release histories still listed [.NET Reactor 7.7.2.0](https://www.eziriz.com/reactor_history.htm), [Eazfuscator.NET 2026.3](https://www.gapotchenko.com/eazfuscator.net/changes) and [ArmDot 2026.8](https://www.softanics.com/armdot/changelog). Other vendor entries retain the earlier snapshot.

### Independent / mixed

- [NDepend: In the Jungle of .NET Obfuscator Tools](https://blog.ndepend.com/in-the-jungle-of-net-obfuscator-tools/) (25 May 2026, unchanged) — only recent third-party hands-on of Dotfuscator, Eazfuscator, Babel, Obfuscar, Reactor; overall pick .NET Reactor
- [Softanics: Best Free and Paid .NET Obfuscators Compared](https://www.softanics.com/net-obfuscation/tools) — useful table, re-touched 12 Nov 2026; **written by ArmDot’s vendor**
- PreEmptive “8 .NET Obfuscators Compared for 2026” — **no longer locatable as of 4 Dec 2026** (the PreEmptive blog is active; nearest live piece is [“What Is a .NET Obfuscator…”](https://www.preemptive.com/blog/net-obfuscator/), 2 Apr 2026, vendor-authored)
- [Silent Signal: Decrypting Eazfuscator.NET encrypted symbol names](https://blog.silentsignal.eu/2019/05/10/decrypting-eazfuscator-net-encrypted-symbol-names/) (2019, still the standing reference)
- [.NET 11 release notes (dotnet/core)](https://github.com/dotnet/core/blob/main/release-notes/11.0/README.md) · [.NET download / support](https://dotnet.microsoft.com/en-us/download/dotnet) — .NET 11 GA 10 Nov 2026 (STS); .NET 10 LTS; .NET 8/9 EOL 10 Nov 2026
- [dawwinci/agile-net-devirtualizer](https://github.com/dawwinci/agile-net-devirtualizer) — generic Agile.NET VM devirtualizer (~50 stars)

### Commercial vendors

- [Dotfuscator](https://www.preemptive.com/products/dotfuscator/) · [Compare editions](https://www.preemptive.com/products/dotfuscator/compare-dotfuscator-editions/) · [7.8.0 post](https://www.preemptive.com/blog/dotfuscator-7-8-0/)
- [SmartAssembly](https://www.red-gate.com/products/smartassembly/) · [8.5 release notes](https://documentation.red-gate.com/sa/release-notes-and-other-versions/smartassembly-8-5-release-notes) · [ComponentSource prices](https://www.componentsource.com/product/smartassembly/prices)
- [.NET Reactor](https://www.eziriz.com/dotnet_reactor.htm) · [Features](https://www.eziriz.com/reactor_features.htm) · [Store](https://eziriz.com/order.htm) · [Renewals](https://www.eziriz.com/renewal.htm) · [Version history](https://www.eziriz.com/reactor_history.htm)
- [Babel Obfuscator](https://babelfor.net/products/babel-obfuscator/) · [Shop](https://babelfor.net/shop/) · [Release notes](https://www.babelfor.net/release-notes) · [Docs](https://docs.babelfor.net/)
- [Eazfuscator.NET features](https://www.gapotchenko.com/eazfuscator.net/features) · [Purchase](https://www.gapotchenko.com/eazfuscator.net/purchase) · [What’s new (2026.3)](https://www.gapotchenko.com/eazfuscator.net/changes)
- [ArmDot](https://www.softanics.com/armdot) · [Buy](https://www.softanics.com/armdot/buy) · [Changelog](https://www.softanics.com/armdot/changelog)
- [Agile.NET pricing](https://secureteam.net/acode-pricing)
- [DNGuard purchase](https://dnguard.net/purchase.php) · [Changelog](https://dnguard.net/changelog.php)
- [Opaquer .NET Obfuscator](https://opaquer.net) — Rustemsoft, launched 18 Jun 2026
- [ILProtector](https://www.vgrsoft.net/Products/ILProtector) — Framework-only (latest 2.0.22.17, 2021)
- [Crypto Obfuscator order page](https://www.ssware.com/cryptoobfuscator/order.htm) — last product line 2020
- [Spices.Net](https://www.9rays.net/) — 5.26.6.18 banner

### Open source

- [Obfuscar](https://github.com/obfuscar/obfuscar) · [Docs](https://docs.lextudio.com/obfuscar/) · [NuGet](https://www.nuget.org/packages/Obfuscar)
- [BitMono](https://github.com/bitmono-project/BitMono) · [docs.bitmono.dev](https://docs.bitmono.dev/en/latest/)
- [JIEJIE.NET](https://github.com/dcsoft-yyf/JIEJIE.NET)
- [ConfuserEx (archived)](https://github.com/yck1509/ConfuserEx)
- [mkaring/ConfuserEx](https://github.com/mkaring/ConfuserEx)
- [neo-ConfuserEx](https://github.com/XenocodeRCE/neo-ConfuserEx)
- [LoGiC.NET (archived)](https://github.com/AnErrupTion/LoGiC.NET)
- [Obfy](https://github.com/mortenbrudvik/Obfy)
- [NotPrab/.NET-Obfuscator list](https://github.com/NotPrab/.NET-Obfuscator)

### Obfy development evidence

The review compared `v2.0.0` with `main` (`e462c1a`, Waves 1–12C, all 45/45 `OBF-001`..`OBF-045` Done) using the [VM encoder](../Src/Obfy.Core/Virtualization/VmEncoder.cs), [native packer](../Src/Obfy.Core/Utilities/NativePacker.cs), and repository tests. These links describe test coverage, without implying a fresh test run here.

- [VM dispatch](../Tests/Obfy.Tests/Wave3VmAotAndAntiDecompilerTests.cs), [Tier 2 EH](../Tests/Obfy.Tests/Wave5VmTier2Tests.cs), [Tier 3 polymorphic VM / generics / structs / `byref`](../Tests/Obfy.Tests/Wave8VmTier3Tests.cs), and [Webcil and Unity](../Tests/Obfy.Tests/Wave5WebcilAndPlatformExclusionsTests.cs)
- [Assembly transformations](../Tests/Obfy.Tests/Wave3IlAndAotTechniquesTests.cs), [metadata and renaming](../Tests/Obfy.Tests/Wave4MetadataAndRenamingTests.cs), [outlining and watermarking](../Tests/Obfy.Tests/Wave3OutliningAndStegWatermarkTests.cs), [UnmanagedStrings & AntiMetadataAnalysis](../Tests/Obfy.Tests/Wave8UnmanagedStringAndAntiMetadataTests.cs), [stateless ARX constants](../Tests/Obfy.Tests/Wave9AntiTamperAndStatelessConstantsTests.cs), and [RefProxy dispersal](../Tests/Obfy.Tests/Wave9ClosedSetAndRefProxyTests.cs)
- [BAML/XAML rewriting](../Tests/Obfy.Tests/Wave10BamlAndXamlRewriterTests.cs), [WPF `--smoke` rewrite](../Tests/Obfy.ScenarioTests/WpfRewriteTests.cs), [JIT hook](../Tests/Obfy.Tests/Wave11JitHookTests.cs), [multi-RID NativeHost](../Tests/Obfy.Tests/Wave12AMultiRidNativeHostTests.cs), [SelfContained NativeHost](../Tests/Obfy.Tests/Wave12BSelfContainedNativeHostTests.cs), and [Pre-JIT NativeOffload](../Tests/Obfy.Tests/Wave12CNativeOffloadTests.cs)
- [Roslyn passes](../Tests/Obfy.Tests/Wave3SourceParityTests.cs), [`.csproj` source loading](../Tests/Obfy.Tests/Wave7SourceProjectAndDataPolishTests.cs), [lazy MethodEncryption & compressed launcher](../Tests/Obfy.Tests/Wave6MethodCryptAndManagedPackerTests.cs), and [NativeHost BOOTSTRAP hardening](../Tests/Obfy.Tests/Wave6NativeHostBootstrapHardeningTests.cs)

### Obfy product docs (this repo)

- [Techniques.md](Techniques.md) — what each Obfy pass actually does
- [Roadmap.md](Roadmap.md) — shipped vs remaining VM / Pre-JIT packing / platform tests
- [Platforms.md](Platforms.md) — runtime profiles

---

*Last updated: 4 December 2026. GitHub statistics sampled the same day via the GitHub REST API. Vendor versions/prices sampled 4 December 2026; gated or quote-only prices retained from the September sample and flagged inline.*
